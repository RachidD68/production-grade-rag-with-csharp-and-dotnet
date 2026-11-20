using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Performance.Caching;
using SmartDocs.Performance.Observability;

namespace SmartDocs.Performance;

/// <summary>
/// Layer 2 of the caching stack (Ch 24): a retrieval cache. Decorates an inner
/// <see cref="IRetriever"/> and serves the ranked <see cref="RetrievalResult"/>
/// list from an <see cref="IDistributedCache"/> on a repeat of the same
/// (normalized query, topK) pair <em>by a caller with the same access
/// partition</em> — skipping the embedding call and the vector-store round-trip.
/// It does not depend on the generation prompt or model, so a prompt deploy that
/// retires the Layer-1 entries leaves these intact.
/// <para>
/// <see cref="IRetriever.RetrieveAsync"/> has no filter parameter, but that does
/// not make the key the whole query surface: the authorized store below it applies
/// the request's <c>RetrievalContext</c>, so two callers asking the same question
/// legitimately get different results. The key therefore embeds the caller's
/// <see cref="ICacheScope.PartitionKey"/> (tenant, clearance, office, silo, groups,
/// ACL policy version, index generation) and a SHA-256 digest of the normalized
/// query — never the raw text. When the scope has no partition the cache is
/// bypassed, never shared.
/// </para>
/// <para>
/// A hit is a trust crossing (<see cref="DisclosureBoundary.RetrievalCache"/>). With
/// an <see cref="IDisclosureGuard"/>, the cached results are reauthorized under the
/// request's context: any denial is a miss, the entry is evicted and
/// <c>smartdocs.cache.reauth_denied</c> is incremented. A fresh list is not stored
/// while the entitlements have changed since the request began. Without a guard,
/// every result is re-checked with <see cref="ICacheScope.Permits"/>.
/// </para>
/// <para>
/// Register it <em>scoped</em>, next to the scoped retriever it wraps, with the
/// request's <see cref="ICacheScope"/> (see <c>CachingRegistration</c>).
/// </para>
/// </summary>
public sealed class RetrievalCache : IDecoratingRetriever
{
    private const string Layer = "retrieval";
    private const string KeyPrefix = "retr:v2:";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly IRetriever _inner;
    private readonly IDistributedCache _cache;
    private readonly ICacheScope _scope;
    private readonly CachedDependencyTracker? _dependencies;
    private readonly IDisclosureGuard? _guard;

    /// <inheritdoc />
    public IRetriever Inner => _inner;

    /// <summary>The time-to-live applied to cached retrieval results.</summary>
    public TimeSpan Ttl { get; }

    /// <summary>Create a retrieval cache over <paramref name="inner"/> backed by <paramref name="cache"/>.</summary>
    /// <param name="inner">The retriever to invoke on a cache miss.</param>
    /// <param name="cache">The distributed cache holding serialized result lists.</param>
    /// <param name="scope">The current caller's access partition. A scope without a partition bypasses the cache.</param>
    /// <param name="ttl">Time-to-live for cached entries. Defaults to 5 minutes.</param>
    /// <param name="dependencies">
    /// Optional reverse-dependency index (Ch 24). When supplied, each stored result list
    /// registers the storage keys of the rows it returned, so a later publication
    /// (<see cref="CacheInvalidator.OnPublishedAsync"/>) can evict it. An entry the
    /// (full) index refuses is not stored.
    /// </param>
    /// <param name="guard">
    /// Optional disclosure guard. When supplied, every hit is reauthorized at the
    /// <see cref="DisclosureBoundary.RetrievalCache"/> boundary under the request's <see cref="ICacheScope.Context"/>: any denial is
    /// a miss that evicts the entry. A fresh value is not stored when the guard reports
    /// <see cref="DisclosureResult.EntitlementsChanged"/>. Without a context the cache bypasses.
    /// </param>
    public RetrievalCache(
        IRetriever inner,
        IDistributedCache cache,
        ICacheScope scope,
        TimeSpan? ttl = null,
        CachedDependencyTracker? dependencies = null,
        IDisclosureGuard? guard = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(scope);
        _inner = inner;
        _cache = cache;
        _scope = scope;
        _dependencies = dependencies;
        _guard = guard;
        Ttl = ttl ?? TimeSpan.FromMinutes(5);
    }

    /// <inheritdoc />
    public string Strategy => $"cached({_inner.Strategy})";

    /// <inheritdoc />
    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        var key = KeyFor(query, topK);
        if (key is null)
        {
            CacheMetrics.RecordLookup(Layer, CacheMetrics.Bypass);
            return await _inner.RetrieveAsync(query, topK, cancellationToken).ConfigureAwait(false);
        }

        var bytes = await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (bytes is not null)
        {
            var cached = JsonSerializer.Deserialize<List<RetrievalResult>>(bytes, SerializerOptions);
            if (cached is not null
                && await CacheReauthorization.PermitsHitAsync(
                    _scope, _guard, DisclosureBoundary.RetrievalCache, Layer, cached, cancellationToken).ConfigureAwait(false))
            {
                CacheMetrics.RecordLookup(Layer, CacheMetrics.Hit);
                return cached;
            }

            // Never serve it again: the next caller in this partition would be refused too.
            await _cache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        }

        CacheMetrics.RecordLookup(Layer, CacheMetrics.Miss);
        var fresh = await _inner.RetrieveAsync(query, topK, cancellationToken).ConfigureAwait(false);

        // No write under a stale context: if the entitlements changed since the request
        // began, its partition key no longer describes the caller.
        if (!await CacheReauthorization.MayWriteAsync(
                _scope, _guard, DisclosureBoundary.RetrievalCache, fresh, cancellationToken).ConfigureAwait(false))
        {
            return fresh;
        }

        // Register the rows this result list returned so a later publication can evict
        // the entry through the dependency tracker (Ch 24). If the tracker is full, do
        // not store an entry nothing could invalidate.
        if (_dependencies is not null
            && !_dependencies.RegisterEntry(key, fresh.Select(r => r.Chunk), Ttl))
        {
            return fresh;
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(fresh, SerializerOptions);
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = Ttl };
        await _cache.SetAsync(key, payload, options, cancellationToken).ConfigureAwait(false);
        return fresh;
    }

    // null => no access partition => bypass the cache.
    private string? KeyFor(string query, int topK) =>
        CacheReauthorization.HasPartition(_scope, _guard, out var partition)
            ? $"{KeyPrefix}{partition}:{topK.ToString(CultureInfo.InvariantCulture)}:{CacheKeys.Digest(CacheKeys.NormalizeQuery(query))}"
            : null;
}
