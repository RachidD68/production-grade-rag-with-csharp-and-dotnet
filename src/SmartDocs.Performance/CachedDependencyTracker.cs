using SmartDocs.Core.Documents;

namespace SmartDocs.Performance;

/// <summary>
/// The reverse-dependency index behind document-scoped cache invalidation
/// (Ch 24). It answers the two questions <see cref="CacheInvalidator"/> needs
/// when a document is published again, changed or deleted:
/// <list type="number">
///   <item><description>"Which rows belong to document D of tenant T?" — built as rows are seen.</description></item>
///   <item><description>"Which cache entries cited row X?" — built as the response and
///   retrieval caches register the rows each entry was derived from.</description></item>
/// </list>
///
/// <para>
/// A row is identified by its <see cref="StorageKey"/> (tenant, chunk id, version), never
/// by its chunk id alone: two tenants may both own <c>doc-1#0</c>, and two versions of one
/// chunk coexist between publish and collect. A document is identified by
/// (tenant, document id), so a publish in tenant A never evicts tenant B's entries.
/// </para>
/// <para>
/// Composing the two gives the document → rows → cache-entries path: a single
/// changed document resolves to every cache key that cited any of its rows,
/// without scanning the cache (which <see cref="Microsoft.Extensions.Caching.Distributed.IDistributedCache"/>
/// cannot enumerate anyway). The maps are in-process; a real deployment would
/// persist them or use Redis key tags, but the contract is the same. The
/// content-addressable embedding cache is deliberately <em>not</em> tracked
/// here — its entries are keyed by text and model, so they never go stale on a
/// document change.
/// </para>
/// <para>
/// <b>Generations are ignored.</b> Neither a row (<see cref="StorageKey"/>) nor a document
/// (tenant, document id) names an index generation, and <c>DocumentKey.IndexGeneration</c>
/// is dropped when a publication is resolved. A publish of a document in one generation
/// therefore also evicts the entries that cited the same document (or the same row) in
/// another generation: it over-evicts across generations, never under-evicts.
/// </para>
/// <para>
/// <b>In-process only.</b> The maps live in this process. When several instances share one
/// Redis-backed <see cref="Microsoft.Extensions.Caching.Distributed.IDistributedCache"/>, a
/// publication observed by one instance evicts only the keys that instance registered; an
/// entry a sibling instance stored is not in this index, so it stays until its TTL. A
/// deployment that needs cross-instance eviction persists the index (or uses Redis key tags
/// or keyspace notifications) instead.
/// </para>
/// <para>
/// The index is <b>bounded</b>. Each registration carries the cache entry's
/// time-to-live; once it has passed (plus <see cref="ExpiryGrace"/> for clock
/// skew) the cache itself has dropped the entry, so the tracker prunes it too.
/// On top of that, at most <see cref="MaxTrackedEntries"/> cache keys are tracked:
/// when the index is full, <see cref="RegisterEntry(string, IEnumerable{DocumentChunk}, TimeSpan?)"/> returns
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

    // cacheKey -> when its tracking expires + the rows it cited.
    private readonly Dictionary<string, TrackedEntry> _entries = new(StringComparer.Ordinal);

    // row -> the cache keys whose entries cited that row.
    private readonly Dictionary<StorageKey, HashSet<string>> _keysByRow = [];

    // (tenant, document) -> the rows known to belong to that document.
    private readonly Dictionary<DocumentRef, HashSet<StorageKey>> _rowsByDocument = [];

    // Rows registered through RegisterDocumentChunks: kept even when no entry cites them.
    private readonly HashSet<StorageKey> _explicitRows = [];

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
    /// Record that the cache entry <paramref name="cacheKey"/> was produced from the
    /// <paramref name="citedChunks"/>. Called by the response and retrieval caches before
    /// they store an entry. Each chunk is tracked by its <see cref="DocumentChunk.StorageKey"/>
    /// under (<see cref="DocumentMetadata.TenantId"/>, <see cref="DocumentChunk.DocumentId"/>).
    /// </summary>
    /// <param name="cacheKey">The cache key of the stored entry.</param>
    /// <param name="citedChunks">The chunks the entry was derived from.</param>
    /// <param name="timeToLive">
    /// How long the cache keeps the entry. The key is pruned from the index once it
    /// has passed. <see langword="null"/> uses <see cref="DefaultRetention"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the entry is tracked; <see langword="false"/> when
    /// the index is full, in which case the caller must not store the entry.
    /// </returns>
    public bool RegisterEntry(string cacheKey, IEnumerable<DocumentChunk> citedChunks, TimeSpan? timeToLive = null)
    {
        ArgumentNullException.ThrowIfNull(citedChunks);
        return Register(cacheKey, citedChunks.Select(c => new TrackedRow(c.StorageKey, c.DocumentId)), timeToLive);
    }

    /// <summary>
    /// Record that <paramref name="cacheKey"/> cited the <em>unstamped</em> rows
    /// <paramref name="citedChunkIds"/> (no tenant, no version). The owning document is
    /// derived from the <c>{DocumentId}#{ChunkIndex}</c> id form. Kept for callers that
    /// predate storage keys; stamped rows go through the <see cref="DocumentChunk"/> overload.
    /// </summary>
    /// <param name="cacheKey">The cache key of the stored entry.</param>
    /// <param name="citedChunkIds">The chunk ids the entry was derived from.</param>
    /// <param name="timeToLive">How long the cache keeps the entry; <see langword="null"/> uses <see cref="DefaultRetention"/>.</param>
    /// <returns><see langword="false"/> when the index is full and the entry must not be stored.</returns>
    public bool RegisterEntry(string cacheKey, IEnumerable<string> citedChunkIds, TimeSpan? timeToLive = null)
    {
        ArgumentNullException.ThrowIfNull(citedChunkIds);
        return Register(
            cacheKey,
            citedChunkIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => new TrackedRow(StorageKey.Unstamped(id), DocumentIdOf(id))),
            timeToLive);
    }

    /// <summary>
    /// Explicitly associate <em>unstamped</em> <paramref name="chunkIds"/> with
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
            var rows = GetOrAdd(_rowsByDocument, new DocumentRef(null, documentId));
            foreach (var chunkId in chunkIds)
            {
                if (!string.IsNullOrWhiteSpace(chunkId))
                {
                    var key = StorageKey.Unstamped(chunkId);
                    rows.Add(key);
                    _explicitRows.Add(key);
                }
            }
        }
    }

    /// <summary>The rows currently known to belong to document <paramref name="documentId"/> of <paramref name="tenantId"/>.</summary>
    /// <param name="tenantId">The owning tenant; <see langword="null"/> for unstamped rows.</param>
    /// <param name="documentId">The document id.</param>
    public IReadOnlyCollection<StorageKey> StorageKeysForDocument(string? tenantId, string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        lock (_gate)
        {
            return _rowsByDocument.TryGetValue(new DocumentRef(tenantId, documentId), out var rows)
                ? [.. rows]
                : [];
        }
    }

    /// <summary>
    /// The chunk ids currently known to belong to <paramref name="documentId"/>, in
    /// <em>every</em> tenant and version. A document id alone names no tenant, so this view
    /// over-approximates; tenant-aware callers use <see cref="StorageKeysForDocument"/>.
    /// </summary>
    public IReadOnlyCollection<string> ChunksForDocument(string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        lock (_gate)
        {
            return _rowsByDocument
                .Where(d => string.Equals(d.Key.DocumentId, documentId, StringComparison.Ordinal))
                .SelectMany(d => d.Value)
                .Select(k => k.ChunkId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <summary>
    /// The cache keys that cited any of the given rows, de-duplicated (one entry can cite
    /// several rows of the same document). Returned keys are removed from the index —
    /// invalidation consumes them, so a second change to the same document does not
    /// re-evict the same (now-absent) keys.
    /// </summary>
    public IReadOnlyCollection<string> DrainKeysForStorageKeys(IEnumerable<StorageKey> storageKeys)
    {
        ArgumentNullException.ThrowIfNull(storageKeys);
        lock (_gate)
        {
            return Drain(storageKeys);
        }
    }

    /// <summary>
    /// The cache keys that cited any row whose chunk id is in <paramref name="chunkIds"/>,
    /// in <em>every</em> tenant and version (a chunk id alone names neither). Returned keys
    /// are removed from the index, as with <see cref="DrainKeysForStorageKeys"/>.
    /// </summary>
    public IReadOnlyCollection<string> DrainKeysForChunks(IEnumerable<string> chunkIds)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        var wanted = chunkIds.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            List<StorageKey> rows = [.. _keysByRow.Keys.Where(k => wanted.Contains(k.ChunkId))];
            return Drain(rows);
        }
    }

    /// <summary>
    /// Every tracked cache key, removed from the index: what a generation move or a
    /// listener resync evicts. Rows registered through <see cref="RegisterDocumentChunks"/>
    /// stay known; they are bounded by the corpus and cite no entry.
    /// </summary>
    public IReadOnlyCollection<string> DrainAll()
    {
        lock (_gate)
        {
            var keys = _entries.Keys.ToArray();
            foreach (var key in keys)
            {
                RemoveEntry(key);
            }
            return keys;
        }
    }

    // Caller holds _gate.
    private HashSet<string> Drain(IEnumerable<StorageKey> storageKeys)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in storageKeys)
        {
            if (_keysByRow.TryGetValue(row, out var cited))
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

    private bool Register(string cacheKey, IEnumerable<TrackedRow> cited, TimeSpan? timeToLive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        var rows = cited.Distinct().ToArray();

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
            _entries[cacheKey] = new TrackedEntry(expiresAt, rows);

            foreach (var row in rows)
            {
                GetOrAdd(_keysByRow, row.Key).Add(cacheKey);
                if (row.DocumentId is not null)
                {
                    GetOrAdd(_rowsByDocument, new DocumentRef(row.Key.TenantId, row.DocumentId)).Add(row.Key);
                }
            }

            return true;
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

    // Caller holds _gate. Unlinks the key from every row it cited, and drops
    // row/document entries that no longer lead anywhere.
    private void RemoveEntry(string cacheKey)
    {
        if (!_entries.Remove(cacheKey, out var entry))
        {
            return;
        }

        foreach (var row in entry.Rows)
        {
            if (!_keysByRow.TryGetValue(row.Key, out var keys))
            {
                continue;
            }

            keys.Remove(cacheKey);
            if (keys.Count > 0)
            {
                continue;
            }

            _keysByRow.Remove(row.Key);
            var document = new DocumentRef(row.Key.TenantId, row.DocumentId ?? string.Empty);
            if (row.DocumentId is not null
                && !_explicitRows.Contains(row.Key)
                && _rowsByDocument.TryGetValue(document, out var rows))
            {
                rows.Remove(row.Key);
                if (rows.Count == 0)
                {
                    _rowsByDocument.Remove(document);
                }
            }
        }
    }

    private static HashSet<TValue> GetOrAdd<TKey, TValue>(Dictionary<TKey, HashSet<TValue>> map, TKey key)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = [];
            map[key] = set;
        }

        return set;
    }

    private static string? DocumentIdOf(string chunkId)
    {
        int hash = chunkId.IndexOf('#', StringComparison.Ordinal);
        return hash > 0 ? chunkId[..hash] : null;
    }

    private readonly record struct DocumentRef(string? TenantId, string DocumentId);

    private readonly record struct TrackedRow(StorageKey Key, string? DocumentId);

    private sealed record TrackedEntry(DateTimeOffset ExpiresAt, TrackedRow[] Rows);
}
