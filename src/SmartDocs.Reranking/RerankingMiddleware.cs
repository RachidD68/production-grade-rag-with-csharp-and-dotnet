using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking.Authorization;

namespace SmartDocs.Reranking;

/// <summary>
/// IRetriever decorator that runs the inner retriever with a wider
/// candidate count, then reranks down to the user's requested topK.
/// Implements the production-default
/// <em>retrieve-broadly, rerank-precisely</em> pattern.
/// <para>
/// An optional <see cref="MinScore"/> relevance floor (default <c>0.0</c> =
/// off) drops every reranked result whose score is below the threshold. The
/// floor can return <em>fewer</em> than <c>topK</c> results — or an empty
/// list when nothing clears the bar. That is intentional: an empty source
/// set lets the generator abstain with the grounded "I don't know" answer
/// rather than ground a response in weak passages.
/// </para>
/// <para>
/// Contract: the middleware reranks once per <see cref="RetrieveAsync"/> call.
/// Do not stack it, and do not rerank its output again with the same
/// <see cref="IReranker"/>; <c>AddSmartDocsReranking()</c> refuses to wrap an
/// existing <see cref="RerankingMiddleware"/>.
/// </para>
/// <para>
/// Authorization: when a <see cref="IDisclosureGuard"/> and an
/// <see cref="IRetrievalContextAccessor"/> are supplied and the reranker implements
/// <see cref="IExternalReranker"/> (candidate text leaves the process: Cohere, an LLM
/// judge), the reranker is wrapped in an <see cref="AuthorizingReranker"/>, so the
/// candidates cross the <see cref="DisclosureBoundary.ExternalReranker"/> guard first.
/// An in-process reranker (ONNX) receives the inner retriever's already-authorized list
/// unguarded. Without a guard the candidates go to the reranker unchanged, and the inner
/// retriever must already enforce the caller's authorization; <c>AddSmartDocsReranking()</c>
/// refuses that combination for an <see cref="IExternalReranker"/>, and the API composition
/// check refuses a registered middleware whose <see cref="Reranker"/> is an unguarded one.
/// </para>
/// </summary>
public sealed class RerankingMiddleware : IDecoratingRetriever
{
    private readonly IRetriever _inner;
    private readonly IReranker _reranker;

    /// <inheritdoc />
    public IRetriever Inner => _inner;

    /// <summary>
    /// The reranker the candidates go to: an <see cref="AuthorizingReranker"/> around an
    /// <see cref="IExternalReranker"/> when a guard was supplied, otherwise the reranker as given.
    /// </summary>
    public IReranker Reranker => _reranker;

    /// <summary>How many candidates to pull from the inner retriever before reranking.</summary>
    public int CandidateCount { get; }

    /// <summary>
    /// Minimum reranked relevance score a result must reach to survive. A value
    /// of <c>0.0</c> (the default) disables the floor and preserves the prior
    /// behavior. When greater than zero, results scoring below it are dropped,
    /// which may yield fewer than <c>topK</c> results or an empty list.
    /// </summary>
    public double MinScore { get; }

    /// <summary>Create the middleware.</summary>
    /// <param name="inner">The retriever whose candidates are reranked.</param>
    /// <param name="reranker">The reranker.</param>
    /// <param name="candidateCount">How many candidates to pull before reranking.</param>
    /// <param name="minScore">The relevance floor; <c>0.0</c> disables it.</param>
    /// <param name="accessor">The ambient context accessor; required with <paramref name="guard"/>.</param>
    /// <param name="guard">When set, an <see cref="IExternalReranker"/> is wrapped in an <see cref="AuthorizingReranker"/>.</param>
    public RerankingMiddleware(
        IRetriever inner,
        IReranker reranker,
        int candidateCount = 20,
        double minScore = 0.0,
        IRetrievalContextAccessor? accessor = null,
        IDisclosureGuard? guard = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(reranker);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(candidateCount);
        ArgumentOutOfRangeException.ThrowIfNegative(minScore);
        if (guard is not null && accessor is null)
        {
            throw new ArgumentNullException(nameof(accessor), "A disclosure guard needs the ambient context accessor.");
        }
        _inner = inner;
        _reranker = reranker is IExternalReranker && guard is not null
            ? new AuthorizingReranker(reranker, accessor!, guard)
            : reranker;
        CandidateCount = candidateCount;
        MinScore = minScore;
    }

    public string Strategy => $"{_inner.Strategy}+rerank({_reranker.Implementation})";

    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        var candidateK = Math.Max(CandidateCount, topK);
        var candidates = await _inner.RetrieveAsync(query, candidateK, cancellationToken).ConfigureAwait(false);
        var reranked = await _reranker.RerankAsync(query, candidates, topK, cancellationToken).ConfigureAwait(false);

        if (MinScore > 0.0)
        {
            // Drop weak passages below the floor, preserving the reranked order.
            // May return fewer than topK — or empty — so the generator can abstain.
            return [.. reranked.Where(r => r.Score >= MinScore)];
        }

        return reranked;
    }
}
