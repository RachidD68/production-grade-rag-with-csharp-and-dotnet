using System.ComponentModel;
using ModelContextProtocol.Server;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Reranking;

namespace SmartDocs.Mcp;

/// <summary>
/// MCP tool surface over the SmartDocs vector index. Registered via
/// <c>WithToolsFromAssembly()</c> / <c>WithTools&lt;SearchTool&gt;()</c>; the SDK
/// constructs one instance per call from DI, so the constructor parameters are
/// resolved fresh each invocation — which is exactly how the per-request
/// <see cref="ITenantContext"/> caller scope is applied.
/// <para>
/// <strong>Authorize before any outbound hop.</strong> The caller scope is a
/// <em>clearance / office / silo</em> scope (Chapter 11's
/// <see cref="Core.Authorization.SecurityContext"/>), derived from the
/// authenticated principal and never from the query. It is not tenant
/// isolation: <see cref="DocumentMetadata"/> carries no tenant identity. Both
/// tools push that scope into the store as a true pre-filter
/// (<see cref="IVectorStore.SearchAsync"/>'s <c>filter</c>), so the top-K is
/// drawn from chunks the caller may see. A post-filter would return short or
/// empty lists whenever the nearest chunks are out of scope, and would hand
/// out-of-scope text to the reranker, which may be a hosted service. The tool
/// re-checks the scope on the candidate pool before reranking and again at the
/// exit, as defense in depth against a store adapter that ignores the filter.
/// </para>
/// <para>
/// <strong>Rerank-count contract.</strong> <c>search</c> never reranks and
/// <c>search_and_rerank</c> reranks exactly once with the registered
/// <see cref="IReranker"/>. The tool therefore reads the store directly instead
/// of the registered <see cref="IRetriever"/>: a host that also called
/// <c>AddSmartDocsReranking()</c> has decorated <see cref="IRetriever"/> with
/// <see cref="RerankingMiddleware"/>, and going through it would rerank the plain
/// search and rerank <c>search_and_rerank</c> twice (two hosted calls per query).
/// The search is dense-only; a hybrid composition needs its own scoped port.
/// </para>
/// </summary>
[McpServerToolType]
public sealed class SearchTool
{
    private const int MaxK = 25;

    private readonly IEmbeddingService _embeddings;
    private readonly IVectorStore _store;
    private readonly IReranker _reranker;
    private readonly ITenantContext _tenant;

    /// <summary>
    /// Create the tool over the vector index, the reranker and the per-call caller scope.
    /// </summary>
    /// <param name="embeddings">Embeds the query (with the model's query prefix) for the store search.</param>
    /// <param name="store">The vector index; searched with the caller scope as a pre-filter.</param>
    /// <param name="reranker">Used once by <c>search_and_rerank</c>, never by <c>search</c>.</param>
    /// <param name="tenant">The caller's clearance / office / silo scope for this request.</param>
    public SearchTool(IEmbeddingService embeddings, IVectorStore store, IReranker reranker, ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(reranker);
        ArgumentNullException.ThrowIfNull(tenant);
        _embeddings = embeddings;
        _store = store;
        _reranker = reranker;
        _tenant = tenant;
    }

    /// <summary>
    /// Plain top-K vector search, no reranking. Returns up to K of the most
    /// relevant chunks inside the calling principal's clearance / office / silo scope.
    /// </summary>
    [McpServerTool(Name = "search", ReadOnly = true, OpenWorld = false), Description(
        "Search the SmartDocs corpus and return up to K of the most relevant chunks. " +
        "Read-only, no reranking. Results are limited to the caller's clearance, office and silo scope.")]
    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        [Description("The user's natural-language query.")] string query,
        [Description("How many chunks to return (default 5, max 25).")] int k = 5,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var capped = Math.Clamp(k, 1, MaxK);
        var scope = CallerScope();
        var hits = await SearchInScopeAsync(query, capped, scope, cancellationToken).ConfigureAwait(false);
        return [.. hits.Take(capped)];
    }

    /// <summary>
    /// The default search path: retrieve a wider candidate set <em>inside the
    /// caller scope</em>, rerank it once down to K, then re-check the scope at the
    /// exit. Implements the production-default <em>retrieve-broadly,
    /// rerank-precisely</em> pattern without letting out-of-scope text reach the reranker.
    /// </summary>
    [McpServerTool(Name = "search_and_rerank", ReadOnly = true, OpenWorld = false), Description(
        "Search the SmartDocs corpus and return the top-K reranked chunks (the default, " +
        "highest-quality search). Read-only. Results are limited to the caller's clearance, office and silo scope.")]
    public async Task<IReadOnlyList<RetrievalResult>> SearchAndRerankAsync(
        [Description("The user's natural-language query.")] string query,
        [Description("How many chunks to return (default 5, max 25).")] int k = 5,
        [Description("How many candidates to retrieve before reranking (default 20).")] int candidateCount = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var capped = Math.Clamp(k, 1, MaxK);
        var candidates = Math.Max(candidateCount, capped);
        var scope = CallerScope();

        // Only in-scope text crosses the reranker boundary (which may be a hosted API).
        var pool = await SearchInScopeAsync(query, candidates, scope, cancellationToken).ConfigureAwait(false);
        if (pool.Count == 0)
        {
            return [];
        }

        var reranked = await _reranker.RerankAsync(query, pool, capped, cancellationToken).ConfigureAwait(false);

        // Exit check: a reranker returns chunks from its input, but the gate is cheap
        // and keeps the guarantee independent of the reranker implementation.
        return [.. reranked.Where(h => scope.Matches(h.Chunk.Metadata)).Take(capped)];
    }

    // The caller's clearance / office / silo scope, derived from the authenticated
    // principal. This is the single seam where a richer retrieval context (tenant,
    // subject, policy or index-generation clauses) can extend the store filter later.
    private MetadataFilter CallerScope() => _tenant.Security.ToFilter();

    // Store-side pre-filter, then a defensive in-process check of the same scope.
    private async Task<IReadOnlyList<RetrievalResult>> SearchInScopeAsync(
        string query, int topK, MetadataFilter scope, CancellationToken cancellationToken)
    {
        var vector = await _embeddings.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);
        var hits = await _store.SearchAsync(vector, topK, scope, cancellationToken).ConfigureAwait(false);
        return [.. hits.Where(h => scope.Matches(h.Chunk.Metadata))];
    }
}
