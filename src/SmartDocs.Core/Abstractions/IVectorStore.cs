using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.Core.Abstractions;

/// <summary>
/// SmartDocs' domain port for any vector database. Different from
/// <c>Microsoft.Extensions.VectorData.VectorStore</c> (which is the abstract
/// class adapters target) by intent: this interface is shaped around
/// SmartDocs domain types (<see cref="EmbeddedChunk"/>, <see cref="RetrievalResult"/>)
/// and exposes only the operations the book actually uses.
/// Chapter 6 ships the Qdrant, Azure AI Search, and in-memory adapters.
/// </summary>
public interface IVectorStore
{
    /// <summary>The logical collection / index name.</summary>
    string CollectionName { get; }

    /// <summary>Idempotently create the underlying collection if it does not yet exist.</summary>
    Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default);

    /// <summary>Insert or update a batch of embedded chunks.</summary>
    Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default);

    /// <summary>
    /// Search for the <paramref name="topK"/> chunks whose vectors are most
    /// similar to <paramref name="queryVector"/>. The semantic of "most similar"
    /// (cosine, dot product, Euclidean) is fixed at collection-creation time
    /// per the underlying store's configuration; see Ch 3 for the distance-metric
    /// trade-offs.
    /// </summary>
    /// <param name="queryVector">The query embedding to rank candidates against.</param>
    /// <param name="topK">Maximum number of results to return.</param>
    /// <param name="filter">
    /// Optional metadata pre-filter (Chapter 11). When non-null, the store
    /// restricts the candidate set to chunks whose <see cref="DocumentMetadata"/>
    /// satisfies the filter <em>before</em> ranking — a true pre-filter, not a
    /// post-filter — so the top-K is drawn from the matching subset.
    /// <see langword="null"/> (the default) matches all chunks.
    /// </param>
    /// <param name="cancellationToken">Cancels the search.</param>
    Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete rows by chunk id. Matches <em>unstamped</em> rows only (rows whose
    /// <see cref="StorageKey"/> is <c>StorageKey.Unstamped(chunkId)</c>), which is
    /// every row a pre-second-edition caller ever wrote. A row stamped with a tenant
    /// or a version is never deleted by chunk id alone: use
    /// <see cref="DeleteByStorageKeyAsync"/>.
    /// </summary>
    Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete the rows with the given storage keys. Two tenants can own the same chunk
    /// id, and two versions of one chunk coexist between publish and collect, so a
    /// stamped row is addressed by its full key.
    /// </summary>
    /// <remarks>
    /// The default implementation serves stores that predate storage keys: when every
    /// key is unstamped it delegates to <see cref="DeleteAsync"/>; otherwise it throws
    /// <see cref="NotSupportedException"/> naming the store type, rather than deleting
    /// the wrong rows. Stores that hold stamped rows override it.
    /// </remarks>
    Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var all = keys.ToList();
        if (all.Exists(k => k.IsStamped))
        {
            throw new NotSupportedException(
                $"{GetType().Name} cannot delete stamped rows by storage key; it supports unstamped keys only. Override DeleteByStorageKeyAsync.");
        }
        return DeleteAsync(all.Select(k => k.ChunkId), cancellationToken);
    }
}
