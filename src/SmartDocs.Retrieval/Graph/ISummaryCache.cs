using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Identity of one question-independent subgraph summary: the subgraph's
/// entities INCLUDING their content, plus the prompt and model that wrote it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Value"/> is a SHA-256 over a canonical JSON form of: a key-format
/// version, the prompt version, the model id, and for every entity (ordinal-
/// sorted by id) its id, type, name and ordinal-sorted properties. So:
/// </para>
/// <list type="bullet">
///   <item>the same entities in any order map to the same key;</item>
///   <item>editing any entity's type, name or property (classification and
///   source chunk ids included) yields a new key, so the stale summary is never
///   served — it simply ages out by TTL;</item>
///   <item>changing the summary prompt or the model yields a new key.</item>
/// </list>
/// <para>
/// The key deliberately excludes the question: the summary prompt does not
/// contain it either (see <see cref="LazyGraphRagRetriever"/>), so any question
/// that traverses to the same subgraph may correctly reuse the summary.
/// </para>
/// </remarks>
public sealed class SubgraphSummaryKey : IEquatable<SubgraphSummaryKey>
{
    private const string KeyFormatVersion = "subgraph-summary-key/v2";

    private SubgraphSummaryKey(string value, IReadOnlyList<string> entityIds)
    {
        Value = value;
        EntityIds = entityIds;
    }

    /// <summary>Stable, process-independent lowercase SHA-256 hex.</summary>
    public string Value { get; }

    /// <summary>The ordinal-sorted, distinct ids of the entities the summary covers.</summary>
    public IReadOnlyList<string> EntityIds { get; }

    /// <summary>Build the key for a summary of <paramref name="subgraph"/>.</summary>
    /// <param name="subgraph">The entities the summary is written from.</param>
    /// <param name="promptVersion">Version tag of the summary prompt.</param>
    /// <param name="modelId">The summarizing model id (<see langword="null"/> when the client does not report one).</param>
    public static SubgraphSummaryKey Create(IEnumerable<GraphEntity> subgraph, string promptVersion, string? modelId)
    {
        ArgumentNullException.ThrowIfNull(subgraph);
        ArgumentException.ThrowIfNullOrWhiteSpace(promptVersion);

        // Distinct by id (first sighting wins), ordinal-sorted: order-independent.
        var entities = subgraph
            .Where(e => !string.IsNullOrWhiteSpace(e.Id))
            .DistinctBy(e => e.Id, StringComparer.Ordinal)
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .ToList();

        var canonical = new List<object>
        {
            KeyFormatVersion,
            promptVersion,
            modelId ?? string.Empty,
        };
        foreach (var e in entities)
        {
            canonical.Add(new object[]
            {
                e.Id,
                e.Type ?? string.Empty,
                e.Name ?? string.Empty,
                GraphProvenance.OrEmpty(e.Properties)
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new[] { p.Key, p.Value ?? string.Empty })
                    .ToArray(),
            });
        }

        // JSON gives an unambiguous encoding (no separator collisions).
        var json = JsonSerializer.Serialize(canonical);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return new SubgraphSummaryKey(Convert.ToHexStringLower(hash), [.. entities.Select(e => e.Id)]);
    }

    /// <inheritdoc />
    public bool Equals(SubgraphSummaryKey? other) =>
        other is not null && string.Equals(Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as SubgraphSummaryKey);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    /// <inheritdoc />
    public override string ToString() => Value;
}

/// <summary>
/// Cache for query-time subgraph summaries. LazyGraphRAG's per-query cost is the
/// summarization LLM call; caching the question-independent summary of a
/// subgraph lets every later question that traverses to the same, unchanged
/// subgraph skip that call.
/// </summary>
/// <remarks>
/// Entries are addressed by <see cref="SubgraphSummaryKey"/>, which covers the
/// entities' content and the prompt / model versions, so an edit invalidates by
/// construction. The cache stores summary TEXT only: the classification of a
/// result is recomputed from the current entities on every query and is never
/// read from the cache.
/// </remarks>
public interface ISummaryCache
{
    /// <summary>
    /// Return the cached summary for <paramref name="key"/>, or
    /// <see langword="null"/> when absent or expired. Records a hit or a miss
    /// against <see cref="Hits"/> / <see cref="Misses"/>.
    /// </summary>
    Task<string?> TryGetAsync(SubgraphSummaryKey key, CancellationToken cancellationToken = default);

