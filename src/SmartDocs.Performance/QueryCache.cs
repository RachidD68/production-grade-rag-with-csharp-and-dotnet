using Microsoft.Extensions.Caching.Memory;
using SmartDocs.Core.Authorization;
using SmartDocs.Generation;
using SmartDocs.Performance.Caching;
using SmartDocs.Performance.Observability;

namespace SmartDocs.Performance;

/// <summary>
/// A process-local cache of full <see cref="RagResponse"/> objects keyed by the
/// caller's access partition (<see cref="ICacheScope.PartitionKey"/>) and a
/// SHA-256 digest of the normalized query text. Configurable TTL — defaults to
/// 10 minutes. When the scope has no partition, a lookup always misses and a store
/// does nothing. Use sparingly: the answer-cache hit hides any retrieval-side change.
/// Prefer <see cref="ResponseCache"/>, which is shared across instances and also keys
/// on the prompt template and model.
/// <para>
/// A hit is a trust crossing (<see cref="DisclosureBoundary.ResponseCache"/>). With an
/// <see cref="IDisclosureGuard"/>, use <see cref="TryGetAsync"/> and <see cref="SetAsync"/>:
/// every cited source is reauthorized on a hit (a denial is a miss that evicts the
/// entry), and nothing is stored while the entitlements have changed since the request
/// began. The synchronous <see cref="TryGet"/> / <see cref="Set"/> cannot call the guard
/// and refuse to run when one is configured; without a guard they re-check every
/// cited source with <see cref="ICacheScope.Permits"/>.
/// </para>
/// </summary>
public sealed class QueryCache
{
    private const string Layer = "query";

    private readonly IMemoryCache _cache;
    private readonly ICacheScope _scope;
    private readonly IDisclosureGuard? _guard;

    /// <summary>The time-to-live applied to cached responses.</summary>
    public TimeSpan Ttl { get; }

    /// <summary>Create a query cache.</summary>
    /// <param name="cache">The memory cache holding responses.</param>
    /// <param name="scope">The current caller's access partition.</param>
    /// <param name="ttl">Time-to-live for cached entries. Defaults to 10 minutes.</param>
    /// <param name="guard">
    /// Optional disclosure guard. When supplied, every hit is reauthorized at the
    /// <see cref="DisclosureBoundary.ResponseCache"/> boundary under the request's
    /// <see cref="ICacheScope.Context"/>: any denial is a miss that evicts the entry. A
    /// fresh value is not stored when the guard reports
    /// <see cref="DisclosureResult.EntitlementsChanged"/>. Without a context the cache bypasses.
    /// </param>
    public QueryCache(IMemoryCache cache, ICacheScope scope, TimeSpan? ttl = null, IDisclosureGuard? guard = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(scope);
        _cache = cache;
        _scope = scope;
        _guard = guard;
        Ttl = ttl ?? TimeSpan.FromMinutes(10);
    }

    /// <summary>Look up the cached response for <paramref name="query"/> in the caller's partition.</summary>
    /// <exception cref="InvalidOperationException">The cache has a guard; use <see cref="TryGetAsync"/>.</exception>
    public bool TryGet(string query, out RagResponse? response)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ThrowIfGuarded();
        var key = KeyFor(query);
        if (key is not null && _cache.TryGetValue(key, out RagResponse? cached) && cached is not null)
        {
            if (cached.Sources.All(s => _scope.Permits(s.Chunk.Metadata)))
            {
                response = cached;
                return true;
            }

            CacheMetrics.RecordReauthDenied(Layer);
            _cache.Remove(key);
        }

        response = null;
        return false;
    }

    /// <summary>Cache <paramref name="response"/> for <paramref name="query"/> in the caller's partition.</summary>
    /// <exception cref="InvalidOperationException">The cache has a guard; use <see cref="SetAsync"/>.</exception>
    public void Set(string query, RagResponse response)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(response);
        ThrowIfGuarded();
        var key = KeyFor(query);
        if (key is not null)
        {
            Store(key, response);
        }
    }

    /// <summary>
    /// Look up the cached response for <paramref name="query"/> in the caller's partition,
    /// reauthorizing its sources when a guard is configured.
    /// </summary>
    /// <returns>The cached response, or <see langword="null"/> on a miss (including a refused hit).</returns>
    public async ValueTask<RagResponse?> TryGetAsync(string query, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var key = KeyFor(query);
        if (key is null || !_cache.TryGetValue(key, out RagResponse? cached) || cached is null)
        {
            return null;
        }

        if (await CacheReauthorization.PermitsHitAsync(
                _scope, _guard, DisclosureBoundary.ResponseCache, Layer, cached.Sources, cancellationToken).ConfigureAwait(false))
        {
            return cached;
        }

        _cache.Remove(key);
        return null;
    }

    /// <summary>
    /// Cache <paramref name="response"/> for <paramref name="query"/> in the caller's partition,
    /// unless the guard reports that the entitlements changed or denies a cited source.
    /// </summary>
    public async ValueTask SetAsync(string query, RagResponse response, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(response);
        var key = KeyFor(query);
        if (key is not null
            && await CacheReauthorization.MayWriteAsync(
                _scope, _guard, DisclosureBoundary.ResponseCache, response.Sources, cancellationToken).ConfigureAwait(false))
        {
            Store(key, response);
        }
    }

    private void Store(string key, RagResponse response) =>
        _cache.Set(key, response, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Ttl, Size = 1 });

    private void ThrowIfGuarded()
    {
        if (_guard is not null)
        {
            throw new InvalidOperationException(
                "This QueryCache reauthorizes every hit through an IDisclosureGuard; use TryGetAsync and SetAsync.");
        }
    }

    private string? KeyFor(string query) =>
        CacheReauthorization.HasPartition(_scope, _guard, out var partition)
            ? $"q:v2:{partition}:{CacheKeys.Digest(CacheKeys.NormalizeQuery(query))}"
            : null;
}
