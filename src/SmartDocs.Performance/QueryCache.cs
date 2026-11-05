using Microsoft.Extensions.Caching.Memory;
using SmartDocs.Generation;
using SmartDocs.Performance.Caching;

namespace SmartDocs.Performance;

/// <summary>
/// A process-local cache of full <see cref="RagResponse"/> objects keyed by the
/// caller's access partition (<see cref="ICacheScope.PartitionKey"/>) and a
/// SHA-256 digest of the normalized query text. Configurable TTL — defaults to
/// 10 minutes. When the scope has no partition, <see cref="TryGet"/> always
/// misses and <see cref="Set"/> stores nothing. Use sparingly: the answer-cache
/// hit hides any retrieval-side change. Prefer <see cref="ResponseCache"/>, which
/// is shared across instances and also keys on the prompt template and model.
/// </summary>
public sealed class QueryCache
{
    private readonly IMemoryCache _cache;
    private readonly ICacheScope _scope;

    /// <summary>The time-to-live applied to cached responses.</summary>
    public TimeSpan Ttl { get; }

    /// <summary>Create a query cache.</summary>
    /// <param name="cache">The memory cache holding responses.</param>
    /// <param name="scope">The current caller's access partition.</param>
    /// <param name="ttl">Time-to-live for cached entries. Defaults to 10 minutes.</param>
    public QueryCache(IMemoryCache cache, ICacheScope scope, TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(scope);
        _cache = cache;
        _scope = scope;
        Ttl = ttl ?? TimeSpan.FromMinutes(10);
    }

    /// <summary>Look up the cached response for <paramref name="query"/> in the caller's partition.</summary>
    public bool TryGet(string query, out RagResponse? response)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var key = KeyFor(query);
        if (key is not null && _cache.TryGetValue(key, out response))
        {
            return true;
        }

        response = null;
        return false;
    }

    /// <summary>Cache <paramref name="response"/> for <paramref name="query"/> in the caller's partition.</summary>
    public void Set(string query, RagResponse response)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(response);
        var key = KeyFor(query);
        if (key is not null)
        {
            _cache.Set(key, response, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Ttl, Size = 1 });
        }
    }

    private string? KeyFor(string query) =>
        _scope.PartitionKey is { Length: > 0 } partition
            ? $"q:v2:{partition}:{CacheKeys.Digest(CacheKeys.NormalizeQuery(query))}"
            : null;
}