    /// <summary>Store <paramref name="summary"/> under <paramref name="key"/>.</summary>
    Task SetAsync(SubgraphSummaryKey key, string summary, CancellationToken cancellationToken = default);

    /// <summary>
    /// Evict every cached summary whose subgraph included
    /// <paramref name="entityId"/>. Content edits already change the key; call
    /// this to reclaim space early, or when an entity is deleted or must stop
    /// being served (for example after an erasure request).
    /// </summary>
    Task EvictByEntityAsync(string entityId, CancellationToken cancellationToken = default);

    /// <summary>Total cache hits observed by <see cref="TryGetAsync"/>.</summary>
    long Hits { get; }

    /// <summary>Total cache misses (absent or expired) observed by <see cref="TryGetAsync"/>.</summary>
    long Misses { get; }
}

/// <summary>
/// In-memory <see cref="ISummaryCache"/>: stores <c>(summary, expiresAt)</c> per
/// <see cref="SubgraphSummaryKey.Value"/> with a TTL, and maintains an
/// <c>entityId → set&lt;key&gt;</c> reverse index so
/// <see cref="EvictByEntityAsync"/> can drop every summary built from an entity.
/// </summary>
/// <remarks>
/// This is the only <see cref="ISummaryCache"/> implementation in the
/// repository. It is per process: summaries are lost on restart and are not
/// shared between instances. A distributed variant (for example over
/// <c>IDistributedCache</c>) is not included; implement this interface over
/// your store if you need one, keeping <see cref="SubgraphSummaryKey.Value"/>
/// as the storage key.
/// </remarks>
public sealed class InMemorySummaryCache : ISummaryCache
{
    private readonly TimeSpan _ttl;
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _entityToKeys = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private long _hits;
    private long _misses;

    /// <summary>Create the cache with an optional TTL (default 7 days).</summary>
    /// <param name="ttl">
    /// How long a cached summary stays valid. Defaults to 7 days when
    /// <see langword="null"/>.
    /// </param>
    public InMemorySummaryCache(TimeSpan? ttl = null)
    {
        _ttl = ttl ?? TimeSpan.FromDays(7);
    }

    /// <inheritdoc />
    public long Hits => Interlocked.Read(ref _hits);

    /// <inheritdoc />
    public long Misses => Interlocked.Read(ref _misses);

    /// <inheritdoc />
    public Task<string?> TryGetAsync(SubgraphSummaryKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_lock)
        {
            if (_entries.TryGetValue(key.Value, out var entry))
            {
                if (entry.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    Interlocked.Increment(ref _hits);
                    return Task.FromResult<string?>(entry.Summary);
                }

                // Expired — treat as a miss and clean up eagerly.
                RemoveKeyLocked(key.Value);
            }
        }

        Interlocked.Increment(ref _misses);
        return Task.FromResult<string?>(null);
    }

    /// <inheritdoc />
    public Task SetAsync(SubgraphSummaryKey key, string summary, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(summary);

        lock (_lock)
        {
            _entries[key.Value] = new CacheEntry(summary, DateTimeOffset.UtcNow.Add(_ttl));
            foreach (var id in key.EntityIds)
            {
                if (!_entityToKeys.TryGetValue(id, out var keys))
                {
                    keys = new HashSet<string>(StringComparer.Ordinal);
                    _entityToKeys[id] = keys;
                }
                keys.Add(key.Value);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task EvictByEntityAsync(string entityId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);

        lock (_lock)
        {
            if (_entityToKeys.TryGetValue(entityId, out var keys))
            {
                // Snapshot: RemoveKeyLocked mutates _entityToKeys as it prunes
                // the reverse index for every member entity of each key.
                foreach (var key in keys.ToArray())
                {
                    RemoveKeyLocked(key);
                }
                _entityToKeys.Remove(entityId);
            }
        }

        return Task.CompletedTask;
    }

    // Drop a single cache entry and scrub it from every entity's reverse index.
    private void RemoveKeyLocked(string key)
    {
        _entries.Remove(key);
        foreach (var keys in _entityToKeys.Values)
        {
            keys.Remove(key);
        }
    }

    private readonly record struct CacheEntry(string Summary, DateTimeOffset ExpiresAt);
}
