using System.ComponentModel;
using ModelContextProtocol.Server;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;

namespace SmartDocs.Mcp;

/// <summary>
/// MCP tool exposing the Chapter 17 LazyGraphRAG retriever — a subgraph summary
/// for questions that span entities and relationships rather than a single
/// passage. Like <see cref="SearchTool"/>, results pass the boundary tenant
/// scope before they leave the server.
/// </summary>
/// <remarks>
/// The scope check runs on the summary's own metadata, which
/// <see cref="LazyGraphRagRetriever"/> derives from the provenance of the
/// entities it summarized (<see cref="GraphProvenance"/>): the most restrictive
/// confidentiality level among them, unknown treated as <c>Confidential</c>, and
/// office / silo only when every source agrees. A summary that drew on a single
/// Restricted entity is therefore Restricted and never reaches an
/// Internal-cleared caller. The retriever returns at most one summary per query.
/// </remarks>
[McpServerToolType]
public sealed class GraphSearchTool
{
    private readonly LazyGraphRagRetriever _graph;
    private readonly ITenantContext _tenant;

    /// <summary>Create the tool over the LazyGraphRAG retriever and the per-call tenant scope.</summary>
    public GraphSearchTool(LazyGraphRagRetriever graph, ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(tenant);
        _graph = graph;
        _tenant = tenant;
    }

    /// <summary>
    /// Answer a relationship-spanning question with a LazyGraphRAG subgraph
    /// summary, returned only when the caller's clearance (and office / silo
    /// scope, if any) covers the classification inherited from its sources.
    /// </summary>
    [McpServerTool(Name = "graph_search", ReadOnly = true, OpenWorld = false), Description(
        "Search the SmartDocs knowledge graph and return a LazyGraphRAG subgraph summary " +
        "for questions that span multiple entities or relationships. Read-only. " +
        "A summary carries the most restrictive classification of the entities it was " +
        "built from and is returned only if the caller is cleared for it.")]
    public async Task<IReadOnlyList<RetrievalResult>> GraphSearchAsync(
        [Description("The user's natural-language query.")] string query,
        [Description("Upper bound on results (default 5, max 25); the retriever returns at most one summary.")] int k = 5,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var capped = Math.Clamp(k, 1, 25);
        var hits = await _graph.RetrieveAsync(query, capped, cancellationToken).ConfigureAwait(false);
        var filter = _tenant.Security.ToFilter();
        return [.. hits.Where(h => filter.Matches(h.Chunk.Metadata))];
    }
}
