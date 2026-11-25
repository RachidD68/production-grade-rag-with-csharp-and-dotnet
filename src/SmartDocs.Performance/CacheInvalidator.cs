using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;

namespace SmartDocs.Performance;

/// <summary>
/// Signal that a document changed (was re-ingested, edited, or deleted) and any
/// cached answers or retrievals derived from it are now stale.
/// </summary>
/// <param name="DocumentId">The id of the document whose content changed.</param>
public sealed record DocumentChangedEvent(string DocumentId);

/// <summary>
/// Evicts cached entries that depend on a document when that document changes.
/// The response and retrieval caches (Ch 24, Layers 1–2) can otherwise serve a
/// stale answer indefinitely — a cache hit hides every retrieval-side change.
/// This is the missing piece the chapter's Warning box describes.
/// </summary>
public interface ICacheInvalidator
{
    /// <summary>
    /// Record that the cache entry <paramref name="cacheKey"/> was produced
    /// using content from <paramref name="documentId"/>, so a later change to
    /// that document evicts this entry.
    /// </summary>
    void Track(string documentId, string cacheKey);

    /// <summary>Evict every tracked entry that depends on the changed document.</summary>
    Task InvalidateAsync(DocumentChangedEvent changed, CancellationToken cancellationToken = default);
}

/// <summary>
/// A minimal event-driven <see cref="ICacheInvalidator"/>, and the
/// <see cref="IPublicationObserver"/> that evicts the cached answers and retrievals
/// that cited a document when the registry publishes a new version of it.
/// <para>
/// Because <see cref="IDistributedCache"/> exposes no key enumeration, it keeps
/// in-process reverse indexes: document id → cache keys for <see cref="Track"/>, and
/// (through <see cref="CachedDependencyTracker"/>) storage key → cache keys for the
/// publication path. A real deployment would persist them (or use Redis key tags /
/// a keyspace-notification listener) so they survive a restart — the contract is
/// the same.
/// </para>
/// </summary>
public sealed class CacheInvalidator : ICacheInvalidator, IPublicationObserver
{
    private readonly IDistributedCache _cache;
    private readonly CachedDependencyTracker? _dependencies;
    private readonly IMemoryCache? _memory;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _keysByDocument =
        new(StringComparer.Ordinal);

    /// <summary>Create an invalidator that evicts from <paramref name="cache"/>.</summary>
    public CacheInvalidator(IDistributedCache cache)
        : this(cache, dependencies: null)
    {
    }

    /// <summary>
    /// Create an invalidator that evicts from <paramref name="cache"/> and, when a
    /// <paramref name="dependencies"/> tracker is supplied, supports the
    /// document → rows → cache-entries path of <see cref="InvalidateForDocumentAsync(string, string, CancellationToken)"/>
    /// and <see cref="OnPublishedAsync"/>.
    /// </summary>
    /// <param name="cache">The distributed cache to evict from.</param>
    /// <param name="dependencies">
    /// The reverse-dependency index the response and retrieval caches register
    /// cited rows with. Pass <see langword="null"/> for the document-key tracking only.
    /// </param>
    public CacheInvalidator(IDistributedCache cache, CachedDependencyTracker? dependencies)
        : this(cache, dependencies, memory: null)
    {
    }

    /// <summary>
    /// Create an invalidator that evicts from <paramref name="cache"/> and also from the
    /// process-local <paramref name="memory"/> cache a <see cref="QueryCache"/> stores in.
    /// </summary>
    /// <param name="cache">The distributed cache to evict from.</param>
    /// <param name="dependencies">The reverse-dependency index the caches register cited rows with.</param>
    /// <param name="memory">
    /// The memory cache of the <see cref="QueryCache"/> built with the same
    /// <paramref name="dependencies"/>; every drained key is removed from it too. Cache keys
    /// are layer-prefixed, so removing a key from the cache that does not hold it is a no-op.
    /// </param>
    public CacheInvalidator(IDistributedCache cache, CachedDependencyTracker? dependencies, IMemoryCache? memory)
    {
        ArgumentNullException.ThrowIfNull(cache);
        _cache = cache;
        _dependencies = dependencies;
        _memory = memory;
    }

