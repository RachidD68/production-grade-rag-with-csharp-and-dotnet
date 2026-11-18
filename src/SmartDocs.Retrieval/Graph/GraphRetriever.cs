using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Retriever that pulls a contextual subgraph for the query and returns
/// each entity as a synthetic <see cref="DocumentChunk"/>. The query's
/// own entities are extracted via <see cref="EntityExtractor"/>; the
/// graph store traverses up to <see cref="MaxHops"/> from each match.
/// Each node's metadata is derived from its <see cref="GraphProvenance"/>, so
/// downstream security filters see the classification of its source chunks.
/// </summary>
public sealed class GraphRetriever : IRetriever
{
    private readonly EntityExtractor _extractor;
    private readonly IGraphStore _graph;
    public int MaxHops { get; }

    public GraphRetriever(EntityExtractor extractor, IGraphStore graph, int maxHops = 2)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHops);
        _extractor = extractor;
        _graph = graph;
        MaxHops = maxHops;
    }

    public string Strategy => "graph";

    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        var extraction = await _extractor.ExtractAsync(query, cancellationToken).ConfigureAwait(false);
        var names = extraction.Entities.Select(e => e.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0)
        {
            return Array.Empty<RetrievalResult>();
        }

        var entities = await _graph.TraverseAsync(names, MaxHops, cancellationToken).ConfigureAwait(false);

        return [.. entities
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
