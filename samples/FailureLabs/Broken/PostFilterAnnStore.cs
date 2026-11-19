// BROKEN ON PURPOSE (failure lab "filtered-ann-recall", Chapter 28).
//
// The defect it reproduces: tenant filtering applied AFTER an approximate
// nearest-neighbour search. An HNSW index explores a candidate list of size ef and
// returns the best ef points over the WHOLE index; a store that then drops the points
// the caller may not see keeps only what survived. For a tenant that owns 2 % of the
// rows, the ef candidates are almost all someone else's, and the tenant's recall
// collapses to about zero. Nothing errors and nothing leaks: the answers are just
// empty or poor, and only for the small tenants.
//
// This is the "search, then filter" shape of an adapter that ignores the filter
// argument, or of a hand-written loop around a vector database's top-k call. The fix
// is AuthorizedVectorStore (src/SmartDocs.Retrieval/Authorization): the tenant filter
// is a PRE-filter the index applies while it searches, with an over-fetch loop for
// the exit check. Never compose this type outside the lab.
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.FailureLabs.Broken;

/// <summary>
/// Searches the top <see cref="Ef"/> candidates over every tenant, then keeps the ones
/// the ambient <see cref="RetrievalContext"/> permits. Broken by design; reference only.
/// </summary>
internal sealed class PostFilterAnnStore(IVectorStore inner, IRetrievalContextAccessor accessor, int ef = PostFilterAnnStore.DefaultEf) : IVectorStore
{
    public const int DefaultEf = 50;

    private readonly IVectorStore _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly IRetrievalContextAccessor _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));

    /// <summary>The size of the candidate list the approximate search returns.</summary>
    public int Ef { get; } = ef > 0 ? ef : throw new ArgumentOutOfRangeException(nameof(ef));

    /// <summary>How many of the last search's candidates the caller was allowed to see.</summary>
    public int LastPermittedCandidates { get; private set; }

    public string CollectionName => _inner.CollectionName;

    public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => _inner.EnsureCollectionExistsAsync(cancellationToken);

    public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        _inner.UpsertAsync(chunks, cancellationToken);

    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var context = _accessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);

        // THE DEFECT: the filter is not passed to the index. The search ranks every
        // tenant's rows and returns its ef best; the tenant filter runs afterwards.
        var candidates = await _inner.SearchAsync(queryVector, Ef, filter: null, cancellationToken).ConfigureAwait(false);
        var postFilter = filter is null ? context.ToFilter() : context.ToFilter().And(filter);
        List<RetrievalResult> permitted = [.. candidates.Where(c => postFilter.Matches(c.Chunk.Metadata))];
        LastPermittedCandidates = permitted.Count;
        return [.. permitted.Take(topK)];
    }

    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) =>
        _inner.DeleteAsync(chunkIds, cancellationToken);

    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default) =>
        _inner.DeleteByStorageKeyAsync(keys, cancellationToken);
}
