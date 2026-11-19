using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.Ingestion.Indexing;

/// <summary>
/// <see cref="IVectorStore"/> decorator for collections written by a fan-out
/// <see cref="IIndexingStrategy"/>. Writes pass straight through (each
/// representation is its own row, see <see cref="IndexedRepresentation"/>);
/// <see cref="SearchAsync"/> over-fetches, folds the hits back onto their
/// parent chunks with <see cref="IndexedRepresentation.CollapseToParents"/>,
/// and returns up to <c>topK</c> distinct parents (per tenant and version). Without it, a chunk with
/// three matching questions would fill three of the K slots with the same
/// passage.
/// </summary>
public sealed class ParentResolvingVectorStore : IVectorStore
{
    /// <summary>Ceiling on the over-fetch, as a multiple of <c>topK</c>.</summary>
    private const int MaxOverFetchMultiplier = 64;

    private readonly IVectorStore _inner;
    private readonly int _overFetchFactor;

    /// <summary>Wrap <paramref name="inner"/>.</summary>
    /// <param name="inner">The store that holds the representation rows.</param>
    /// <param name="overFetchFactor">
    /// How many raw hits to request per wanted parent on the first try
    /// (default 4; use the strategy's fan-out, e.g.
    /// <see cref="QueryIndexingStrategy.QuestionsPerChunk"/>). When the
    /// collapsed list is still short and the store returned everything asked
    /// for, the request is doubled, up to 64 × <c>topK</c>.
    /// </param>
    public ParentResolvingVectorStore(IVectorStore inner, int overFetchFactor = 4)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(overFetchFactor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(overFetchFactor, MaxOverFetchMultiplier);
        _inner = inner;
        _overFetchFactor = overFetchFactor;
    }

    /// <inheritdoc />
    public string CollectionName => _inner.CollectionName;

    /// <inheritdoc />
    public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) =>
        _inner.EnsureCollectionExistsAsync(cancellationToken);

    /// <inheritdoc />
    public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        _inner.UpsertAsync(chunks, cancellationToken);

    /// <summary>
    /// Search for the <paramref name="topK"/> distinct parent chunks whose
    /// best representation is most similar to <paramref name="queryVector"/>.
    /// Each result carries the parent's <see cref="DocumentChunk.ChunkId"/>
    /// and the best representation's score.
    /// </summary>
    /// <inheritdoc cref="IVectorStore.SearchAsync" />
    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);
        var ceiling = (long)topK * MaxOverFetchMultiplier;
        var request = (long)topK * _overFetchFactor;
        while (true)
        {
            var asked = (int)Math.Min(Math.Min(request, ceiling), int.MaxValue);
            var raw = await _inner.SearchAsync(queryVector, asked, filter, cancellationToken).ConfigureAwait(false);
            var parents = IndexedRepresentation.CollapseToParents(raw, topK);
            if (parents.Count >= topK || raw.Count < asked || asked >= ceiling)
            {
                return parents;
            }
            request *= 2;
        }
    }

    /// <summary>
    /// Delete rows by id. Pass representation ids, not just parent ids: see
    /// <see cref="IndexedRepresentation.CandidateIdsFor"/>.
    /// </summary>
    /// <inheritdoc cref="IVectorStore.DeleteAsync" />
    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) =>
        _inner.DeleteAsync(chunkIds, cancellationToken);

    /// <summary>
    /// Delete rows by storage key: passes straight through, so stamped (tenant or version)
    /// representation rows are deleted by the inner store. Pass the representation rows'
    /// keys, not just the parent's.
    /// </summary>
    /// <inheritdoc cref="IVectorStore.DeleteByStorageKeyAsync" />
    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default) =>
        _inner.DeleteByStorageKeyAsync(keys, cancellationToken);
}
