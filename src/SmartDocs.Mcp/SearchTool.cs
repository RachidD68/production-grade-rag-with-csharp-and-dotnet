using System.ComponentModel;
using ModelContextProtocol.Server;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking;

namespace SmartDocs.Mcp;

/// <summary>
/// MCP tool surface over the SmartDocs vector index. Registered via
/// <c>WithToolsFromAssembly()</c> / <c>WithTools&lt;SearchTool&gt;()</c>; the SDK
/// constructs one instance per call from DI.
/// <para>
/// <strong>The caller is the request's <see cref="RetrievalContext"/>.</strong> The host
/// begins one ambient scope per tool call from its <see cref="IRetrievalScopeFactory"/>
/// (<see cref="McpRetrievalScopeExtensions.WithSmartDocsRetrievalScope"/>), built from the
/// authenticated principal and never from the query or the calling model. A call without
/// a context is denied (<see cref="RetrievalContextRequiredException"/>).
/// </para>
/// <para>
/// <strong>Authorize before any outbound hop.</strong> The context's filter
/// (tenant ∧ clearance ∧ office ∧ silo ∧ group) is pushed into the store as a true
/// pre-filter, so the top-K is drawn from rows the caller may see. The hits then pass the
/// <see cref="IDisclosureGuard"/> at <see cref="DisclosureBoundary.McpTool"/>, which
/// re-reads the entitlements (revocation within the TTL), checks ownership against the
/// registry and drops rows whose version is not the published one; the tool over-fetches
/// until K rows survive. Only that authorized pool reaches the reranker (which may be a
/// hosted service), and the output is a subset of it.
/// </para>
/// <para>
/// <strong>The pinned generation.</strong> The tool searches the physical index the request
/// was pinned to (<see cref="RetrievalContext.PhysicalIndexName"/>). Hosts register the
/// authorized reader path (<c>AddSmartDocsAuthorizedRetrieval</c>: <c>AuthorizedVectorStore</c>
/// over a <c>GenerationRoutingVectorStore</c>), whose collection name inside a request is that
/// index. A store whose <see cref="IVectorStore.CollectionName"/> is another index (a raw
/// store bound to the generation that was active at start-up) is refused with an
/// <see cref="InvalidOperationException"/> rather than read after a cutover.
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
    private const int MaxCandidates = 200;
    private const int OverFetchFactor = 2;

    private readonly IEmbeddingService _embeddings;
    private readonly IVectorStore _store;
    private readonly IReranker _reranker;
    private readonly IRetrievalContextAccessor _context;
    private readonly IDisclosureGuard _guard;

    /// <summary>Create the tool over the vector index, the reranker, the request context and the guard.</summary>
    /// <param name="embeddings">Embeds the query (with the model's query prefix) for the store search.</param>
    /// <param name="store">The reader store (usually the authorized reader path over a <c>GenerationRoutingVectorStore</c>); it must read the request's pinned physical index and is searched with the context's filter as a pre-filter.</param>
    /// <param name="reranker">Used once by <c>search_and_rerank</c>, never by <c>search</c>.</param>
    /// <param name="context">The ambient request context (one scope per tool call).</param>
    /// <param name="guard">Authorizes the hits at <see cref="DisclosureBoundary.McpTool"/>.</param>
    public SearchTool(
        IEmbeddingService embeddings,
        IVectorStore store,
        IReranker reranker,
        IRetrievalContextAccessor context,
        IDisclosureGuard guard)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(reranker);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(guard);
        _embeddings = embeddings;
        _store = store;
        _reranker = reranker;
        _context = context;
        _guard = guard;
    }

    /// <summary>
    /// Plain top-K vector search, no reranking. Returns up to K of the most relevant
    /// chunks the calling principal is authorized to see.
    /// </summary>
    [McpServerTool(Name = "search", ReadOnly = true, OpenWorld = false), Description(
        "Search the SmartDocs corpus and return up to K of the most relevant chunks. " +
        "Read-only, no reranking. Results are limited to the caller's tenant, clearance, office, silo and groups.")]
    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        [Description("The user's natural-language query.")] string query,
        [Description("How many chunks to return (default 5, max 25).")] int k = 5,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var context = McpBoundary.RequireContext(_context);
        var capped = Math.Clamp(k, 1, MaxK);
        return await SearchAuthorizedAsync(query, capped, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The default search path: retrieve a wider authorized candidate set, rerank it
    /// once down to K. Implements the production-default <em>retrieve-broadly,
    /// rerank-precisely</em> pattern without letting unauthorized text reach the reranker.
    /// </summary>
    [McpServerTool(Name = "search_and_rerank", ReadOnly = true, OpenWorld = false), Description(
        "Search the SmartDocs corpus and return the top-K reranked chunks (the default, " +
        "highest-quality search). Read-only. Results are limited to the caller's tenant, clearance, office, silo and groups.")]
    public async Task<IReadOnlyList<RetrievalResult>> SearchAndRerankAsync(
        [Description("The user's natural-language query.")] string query,
        [Description("How many chunks to return (default 5, max 25).")] int k = 5,
        [Description("How many candidates to retrieve before reranking (default 20).")] int candidateCount = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var context = McpBoundary.RequireContext(_context);
        var capped = Math.Clamp(k, 1, MaxK);
        var candidates = Math.Clamp(candidateCount, capped, MaxCandidates);

        // Only authorized text crosses the reranker boundary (which may be a hosted API).
        var pool = await SearchAuthorizedAsync(query, candidates, context, cancellationToken).ConfigureAwait(false);
        if (pool.Count == 0)
        {
            return [];
        }

        var reranked = await _reranker.RerankAsync(query, pool, capped, cancellationToken).ConfigureAwait(false);

        // A reranker returns chunks from its input; keep the output a subset of the
        // authorized pool whatever the reranker implementation does.
        var authorized = pool.Select(p => p.Chunk.StorageKey).ToHashSet();
        return [.. reranked.Where(h => authorized.Contains(h.Chunk.StorageKey)).Take(capped)];
    }

    // Pre-filter on the context, guard at McpTool, over-fetch until `want` rows survive.
    private async Task<IReadOnlyList<RetrievalResult>> SearchAuthorizedAsync(
        string query, int want, RetrievalContext context, CancellationToken cancellationToken)
    {
        RequirePinnedIndex(context);
        var vector = await _embeddings.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);
        var filter = context.ToFilter();
        var ask = want;
        while (true)
        {
            var hits = await _store.SearchAsync(vector, ask, filter, cancellationToken).ConfigureAwait(false);
            var result = await _guard.AuthorizeAsync(DisclosureBoundary.McpTool, context, hits, cancellationToken)
                .ConfigureAwait(false);
            if (result.Permitted.Count >= want || hits.Count < ask || ask >= MaxCandidates)
            {
                return [.. result.Permitted.Take(want)];
            }
            ask = Math.Min(ask * OverFetchFactor, MaxCandidates);
        }
    }

    // The store must read the request's pinned physical index: a GenerationRoutingVectorStore
    // (or the authorized reader path over it) reports ctx.PhysicalIndexName inside the scope.
    // A store bound to another index (a raw store left over from before a cutover) is refused.
    private void RequirePinnedIndex(RetrievalContext context)
    {
        if (!string.Equals(_store.CollectionName, context.PhysicalIndexName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Request '{context.RequestId}' is pinned to '{context.PhysicalIndexName}' (generation '{context.IndexGeneration}'), " +
                $"but the search store reads '{_store.CollectionName}'. Register the authorized reader path " +
                "(AddSmartDocsAuthorizedRetrieval over a GenerationRoutingVectorStore).");
        }
    }
}
