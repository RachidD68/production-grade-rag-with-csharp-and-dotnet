using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using SmartDocs.Core.Authorization;
using SmartDocs.Generation;
using SmartDocs.Performance.Caching;
using SmartDocs.Performance.Observability;

namespace SmartDocs.Performance;

/// <summary>
/// What, besides the question and the caller's access partition, a cached answer
/// depends on: the prompt template that framed it and the model that wrote it.
/// Changing either makes every older response-cache entry unreachable.
/// </summary>
/// <param name="PromptTemplateVersion">
/// A version string for the generation prompt; bump it on every prompt deploy.
/// </param>
/// <param name="ModelId">The chat model (deployment) that generates answers.</param>
public sealed record ResponseCacheIdentity(string PromptTemplateVersion, string ModelId);

/// <summary>
/// Layer 1 of the caching stack (Ch 24): a full-response cache. Decorates an
/// inner <see cref="IRagPipeline"/> and, on a repeat of the same normalized
/// question <em>by a caller with the same access partition</em>, serves the
/// entire <see cref="RagResponse"/> from an <see cref="IDistributedCache"/> —
/// skipping retrieval, augmentation, and generation altogether.
/// <para>
/// The key encodes every input the cached answer depends on: a versioned prefix,
/// the caller's <see cref="ICacheScope.PartitionKey"/> (tenant, clearance, office,
/// silo, groups, ACL policy version, index generation), the
/// <see cref="ResponseCacheIdentity"/> (prompt template, model), and a SHA-256 digest
/// of the normalized question — never the raw text. When the scope has no partition
/// the cache is bypassed, never shared.
/// </para>
/// <para>
/// A hit is a trust crossing (<see cref="DisclosureBoundary.ResponseCache"/>). With an
/// <see cref="IDisclosureGuard"/>, every cited source is reauthorized under the
/// request's context: any denial is a miss, the entry is evicted and
/// <c>smartdocs.cache.reauth_denied</c> is incremented. A fresh answer is not stored
/// while the entitlements have changed since the request began. Without a guard,
/// every cited source is re-checked with <see cref="ICacheScope.Permits"/>.
/// </para>
/// <para>
/// Backed by <see cref="IDistributedCache"/> (Redis in production) rather than a
/// process-local cache, so the hit is shared across every instance behind the
/// load balancer. Register it <em>scoped</em>, with the request's
/// <see cref="ICacheScope"/> (see <c>CachingRegistration</c>).
/// </para>
/// <para>
/// A hit is observable: the returned <see cref="RagResponse.Strategy"/> is
/// prefixed with <see cref="HitStrategyPrefix"/>, <see cref="RagResponse.LatencyMs"/>
/// is the lookup's own latency, and every lookup is counted by
/// <see cref="CacheMetrics"/>.
/// </para>
/// </summary>
public sealed class ResponseCache : IRagPipeline
{
    /// <summary>Prefix added to <see cref="RagResponse.Strategy"/> on an answer served from the cache.</summary>
    public const string HitStrategyPrefix = "cached:";

    /// <summary>The strategy recorded for entries filled from the streaming path, whose inner strategy is unknown.</summary>
    public const string StreamedStrategy = "streamed";

    private const string Layer = "response";
    private const string KeyPrefix = "resp:v2:";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly IRagPipeline _inner;
    private readonly IDistributedCache _cache;
    private readonly ICacheScope _scope;
    private readonly string _identityDigest;
    private readonly CachedDependencyTracker? _dependencies;
    private readonly IDisclosureGuard? _guard;

    /// <summary>The default time-to-live applied to cached responses.</summary>
    public TimeSpan Ttl { get; }

