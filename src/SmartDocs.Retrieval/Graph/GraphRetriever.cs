using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Retriever that pulls a contextual subgraph for the query and returns
/// each entity as a synthetic <see cref="DocumentChunk"/>. The query's
/// own entities are extracted via <see cref="EntityExtractor"/>; the
/// graph store traverses up to <see cref="MaxHops"/> from each match.
/// Each node's metadata is derived from its <see cref="GraphProvenance"/>, so
/// downstream security filters see the classification of its source chunks.
/// When constructed with an <see cref="IRetrievalContextAccessor"/>, the traversal
/// runs inside the current context's tenant (the tenant-aware
/// <see cref="IGraphStore.TraverseAsync(IEnumerable{string}, int, string?, CancellationToken)"/>
/// filters every hop), so only nodes owned by that tenant alone, reached through that
/// tenant's own edges, are returned; a call without a context is denied, as in
/// <see cref="LazyGraphRagRetriever"/>.
/// </summary>
public sealed class GraphRetriever : IRetriever
{
    private readonly EntityExtractor _extractor;
    private readonly IGraphStore _graph;
    private readonly IRetrievalContextAccessor? _contextAccessor;
    public int MaxHops { get; }

    public GraphRetriever(EntityExtractor extractor, IGraphStore graph, int maxHops = 2, IRetrievalContextAccessor? contextAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHops);
        _extractor = extractor;
        _graph = graph;
        MaxHops = maxHops;
        _contextAccessor = contextAccessor;
    }

    public string Strategy => "graph";

    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);
        var tenantId = GraphTenancy.RequiredTenant(_contextAccessor);

        var extraction = await _extractor.ExtractAsync(query, cancellationToken).ConfigureAwait(false);
        var names = extraction.Entities.Select(e => e.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0)
        {
            return Array.Empty<RetrievalResult>();
        }

        var entities = await _graph.TraverseAsync(names, MaxHops, tenantId, cancellationToken).ConfigureAwait(false);

        // The store already walked inside the tenant; re-checking ownership keeps an
        // adapter that ignores the tenant from leaking another tenant's nodes.
        return [.. entities
            .Where(e => GraphTenancy.Belongs(e, tenantId))
            .Take(topK)
            .Select((e, i) =>
            {
                var props = GraphProvenance.OrEmpty(e.Properties)
                    .Where(p => !GraphProvenance.IsProvenanceKey(p.Key))
                    .Select(p => $"{p.Key}={p.Value}")
                    .ToList();
                var text = $"{e.Type}: {e.Name}" + (props.Count == 0 ? "" : " (" + string.Join("; ", props) + ")");
                // Each node carries its own source classification (unknown => Confidential).
                // One synthetic document per node, so chunk and metadata agree on
                // the id that citation and cache invalidation key on.
                var documentId = $"graph/{e.Id}";
                var meta = GraphProvenance.DeriveMetadata([e], documentId, "GraphNode", "graph",
                    $"Knowledge graph node {e.Name}");
                var chunk = new DocumentChunk(documentId + "#0", documentId, 0, text, 0, text.Length, meta);
                return new RetrievalResult(chunk, 1.0 / (i + 1));
            })];
    }
}
