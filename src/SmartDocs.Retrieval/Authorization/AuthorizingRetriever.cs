using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Authorization;

/// <summary>
/// The retriever-exit boundary (<see cref="DisclosureBoundary.VectorSearch"/>) for
/// retrievers that query their own index instead of going through
/// <see cref="AuthorizedVectorStore"/> (the native hybrid retrievers, graph retrieval).
/// Their output crosses the same guard before anything downstream sees it.
/// </summary>
/// <remarks>
/// It does not over-fetch: a retriever with its own store must also push
/// <c>ctx.ToFilter()</c> into its native query, so denials here are rare and the caller
/// may receive fewer than <c>topK</c> results. Reference type, not printed.
/// </remarks>
public sealed class AuthorizingRetriever : IRetriever
{
    private readonly IRetriever _inner;
    private readonly IRetrievalContextAccessor _accessor;
    private readonly IDisclosureGuard _guard;

    /// <summary>Wrap <paramref name="inner"/>.</summary>
    public AuthorizingRetriever(IRetriever inner, IRetrievalContextAccessor accessor, IDisclosureGuard guard)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(guard);
        _inner = inner;
        _accessor = accessor;
        _guard = guard;
    }

    /// <summary>The wrapped retriever.</summary>
    public IRetriever Inner => _inner;

    /// <inheritdoc />
    public string Strategy => _inner.Strategy + "+authorized";

    /// <inheritdoc />
    /// <exception cref="RetrievalContextRequiredException">No ambient context: the inner retriever is not called.</exception>
    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default)
    {
        var ctx = _accessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        var hits = await _inner.RetrieveAsync(query, topK, cancellationToken).ConfigureAwait(false);
        var result = await _guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, hits, cancellationToken).ConfigureAwait(false);
        return result.Permitted;
    }
}