    /// <summary>Create a response cache over <paramref name="inner"/> backed by <paramref name="cache"/>.</summary>
    /// <param name="inner">The pipeline to invoke on a cache miss.</param>
    /// <param name="cache">The distributed cache holding serialized responses.</param>
    /// <param name="scope">The current caller's access partition. A scope without a partition bypasses the cache.</param>
    /// <param name="identity">The prompt template and model the answers depend on.</param>
    /// <param name="ttl">Time-to-live for cached entries. Defaults to 10 minutes.</param>
    /// <param name="dependencies">
    /// Optional reverse-dependency index (Ch 24). When supplied, each stored entry
    /// registers the chunk ids it cited, so a later
    /// <see cref="CacheInvalidator.InvalidateForDocumentAsync"/> can evict it when a
    /// source document changes. An entry the (full) index refuses is not stored.
    /// </param>
    /// <param name="guard">
    /// Optional disclosure guard. When supplied, every hit is reauthorized at the
    /// <see cref="DisclosureBoundary.ResponseCache"/> boundary under the request's <see cref="ICacheScope.Context"/>: any denial is
    /// a miss that evicts the entry. A fresh value is not stored when the guard reports
    /// <see cref="DisclosureResult.EntitlementsChanged"/>. Without a context the cache bypasses.
    /// </param>
    public ResponseCache(
        IRagPipeline inner,
        IDistributedCache cache,
        ICacheScope scope,
        ResponseCacheIdentity identity,
        TimeSpan? ttl = null,
        CachedDependencyTracker? dependencies = null,
        IDisclosureGuard? guard = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity.PromptTemplateVersion, nameof(identity));
        ArgumentException.ThrowIfNullOrWhiteSpace(identity.ModelId, nameof(identity));
        _inner = inner;
        _cache = cache;
        _scope = scope;
        _identityDigest = CacheKeys.Digest("identity:v1", identity.PromptTemplateVersion, identity.ModelId);
        _dependencies = dependencies;
        _guard = guard;
        Ttl = ttl ?? TimeSpan.FromMinutes(10);
    }

    /// <inheritdoc />
    public async Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        var key = KeyFor(question);
        if (key is null)
        {
            CacheMetrics.RecordLookup(Layer, CacheMetrics.Bypass);
            return await _inner.AskAsync(question, ct).ConfigureAwait(false);
        }

        var started = Stopwatch.GetTimestamp();
        var hit = await TryGetAsync(key, ct).ConfigureAwait(false);
        if (hit is not null)
        {
            CacheMetrics.RecordLookup(Layer, CacheMetrics.Hit);
            return hit with
            {
                Strategy = HitStrategyPrefix + hit.Strategy,
                LatencyMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            };
        }

        CacheMetrics.RecordLookup(Layer, CacheMetrics.Miss);
        var fresh = await _inner.AskAsync(question, ct).ConfigureAwait(false);
        await SetAsync(key, fresh, ct).ConfigureAwait(false);
        return fresh;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
        string question,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        var key = KeyFor(question);
        if (key is null)
        {
            CacheMetrics.RecordLookup(Layer, CacheMetrics.Bypass);
            await foreach (var ev in _inner.AskStreamingAsync(question, ct).ConfigureAwait(false))
            {
                yield return ev;
            }

            yield break;
        }

        var hit = await TryGetAsync(key, ct).ConfigureAwait(false);
        if (hit is not null)
        {
            // Replay the streaming contract from the cached response: Sources, then
            // a single Token carrying the whole answer, then Done. The hit is
            // visible in the lookup counter and the current span's tags.
            CacheMetrics.RecordLookup(Layer, CacheMetrics.Hit);
            yield return new RagStreamEvent(RagStreamEventKind.Sources, Sources: hit.Sources);
            yield return new RagStreamEvent(RagStreamEventKind.Token, Token: hit.Answer);
            yield return new RagStreamEvent(RagStreamEventKind.Done);
            yield break;
        }

        // Miss: stream the inner pipeline through to the client while
        // reassembling the answer so we can populate the cache when it finishes.
        CacheMetrics.RecordLookup(Layer, CacheMetrics.Miss);
        var started = Stopwatch.GetTimestamp();
        var answer = new StringBuilder();
        IReadOnlyList<Core.Documents.RetrievalResult> sources = [];
        var faulted = false;

        await foreach (var ev in _inner.AskStreamingAsync(question, ct).ConfigureAwait(false))
        {
            switch (ev.Kind)
            {
                case RagStreamEventKind.Sources when ev.Sources is not null:
                    sources = ev.Sources;
                    break;
                case RagStreamEventKind.Token when ev.Token is not null:
                    answer.Append(ev.Token);
                    break;
                case RagStreamEventKind.Error:
                    // Never cache a failed generation.
                    faulted = true;
                    break;
                default:
                    break;
            }

            yield return ev;
        }

        if (!faulted)
        {
            var assembled = new RagResponse(
                answer.ToString(),
                sources,
                LatencyMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Strategy: StreamedStrategy);
            await SetAsync(key, assembled, ct).ConfigureAwait(false);
        }
    }

    private async Task<RagResponse?> TryGetAsync(string key, CancellationToken ct)
    {
        var bytes = await _cache.GetAsync(key, ct).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        // A hit is a trust crossing: never serve one citing a source this caller may not see.
        var cached = JsonSerializer.Deserialize<RagResponse>(bytes, SerializerOptions);
        if (cached is not null
            && await CacheReauthorization.PermitsHitAsync(
                _scope, _guard, DisclosureBoundary.ResponseCache, Layer, cached.Sources, ct).ConfigureAwait(false))
        {
            return cached;
        }

        await _cache.RemoveAsync(key, ct).ConfigureAwait(false);
        return null;
    }

    private async Task SetAsync(string key, RagResponse response, CancellationToken ct)
    {
        // No write under a stale context: if the entitlements changed since the request
        // began, its partition key no longer describes the caller.
        if (!await CacheReauthorization.MayWriteAsync(
                _scope, _guard, DisclosureBoundary.ResponseCache, response.Sources, ct).ConfigureAwait(false))
        {
            return;
        }

        // Register the rows this answer cited so a later publication can evict the
        // entry through the dependency tracker (Ch 24). If the tracker is full, do not
        // store an entry nothing could invalidate.
        if (_dependencies is not null
            && !_dependencies.RegisterEntry(key, response.Sources.Select(s => s.Chunk.ChunkId), Ttl))
        {
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(response, SerializerOptions);
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = Ttl };
        await _cache.SetAsync(key, bytes, options, ct).ConfigureAwait(false);
    }

    // null => no access partition => bypass the cache.
    private string? KeyFor(string question) =>
        CacheReauthorization.HasPartition(_scope, _guard, out var partition)
            ? $"{KeyPrefix}{partition}:{_identityDigest}:{CacheKeys.Digest(CacheKeys.NormalizeQuery(question))}"
            : null;
}
