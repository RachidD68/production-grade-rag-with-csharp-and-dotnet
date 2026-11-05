namespace SmartDocs.Performance;

/// <summary>
/// The reverse-dependency index behind document-scoped cache invalidation
/// (Ch 22). It answers the two questions <see cref="CacheInvalidator"/> needs
/// when a document changes:
/// <list type="number">
///   <item><description>"Which chunks belong to document D?" — built lazily as chunks are seen.</description></item>
///   <item><description>"Which cache entries cited chunk X?" — built as the response and
///   retrieval caches register the chunks each entry was derived from.</description></item>
/// </list>
///
/// <para>
/// Composing the two gives the document → chunks → cache-entries path: a single
/// changed document resolves to every cache key that cited any of its chunks,
/// without scanning the cache (which <see cref="Microsoft.Extensions.Caching.Distributed.IDistributedCache"/>
/// cannot enumerate anyway). The maps are in-process; a real deployment would
/// persist them or use Redis key tags, but the contract is the same. The
/// content-addressable embedding cache is deliberately <em>not</em> tracked
/// here — its entries are keyed by text and model, so they never go stale on a
/// document change.
/// </para>
/// <para>
/// The index is <b>bounded</b>. Each registration carries the cache entry's
/// time-to-live; once it has passed (plus <see cref="ExpiryGrace"/> for clock
/// skew) the cache itself has dropped the entry, so the tracker prunes it too.
/// On top of that, at most <see cref="MaxTrackedEntries"/> cache keys are tracked:
/// when the index is full, <see cref="RegisterEntry"/> returns
/// <see langword="false"/> and the caller must not store the entry, so a cached
/// value can never exist without the tracking that lets a document change evict it.
/// </para>
/// </summary>
public sealed class CachedDependencyTracker
{
    /// <summary>The default cap on tracked cache keys.</summary>
    public const int DefaultMaxTrackedEntries = 100_000;

    /// <summary>The retention used when a registration does not say how long its entry lives.</summary>
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromHours(1);

    /// <summary>Extra time a key stays tracked after its TTL, to cover clock skew with the cache server.</summary>
    public static readonly TimeSpan ExpiryGrace = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly TimeProvider _time;

    // cacheKey -> when its tracking expires + the chunk ids it cited.
    private readonly Dictionary<string, TrackedEntry> _entries = new(StringComparer.Ordinal);

    // chunkId -> the cache keys whose entries cited that chunk.
    private readonly Dictionary<string, HashSet<string>> _keysByChunk = new(StringComparer.Ordinal);

    // documentId -> the chunk ids known to belong to that document.
    private readonly Dictionary<string, HashSet<string>> _chunksByDocument = new(StringComparer.Ordinal);

    // Chunks registered through RegisterDocumentChunks: kept even when no entry cites them.
    private readonly HashSet<string> _explicitChunks = new(StringComparer.Ordinal);

    private DateTimeOffset _nextSweep;