    /// <inheritdoc />
    public void Track(string documentId, string cacheKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        var keys = _keysByDocument.GetOrAdd(documentId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        keys[cacheKey] = 0;
    }

    /// <inheritdoc />
    public async Task InvalidateAsync(DocumentChangedEvent changed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changed);
        if (!_keysByDocument.TryRemove(changed.DocumentId, out var keys))
        {
            return;
        }

        await RemoveAsync(keys.Keys, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A document's published version changed (a new version, an ACL-only change, which
    /// is a new version too, or a delete): evict every response- and retrieval-cache entry
    /// that cited a row of that document in that tenant, and every entry that cited one
    /// of the <see cref="DocumentPublished.SupersededStorageKeys"/>. Other tenants'
    /// entries for the same document id are left alone.
    /// </summary>
    /// <param name="change">The publication change.</param>
    /// <param name="cancellationToken">Cancels the eviction.</param>
    /// <exception cref="InvalidOperationException">The invalidator has no <see cref="CachedDependencyTracker"/>.</exception>
    public async ValueTask OnPublishedAsync(DocumentPublished change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var dependencies = RequireDependencies(nameof(OnPublishedAsync));
        List<StorageKey> rows =
        [
            .. change.SupersededStorageKeys,
            .. dependencies.StorageKeysForDocument(change.Key.TenantId, change.Key.DocumentId),
        ];
        await RemoveAsync(dependencies.DrainKeysForStorageKeys(rows), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Evict every Layer-1 response-cache and Layer-2 retrieval-cache entry that
    /// cited a row of document <paramref name="documentId"/> owned by
    /// <paramref name="tenantId"/>. The path is document → rows → cache-entries: it
    /// resolves the document's storage keys via the <see cref="CachedDependencyTracker"/>,
    /// drains the cache keys those rows were cited by, and removes them.
    ///
    /// <para>
    /// The embedding cache is deliberately left alone: its entries are keyed by the
    /// text and the model identity, so a chunk whose text is unchanged keeps a valid
    /// embedding even when the document around it changed — re-embedding it would be
    /// wasted work.
    /// </para>
    /// <para>
    /// Only entries registered with the <see cref="CachedDependencyTracker"/> are
    /// reached — today the response and retrieval caches. The LazyGraphRAG summary
    /// cache (<c>ISummaryCache</c>) does <em>not</em> register its entries, so a
    /// document change does not evict graph summaries; they leave only through their
    /// own TTL or an explicit <c>ISummaryCache.EvictByEntityAsync</c> call.
    /// </para>
    /// </summary>
    /// <param name="tenantId">The owning tenant; <see langword="null"/> for unstamped rows.</param>
    /// <param name="documentId">The id of the document whose derived entries are now stale.</param>
    /// <param name="cancellationToken">Cancels the eviction.</param>
    /// <exception cref="InvalidOperationException">The invalidator has no <see cref="CachedDependencyTracker"/>.</exception>
    public async Task InvalidateForDocumentAsync(string? tenantId, string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        var dependencies = RequireDependencies(nameof(InvalidateForDocumentAsync));
        var rows = dependencies.StorageKeysForDocument(tenantId, documentId);
        await RemoveAsync(dependencies.DrainKeysForStorageKeys(rows), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Evict every entry that cited a row of <paramref name="documentId"/> in
    /// <em>every</em> tenant. A document id alone names no tenant, so this over-evicts
    /// (never under-evicts); callers that know the tenant use
    /// <see cref="InvalidateForDocumentAsync(string, string, CancellationToken)"/>.
    /// </summary>
    /// <param name="documentId">The id of the document whose derived entries are now stale.</param>
    /// <param name="cancellationToken">Cancels the eviction.</param>
    /// <exception cref="InvalidOperationException">The invalidator has no <see cref="CachedDependencyTracker"/>.</exception>
    public async Task InvalidateForDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        var dependencies = RequireDependencies(nameof(InvalidateForDocumentAsync));
        var keys = dependencies.DrainKeysForChunks(dependencies.ChunksForDocument(documentId));
        await RemoveAsync(keys, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Apply an invalidation received from the bus (<see cref="Caching.ICacheInvalidationBus"/>):
    /// a document message evicts what this process's tracker knows about that tenant's
    /// document and the superseded rows; a generation move or a resync evicts every tracked
    /// entry, and every key recorded through <see cref="Track"/>.
    /// </summary>
    /// <param name="message">The broadcast.</param>
    /// <param name="cancellationToken">Cancels the eviction.</param>
    /// <exception cref="InvalidOperationException">The invalidator has no <see cref="CachedDependencyTracker"/>.</exception>
    public async Task ApplyAsync(Caching.CacheInvalidationMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var dependencies = RequireDependencies(nameof(ApplyAsync));
        if (message.Kind == Caching.CacheInvalidationKind.DocumentPublished)
        {
            if (string.IsNullOrWhiteSpace(message.DocumentId))
            {
                return;
            }
            List<StorageKey> rows =
            [
                .. message.SupersededStorageKeys ?? [],
                .. dependencies.StorageKeysForDocument(message.TenantId, message.DocumentId),
            ];
            await RemoveAsync(dependencies.DrainKeysForStorageKeys(rows), cancellationToken).ConfigureAwait(false);
            return;
        }
        List<string> all = [.. dependencies.DrainAll()];
        foreach (var document in _keysByDocument.Keys)
        {
            if (_keysByDocument.TryRemove(document, out var keys))
            {
                all.AddRange(keys.Keys);
            }
        }
        await RemoveAsync(all.Distinct(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
    }

    private CachedDependencyTracker RequireDependencies(string caller) =>
        _dependencies ?? throw new InvalidOperationException(
            $"{caller} requires a CachedDependencyTracker; construct CacheInvalidator with one.");

    private async Task RemoveAsync(IEnumerable<string> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            _memory?.Remove(key);
            await _cache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }
}
