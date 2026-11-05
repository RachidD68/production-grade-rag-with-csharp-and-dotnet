using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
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
/// Layer 1 of the caching stack (Ch 21): a full-response cache. Decorates an
/// inner <see cref="IRagPipeline"/> and, on a repeat of the same normalized
/// question <em>by a caller with the same access partition</em>, serves the
/// entire <see cref="RagResponse"/> from an <see cref="IDistributedCache"/> —
/// skipping retrieval, augmentation, and generation altogether.
/// <para>
/// The key encodes every input the cached answer depends on: a versioned prefix,
/// the caller's <see cref="ICacheScope.PartitionKey"/> (clearance, office, silo,
/// index generation), the <see cref="ResponseCacheIdentity"/> (prompt template,
/// model), and a SHA-256 digest of the normalized question — never the raw text.
/// When the scope has no partition the cache is bypassed, never shared. On a hit,
/// every cited source is re-checked with <see cref="ICacheScope.Permits"/>; a hit
/// the caller may not fully see is treated as a miss.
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

    /// <summary>The default time-to-live applied to cached responses.</summary>
    public TimeSpan Ttl { get; }

    /// <summary>Create a response cache over <paramref name="inner"/> backed by <paramref name="cache"/>.</summary>
    /// <param name="inner">The pipeline to invoke on a cache miss.</param>
    /// <param name="cache">The distributed cache holding serialized responses.</param>
    /// <param name="scope">The current caller's access partition. A scope without a partition bypasses the cache.</param>
    /// <param name="identity">The prompt template and model the answers depend on.</param>
    /// <param name="ttl">Time-to-live for cached entries. Defaults to 10 minutes.</param>
    /// <param name="dependencies">
    /// Optional reverse-dependency index (Ch 22). When supplied, each stored entry
    /// registers the chunk ids it cited, so a later
    /// <see cref="CacheInvalidator.InvalidateForDocumentAsync"/> can evict it when a
    /// source document changes. An entry the (full) index refuses is not stored.
    /// </param>
    public ResponseCache(
        IRagPipeline inner,
        IDistributedCache cache,
        ICacheScope scope,
        ResponseCacheIdentity identity,
        TimeSpan? ttl = null,
        CachedDependencyTracker? dependencies = null)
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

        var cached = JsonSerializer.Deserialize<RagResponse>(bytes, SerializerOptions);

        // Defence in depth: never serve a hit citing a source this caller may not see.
        return cached is not null && cached.Sources.All(s => _scope.Permits(s.Chunk.Metadata))
            ? cached
            : null;
    }

    private Task SetAsync(string key, RagResponse response, CancellationToken ct)
    {
        // Register the chunks this answer cited so a later document change can
        // evict the entry through the dependency tracker (Ch 22). If the tracker
        // is full, do not store an entry nothing could invalidate.
        if (_dependencies is not null
            && !_dependencies.RegisterEntry(key, response.Sources.Select(s => s.Chunk.ChunkId), Ttl))
        {
            return Task.CompletedTask;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(response, SerializerOptions);
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = Ttl };
        return _cache.SetAsync(key, bytes, options, ct);
    }

    // null => no access partition => bypass the cache.
    private string? KeyFor(string question) =>
        _scope.PartitionKey is { Length: > 0 } partition
            ? $"{KeyPrefix}{partition}:{_identityDigest}:{CacheKeys.Digest(CacheKeys.NormalizeQuery(question))}"
            : null;
}
