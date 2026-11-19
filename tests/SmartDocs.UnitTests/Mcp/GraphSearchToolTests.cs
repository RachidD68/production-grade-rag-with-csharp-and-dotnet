using Microsoft.Extensions.AI;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Mcp;
using SmartDocs.Retrieval.Graph;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.UnitTests.Mcp;

/// <summary>
/// End-to-end tests of the <c>graph_search</c> MCP tool over the REAL
/// <see cref="LazyGraphRagRetriever"/> (stub chat client, in-memory graph): the
/// tool must authorize on the classification the summary inherits from its
/// source entities, not on a label the retriever made up.
/// </summary>
public sealed class GraphSearchToolTests
{
    private const string AcmeExtraction =
        "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"}]}";

    private static async Task<LazyGraphRagRetriever> RetrieverOverAsync(string confidentiality)
    {
        var graph = new ListGraph();
        var meta = new DocumentMetadata("acme-msa", "legal-contracts", "Legal", "Paris",
            confidentiality, "Contract", 2026, "x", new DateOnly(2026, 3, 1), "Acme MSA");
        var chunk = new DocumentChunk("acme-msa#0", "acme-msa", 0, "Acme master agreement", 0, 21, meta);
        var extractor = new EntityExtractor(new StubChatClient(_ => AcmeExtraction));
        await new DocumentToGraphPipeline(extractor, graph).IngestAsync([chunk]);
        return new LazyGraphRagRetriever(extractor, graph, new StubChatClient(_ => "Acme holds the MSA."));
    }

    [Fact]
    public async Task GraphSearch_never_returns_a_summary_built_from_a_restricted_entity_to_an_internal_caller()
    {
        var tool = new GraphSearchTool(await RetrieverOverAsync("Restricted"),
            new FixedTenantContext(new SecurityContext("Internal")));

        var results = await tool.GraphSearchAsync("Tell me about Acme");

        Assert.Empty(results);
    }

    [Fact]
    public async Task GraphSearch_returns_the_summary_to_a_caller_cleared_for_its_label()
    {
        var tool = new GraphSearchTool(await RetrieverOverAsync("Restricted"),
            new FixedTenantContext(new SecurityContext("Restricted")));

        var hit = Assert.Single(await tool.GraphSearchAsync("Tell me about Acme"));

        Assert.Equal("Restricted", hit.Chunk.Metadata.ConfidentialityLevel);
        Assert.Equal("Acme holds the MSA.", hit.Chunk.Text);
    }

    [Fact]
    public async Task GraphSearch_office_scoped_caller_sees_a_summary_whose_sources_are_all_in_that_office()
    {
        var tool = new GraphSearchTool(await RetrieverOverAsync("Internal"),
            new FixedTenantContext(new SecurityContext("Internal", Office: "Paris")));

        Assert.Single(await tool.GraphSearchAsync("Tell me about Acme"));
    }

    [Fact]
    public async Task GraphSearch_a_later_public_ingest_does_not_open_a_restricted_entity_to_an_internal_caller()
    {
        var graph = new ListGraph();
        var extractor = new EntityExtractor(new StubChatClient(_ => AcmeExtraction));
        var pipeline = new DocumentToGraphPipeline(extractor, graph);
        await pipeline.IngestAsync([Chunk("acme-msa", "Acme master agreement", "Restricted")]);
        await pipeline.IngestAsync([Chunk("acme-brochure", "Acme brochure", "Public")]);
        var tool = new GraphSearchTool(
            new LazyGraphRagRetriever(extractor, graph, new StubChatClient(_ => "Acme holds the MSA.")),
            new FixedTenantContext(new SecurityContext("Internal")));

        Assert.Empty(await tool.GraphSearchAsync("Tell me about Acme"));
    }

    private static DocumentChunk Chunk(string id, string text, string confidentiality)
    {
        var meta = new DocumentMetadata(id, "legal-contracts", "Legal", "Paris",
            confidentiality, "Contract", 2026, "x", new DateOnly(2026, 3, 1), id);
        return new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta);
    }

    private sealed class ListGraph : IGraphStore
    {
        private readonly List<GraphEntity> _entities = [];

        public Task EnsureSchemaExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        // Neo4j's MERGE ... SET e += $props: keys absent from the write are kept.
        public Task UpsertEntityAsync(GraphEntity entity, CancellationToken cancellationToken = default)
        {
            var index = _entities.FindIndex(e => e.Id == entity.Id);
            if (index < 0)
            {
                _entities.Add(entity);
                return Task.CompletedTask;
            }
            var merged = new Dictionary<string, string>(_entities[index].Properties, StringComparer.Ordinal);
            foreach (var (key, value) in entity.Properties)
            {
                merged[key] = value;
            }
            _entities[index] = entity with { Properties = merged };
            return Task.CompletedTask;
        }

        public Task UpsertRelationAsync(GraphRelation relation, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object>>> QueryAsync(
            string query, IReadOnlyDictionary<string, object>? parameters = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object>>>([]);

        public Task<IReadOnlyList<GraphEntity>> TraverseAsync(
            IEnumerable<string> entityNames, int maxHops, CancellationToken cancellationToken = default)
        {
            var seeds = entityNames.ToList();
            IReadOnlyList<GraphEntity> hits = [.. _entities.Where(e =>
                seeds.Any(n => e.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))];
            return Task.FromResult(hits);
        }
    }
}
