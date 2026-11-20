using System.Collections.Immutable;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Mcp;
using SmartDocs.Retrieval.Graph;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;
using SmartDocs.UnitTests.Authorization;

namespace SmartDocs.UnitTests.Mcp;

/// <summary>
/// End-to-end tests of the <c>graph_search</c> MCP tool over the REAL
/// <see cref="LazyGraphRagRetriever"/> (stub chat client, in-memory graph): the
/// tool must authorize on the classification and the tenant the summary inherits
/// from its source entities, not on a label the retriever made up
/// (<see cref="DisclosureBoundary.GraphSummary"/>).
/// </summary>
public sealed class GraphSearchToolTests
{
    private const string AcmeExtraction =
        "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"}]}";

    private readonly InMemoryEntitlementSource _entitlements = new();
    private readonly CapturingAlertSink _alerts = new();
    private readonly AmbientRetrievalContextAccessor _accessor = new();

    private async Task<GraphSearchTool> ToolOverAsync(params DocumentChunk[] chunks)
    {
        var graph = new ListGraph();
        var extractor = new EntityExtractor(new StubChatClient(_ => AcmeExtraction));
        var pipeline = new DocumentToGraphPipeline(extractor, graph);
        foreach (var chunk in chunks)
        {
            await pipeline.IngestAsync([chunk]);
        }
        var retriever = new LazyGraphRagRetriever(extractor, graph, new StubChatClient(_ => "Acme holds the MSA."),
            contextAccessor: _accessor);

        // A summary is not a registry row: the graph guard re-reads entitlements and
        // classifies tenant / clearance / scope / group, without the ownership index.
        var guard = new DisclosureGuard(_entitlements, registry: null, new TenantGuard(_alerts), _alerts,
            new DisclosureGuardOptions { EntitlementCacheTtl = TimeSpan.Zero, RequireOwnershipIndex = false });
        return new GraphSearchTool(retriever, _accessor, new GraphSummaryGuard(guard));
    }

    private RetrievalContext Caller(string tenant, string clearance, string? office = null)
    {
        var entitlements = new Entitlements(new SecurityContext(clearance, Office: office), ImmutableHashSet<string>.Empty);
        _entitlements.Set(tenant, "caller", entitlements);
        return new RetrievalContext
        {
            TenantId = tenant,
            SubjectId = "caller",
            Security = entitlements.Security,
            AclPolicyVersion = entitlements.PolicyVersion,
            IndexGeneration = "g-1",
            PhysicalIndexName = "smartdocs__g-1",
            RequestId = "req-graph",
        };
    }

    private static async Task<IReadOnlyList<RetrievalResult>> AskAsync(GraphSearchTool tool, RetrievalContext caller)
    {
        using var scope = AmbientRetrievalContextAccessor.Begin(caller);
        return await tool.GraphSearchAsync("Tell me about Acme");
    }

    [Fact]
    public async Task GraphSearch_never_returns_a_summary_built_from_a_restricted_entity_to_an_internal_caller()
    {
        var tool = await ToolOverAsync(Chunk("tenant-a", "acme-msa", "Acme master agreement", "Restricted"));

        Assert.Empty(await AskAsync(tool, Caller("tenant-a", "Internal")));
    }

    [Fact]
    public async Task GraphSearch_returns_the_summary_to_a_caller_cleared_for_its_label()
    {
        var tool = await ToolOverAsync(Chunk("tenant-a", "acme-msa", "Acme master agreement", "Restricted"));

        var hit = Assert.Single(await AskAsync(tool, Caller("tenant-a", "Restricted")));

        Assert.Equal("Restricted", hit.Chunk.Metadata.ConfidentialityLevel);
        Assert.Equal("tenant-a", hit.Chunk.Metadata.TenantId);
        Assert.Equal("Acme holds the MSA.", hit.Chunk.Text);
    }

    [Fact]
    public async Task GraphSearch_office_scoped_caller_sees_a_summary_whose_sources_are_all_in_that_office()
    {
        var tool = await ToolOverAsync(Chunk("tenant-a", "acme-msa", "Acme master agreement", "Internal"));

        Assert.Single(await AskAsync(tool, Caller("tenant-a", "Internal", office: "Paris")));
    }

    [Fact]
    public async Task GraphSearch_a_later_public_ingest_does_not_open_a_restricted_entity_to_an_internal_caller()
    {
        var tool = await ToolOverAsync(
            Chunk("tenant-a", "acme-msa", "Acme master agreement", "Restricted"),
            Chunk("tenant-a", "acme-brochure", "Acme brochure", "Public"));

        Assert.Empty(await AskAsync(tool, Caller("tenant-a", "Internal")));
    }

    [Fact]
    public async Task GraphSearch_never_returns_another_tenants_summary()
    {
        var tool = await ToolOverAsync(Chunk("tenant-b", "acme-msa", "Acme master agreement", "Public"));

        Assert.Empty(await AskAsync(tool, Caller("tenant-a", "Restricted")));
        Assert.Single(await AskAsync(tool, Caller("tenant-b", "Public")));
    }

    [Fact]
    public async Task GraphSearch_gives_each_tenant_its_own_copy_of_an_entity_both_mention()
    {
        // Entity ids are namespaced by tenant, so tenant B mentioning "acme" neither
        // mixes nor hides tenant A's node.
        var tool = await ToolOverAsync(
            Chunk("tenant-a", "acme-msa", "Acme master agreement", "Public"),
            Chunk("tenant-b", "acme-nda", "Acme NDA", "Public"));

        Assert.Equal("tenant-a", Assert.Single(await AskAsync(tool, Caller("tenant-a", "Restricted"))).Chunk.Metadata.TenantId);
        Assert.Equal("tenant-b", Assert.Single(await AskAsync(tool, Caller("tenant-b", "Restricted"))).Chunk.Metadata.TenantId);
    }

    [Fact]
    public async Task GraphSearch_without_a_retrieval_context_is_denied()
    {
        var tool = await ToolOverAsync(Chunk("tenant-a", "acme-msa", "Acme master agreement", "Public"));

        await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => tool.GraphSearchAsync("Tell me about Acme"));
    }

    [Fact]
    public async Task GraphSearch_a_revoked_subject_gets_no_summary()
    {
        var tool = await ToolOverAsync(Chunk("tenant-a", "acme-msa", "Acme master agreement", "Public"));
        var caller = Caller("tenant-a", "Public");
        Assert.Single(await AskAsync(tool, caller));

        _entitlements.Disable("tenant-a", "caller");

        Assert.Empty(await AskAsync(tool, caller));
    }

    private static DocumentChunk Chunk(string tenant, string id, string text, string confidentiality)
    {
        var meta = new DocumentMetadata(id, "legal-contracts", "Legal", "Paris",
            confidentiality, "Contract", 2026, "x", new DateOnly(2026, 3, 1), id)
        {
            TenantId = tenant,
            DocumentVersion = "v1",
        };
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
            IEnumerable<string> entityNames, int maxHops, string? tenantId, CancellationToken cancellationToken = default)
        {
            var seeds = entityNames.ToList();
            IReadOnlyList<GraphEntity> hits = [.. _entities.Where(e =>
                seeds.Any(n => e.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))];
            return Task.FromResult(hits);
        }
    }
}
