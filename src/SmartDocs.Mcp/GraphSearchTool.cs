using System.ComponentModel;
using ModelContextProtocol.Server;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;

namespace SmartDocs.Mcp;

/// <summary>
/// The guard <c>graph_search</c> authorizes subgraph summaries with, at
/// <see cref="DisclosureBoundary.GraphSummary"/>. Reference type, not printed.
/// </summary>
/// <remarks>
/// A summary is synthesized at query time: it is not a registry row, so the ownership
/// index cannot vouch for it and a guard that requires one would deny every summary as
/// <see cref="DenialReason.UnknownOwnership"/>. Its owner is the tenant provenance of the
/// entities it was built from (<see cref="GraphProvenance.TenantKey"/>, set only when every
/// source agrees). Compose it over a <c>DisclosureGuard</c> whose
/// <c>RequireOwnershipIndex</c> is false: the entitlements are still re-read (revocation
/// within the TTL) and tenant, clearance, scope and group are still classified.
/// </remarks>
/// <param name="Guard">The guard used for summaries.</param>
public sealed record GraphSummaryGuard(IDisclosureGuard Guard)
{
    /// <summary>The guard used for summaries.</summary>
    public IDisclosureGuard Guard { get; init; } = Guard ?? throw new ArgumentNullException(nameof(Guard));
}

/// <summary>
/// MCP tool exposing the LazyGraphRAG retriever — a subgraph summary for questions that
/// span entities and relationships rather than a single passage. Like
/// <see cref="SearchTool"/>, it runs under the request's <see cref="RetrievalContext"/> and
/// its output passes a guard before it leaves the server.
/// </summary>
/// <remarks>
/// Two checks, in order. The retriever, composed with the same
/// <see cref="IRetrievalContextAccessor"/>, keeps only the entities whose provenance
/// belongs to the caller's tenant alone, so a summary never crosses tenants. The summary's
/// own metadata, which <see cref="LazyGraphRagRetriever"/> derives from the provenance of
/// the entities it summarized (<see cref="GraphProvenance"/>: the most restrictive
/// confidentiality level among them, unknown treated as <c>Confidential</c>, office / silo
/// and tenant only when every source agrees), then passes the
/// <see cref="GraphSummaryGuard"/>. A summary that drew on a single Restricted entity is
/// therefore Restricted and never reaches an Internal-cleared caller, and a summary of
/// mixed tenants has no owner and is withheld. The retriever returns at most one summary
/// per query.
/// </remarks>
[McpServerToolType]
public sealed class GraphSearchTool
{
    private readonly LazyGraphRagRetriever _graph;
    private readonly IRetrievalContextAccessor _context;
    private readonly GraphSummaryGuard _guard;

    /// <summary>Create the tool.</summary>
    /// <param name="graph">The LazyGraphRAG retriever, composed with the same context accessor.</param>
    /// <param name="context">The ambient request context (one scope per tool call).</param>
    /// <param name="guard">Authorizes the summary at <see cref="DisclosureBoundary.GraphSummary"/>.</param>
    public GraphSearchTool(LazyGraphRagRetriever graph, IRetrievalContextAccessor context, GraphSummaryGuard guard)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(guard);
        _graph = graph;
        _context = context;
        _guard = guard;
    }

    /// <summary>
    /// Answer a relationship-spanning question with a LazyGraphRAG subgraph summary,
    /// returned only when it belongs to the caller's tenant and the caller's entitlements
    /// cover the classification inherited from its sources.
    /// </summary>
    [McpServerTool(Name = "graph_search", ReadOnly = true, OpenWorld = false), Description(
        "Search the SmartDocs knowledge graph and return a LazyGraphRAG subgraph summary " +
        "for questions that span multiple entities or relationships. Read-only. " +
        "A summary carries the most restrictive classification of the entities it was " +
        "built from and is returned only if it belongs to the caller's tenant and the caller is cleared for it.")]
    public async Task<IReadOnlyList<RetrievalResult>> GraphSearchAsync(
        [Description("The user's natural-language query.")] string query,
        [Description("Upper bound on results (default 5, max 25); the retriever returns at most one summary.")] int k = 5,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var context = McpBoundary.RequireContext(_context);
        var capped = Math.Clamp(k, 1, 25);
        var hits = await _graph.RetrieveAsync(query, capped, cancellationToken).ConfigureAwait(false);
        var result = await _guard.Guard.AuthorizeAsync(DisclosureBoundary.GraphSummary, context, hits, cancellationToken)
            .ConfigureAwait(false);
        return result.Permitted;
    }
}
