using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.Retrieval.Authorization;

/// <summary>Over-fetch settings of <see cref="AuthorizedVectorStore"/>. Reference type, not printed.</summary>
public sealed record AuthorizedSearchOptions
{
    /// <summary>How much the candidate count grows when the guard denied too many rows.</summary>
    public int OverFetchFactor { get; init; } = 2;

    /// <summary>The largest candidate count the loop asks the inner store for.</summary>
    public int MaxCandidates { get; init; } = 200;
}

/// <summary>
/// The store-exit boundary (<see cref="DisclosureBoundary.VectorSearch"/>). Every search
/// reads the ambient <see cref="RetrievalContext"/> (none means denied), pre-filters the
/// inner store with <c>ctx.ToFilter() ∧ filter</c>, runs the <see cref="IDisclosureGuard"/>
/// on the page, and over-fetches when the guard withheld rows so the caller still gets
/// <c>topK</c> where the store has them.
/// </summary>
/// <remarks>
/// <para>
/// The pre-filter makes the loop rare: it only refills what the registry stages deny
/// (unknown ownership, a prepared or superseded version). There is no generation refresh
/// and no retry, because the inner store is the request's pinned physical index.
/// </para>
/// <para>
/// Wrap order: <c>AuthorizedVectorStore</c> → <c>ParentResolvingVectorStore</c> (when parent
/// resolution is on) → <see cref="GenerationRoutingVectorStore"/> → physical store, so the
/// guard checks the parent text that is actually disclosed. Writes and deletes pass through.
/// </para>
/// </remarks>
public sealed class AuthorizedVectorStore : IVectorStore
{
    private readonly IVectorStore _inner;
    private readonly IRetrievalContextAccessor _accessor;
    private readonly IDisclosureGuard _guard;
    private readonly AuthorizedSearchOptions _options;

    /// <summary>Wrap <paramref name="inner"/>.</summary>
    /// <param name="inner">The store of the pinned physical index (usually a <see cref="GenerationRoutingVectorStore"/>).</param>
    /// <param name="accessor">The ambient context accessor.</param>
    /// <param name="guard">The disclosure guard.</param>
    /// <param name="options">Over-fetch settings.</param>
    public AuthorizedVectorStore(IVectorStore inner, IRetrievalContextAccessor accessor, IDisclosureGuard guard, AuthorizedSearchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(guard);
        _options = options ?? new AuthorizedSearchOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.OverFetchFactor, 2, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxCandidates, nameof(options));
        _inner = inner;
        _accessor = accessor;
        _guard = guard;
    }

    /// <inheritdoc />
    public string CollectionName => _inner.CollectionName;

    /// <inheritdoc />
    public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) =>
        _inner.EnsureCollectionExistsAsync(cancellationToken);

    /// <inheritdoc />
    public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        _inner.UpsertAsync(chunks, cancellationToken);

    /// <inheritdoc />
    /// <exception cref="RetrievalContextRequiredException">No ambient context: access is denied by default.</exception>
    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        var ctx = _accessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        var preFilter = filter is null ? ctx.ToFilter() : ctx.ToFilter().And(filter);
        var want = topK;
        var ask = Math.Min(topK, _options.MaxCandidates);
        while (true)
        {
            var hits = await _inner.SearchAsync(queryVector, ask, preFilter, cancellationToken).ConfigureAwait(false);
            var result = await _guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, hits, cancellationToken).ConfigureAwait(false);
            if (result.Permitted.Count >= want || hits.Count < ask || ask >= _options.MaxCandidates)
            {
                return [.. result.Permitted.Take(want)];
            }
            ask = (int)Math.Min((long)ask * _options.OverFetchFactor, _options.MaxCandidates);
        }
    }

    /// <inheritdoc />
    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) =>
        _inner.DeleteAsync(chunkIds, cancellationToken);

    /// <inheritdoc />
    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default) =>
        _inner.DeleteByStorageKeyAsync(keys, cancellationToken);
}
