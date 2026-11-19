using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Reranking.Authorization;

/// <summary>
/// The external-reranker boundary (<see cref="DisclosureBoundary.ExternalReranker"/>):
/// the candidates are authorized for the ambient <see cref="RetrievalContext"/> before
/// their text leaves the process, so forbidden evidence never reaches a hosted reranker.
/// </summary>
/// <remarks>
/// <see cref="RerankingMiddleware"/> wraps only rerankers that implement
/// <see cref="IExternalReranker"/>. An in-process reranker (ONNX) receives the
/// already-authorized list unguarded. This type is not itself an
/// <see cref="IExternalReranker"/>, so it is never wrapped twice. Reference type, not printed.
/// </remarks>
public sealed class AuthorizingReranker : IReranker
{
    private readonly IReranker _inner;
    private readonly IRetrievalContextAccessor _accessor;
    private readonly IDisclosureGuard _guard;

    /// <summary>Wrap <paramref name="inner"/>.</summary>
    /// <param name="inner">The reranker the authorized candidates go to.</param>
    /// <param name="accessor">The ambient context accessor.</param>
    /// <param name="guard">The disclosure guard.</param>
    public AuthorizingReranker(IReranker inner, IRetrievalContextAccessor accessor, IDisclosureGuard guard)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(guard);
        _inner = inner;
        _accessor = accessor;
        _guard = guard;
    }

    /// <summary>The wrapped reranker.</summary>
    public IReranker Inner => _inner;

    /// <inheritdoc />
    public string Implementation => _inner.Implementation;

    /// <inheritdoc />
    /// <exception cref="RetrievalContextRequiredException">No ambient context: nothing is sent.</exception>
    public async Task<IReadOnlyList<RetrievalResult>> RerankAsync(
        string query,
        IReadOnlyList<RetrievalResult> candidates,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var ctx = _accessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.ExternalReranker);
        var result = await _guard.AuthorizeAsync(DisclosureBoundary.ExternalReranker, ctx, candidates, cancellationToken)
            .ConfigureAwait(false);
        if (result.Permitted.Count == 0)
        {
            return [];
        }
        return await _inner.RerankAsync(query, result.Permitted, topK, cancellationToken).ConfigureAwait(false);
    }
}