    /// <summary>Create a tracker.</summary>
    /// <param name="timeProvider">The clock used for expiry. <see langword="null"/> uses <see cref="TimeProvider.System"/>.</param>
    /// <param name="maxTrackedEntries">The cap on tracked cache keys. Defaults to <see cref="DefaultMaxTrackedEntries"/>.</param>
    public CachedDependencyTracker(TimeProvider? timeProvider = null, int maxTrackedEntries = DefaultMaxTrackedEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTrackedEntries);
        _time = timeProvider ?? TimeProvider.System;
        MaxTrackedEntries = maxTrackedEntries;
        _nextSweep = _time.GetUtcNow() + SweepInterval;
    }

    /// <summary>The cap on tracked cache keys.</summary>
    public int MaxTrackedEntries { get; }

    /// <summary>The number of cache keys currently tracked (expired keys may linger until the next sweep).</summary>
    public int TrackedEntryCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Record that the cache entry <paramref name="cacheKey"/> was produced from
    /// the given <paramref name="citedChunkIds"/>. Called by the response and
    /// retrieval caches before they store an entry. The chunk → document link is
    /// derived from the stable <c>{DocumentId}#{ChunkIndex}</c> id form, so the
    /// document side of the index is populated as a side effect.
    /// </summary>
    /// <param name="cacheKey">The cache key of the stored entry.</param>
    /// <param name="citedChunkIds">The chunk ids the entry was derived from.</param>
    /// <param name="timeToLive">
    /// How long the cache keeps the entry. The key is pruned from the index once it
    /// has passed. <see langword="null"/> uses <see cref="DefaultRetention"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the entry is tracked; <see langword="false"/> when
    /// the index is full, in which case the caller must not store the entry.
    /// </returns>
    public bool RegisterEntry(string cacheKey, IEnumerable<string> citedChunkIds, TimeSpan? timeToLive = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        ArgumentNullException.ThrowIfNull(citedChunkIds);

        var chunkIds = citedChunkIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (now >= _nextSweep)
            {
                PruneExpired(now);
            }

            if (_entries.ContainsKey(cacheKey))
            {
                // Re-registration replaces the previous citation set.
                RemoveEntry(cacheKey);
            }
            else if (_entries.Count >= MaxTrackedEntries)
            {
                PruneExpired(now);
                if (_entries.Count >= MaxTrackedEntries)
                {
                    return false;
                }
            }

            var expiresAt = now + (timeToLive ?? DefaultRetention) + ExpiryGrace;
            _entries[cacheKey] = new TrackedEntry(expiresAt, chunkIds);

            foreach (var chunkId in chunkIds)
            {
                GetOrAdd(_keysByChunk, chunkId).Add(cacheKey);

                // Derive the owning document from the stable {DocumentId}#{ChunkIndex}
                // id so "which chunks belong to D" stays in sync without a second call.
                var documentId = DocumentIdOf(chunkId);
                if (documentId is not null)
                {
                    GetOrAdd(_chunksByDocument, documentId).Add(chunkId);
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Explicitly associate <paramref name="chunkIds"/> with
    /// <paramref name="documentId"/>. Useful when the ingest pipeline knows a
    /// document's chunk set independently of any cache entry (e.g. on re-ingest).
    /// These associations are bounded by the corpus and are never pruned.
    /// </summary>
    public void RegisterDocumentChunks(string documentId, IEnumerable<string> chunkIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(chunkIds);

        lock (_gate)
        {
            var chunks = GetOrAdd(_chunksByDocument, documentId);
            foreach (var chunkId in chunkIds)
            {
                if (!string.IsNullOrWhiteSpace(chunkId))
                {
                    chunks.Add(chunkId);
                    _explicitChunks.Add(chunkId);
                }
            }
        }
    }

    /// <summary>The chunk ids currently known to belong to <paramref name="documentId"/>.</summary>
    public IReadOnlyCollection<string> ChunksForDocument(string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        lock (_gate)
        {
            return _chunksByDocument.TryGetValue(documentId, out var chunks)
                ? chunks.ToArray()
                : [];
        }
    }

    /// <summary>
    /// The cache keys that cited any of the given <paramref name="chunkIds"/>,
    /// de-duplicated across chunks (one entry can cite several chunks of the same
    /// document). Returned keys are removed from the index — invalidation consumes
    /// them, so a second change to the same document does not re-evict the same
    /// (now-absent) keys.
    /// </summary>
    public IReadOnlyCollection<string> DrainKeysForChunks(IEnumerable<string> chunkIds)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        lock (_gate)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chunkId in chunkIds)
            {
                if (_keysByChunk.TryGetValue(chunkId, out var cited))
                {
                    keys.UnionWith(cited);
                }
            }

            foreach (var key in keys)
            {
                RemoveEntry(key);
            }

            return keys;
        }
    }

    // Caller holds _gate.
    private void PruneExpired(DateTimeOffset now)
    {
        var expired = _entries.Where(e => e.Value.ExpiresAt <= now).Select(e => e.Key).ToList();
        foreach (var key in expired)
        {
            RemoveEntry(key);
        }

        _nextSweep = now + SweepInterval;
    }

    // Caller holds _gate. Unlinks the key from every chunk it cited, and drops
    // chunk/document rows that no longer lead anywhere.
    private void RemoveEntry(string cacheKey)
    {
        if (!_entries.Remove(cacheKey, out var entry))
        {
            return;
        }

        foreach (var chunkId in entry.ChunkIds)
        {
            if (!_keysByChunk.TryGetValue(chunkId, out var keys))
            {
                continue;
            }

            keys.Remove(cacheKey);
            if (keys.Count > 0)
            {
                continue;
            }

            _keysByChunk.Remove(chunkId);
            var documentId = DocumentIdOf(chunkId);
            if (documentId is not null
                && !_explicitChunks.Contains(chunkId)
                && _chunksByDocument.TryGetValue(documentId, out var chunks))
            {
                chunks.Remove(chunkId);
                if (chunks.Count == 0)
                {
                    _chunksByDocument.Remove(documentId);
                }
            }
        }
    }

    private static HashSet<string> GetOrAdd(Dictionary<string, HashSet<string>> map, string key)
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            map[key] = set;
        }

        return set;
    }

    private static string? DocumentIdOf(string chunkId)
    {
        int hash = chunkId.IndexOf('#', StringComparison.Ordinal);
        return hash > 0 ? chunkId[..hash] : null;
    }

    private sealed record TrackedEntry(DateTimeOffset ExpiresAt, string[] ChunkIds);
}
