using System.Collections.Immutable;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Mcp;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;
using SmartDocs.UnitTests.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Mcp;

/// <summary>
/// The MCP <c>search</c> tool reads the physical index the request was pinned to
/// (<see cref="RetrievalContext.PhysicalIndexName"/>): over a
/// <see cref="GenerationRoutingVectorStore"/> each request reads its own generation, and a
/// store bound to another index is refused instead of read.
/// </summary>
public sealed class SearchToolGenerationTests
{
    private static readonly IndexGenerationSpec Spec = new(
        new EmbeddingProfile("axis-4", 4, "cosine"), "fixed-512", [new ParserIdentity("markdown-frontmatter", "2.0.0")], "in-memory/v1");

    [Fact]
    public async Task A_search_pinned_to_one_of_two_generations_hits_the_pinned_index()
    {
        var world = await TwoGenerations.CreateAsync();
        var routing = new GenerationRoutingVectorStore(world.Generations, world.Provisioner, world.Accessor);
        var tool = new SearchTool(new McpBoundaryTests.AxisEmbeddingService(), routing, new McpBoundaryTests.RecordingReranker(), world.Accessor, world.Guard);

        IReadOnlyList<RetrievalResult> fromG1, fromG2;
        using (AmbientRetrievalContextAccessor.Begin(TwoGenerations.Context(world.G1)))
        {
            fromG1 = await tool.SearchAsync("policy", k: 5);
        }
        using (AmbientRetrievalContextAccessor.Begin(TwoGenerations.Context(world.G2)))
        {
            fromG2 = await tool.SearchAsync("policy", k: 5);
        }

        Assert.Equal("g1 policy", Assert.Single(fromG1).Chunk.Text);
        Assert.Equal("g2 policy", Assert.Single(fromG2).Chunk.Text);
    }

    [Fact]
    public async Task A_store_bound_to_another_physical_index_is_refused_not_read()
    {
        // A host that registered the raw store of g1 (no routing) after a cutover to g2.
        var world = await TwoGenerations.CreateAsync();
        var stale = world.Provisioner.Open(world.G1);
        var tool = new SearchTool(new McpBoundaryTests.AxisEmbeddingService(), stale, new McpBoundaryTests.RecordingReranker(), world.Accessor, world.Guard);

        using var scope = AmbientRetrievalContextAccessor.Begin(TwoGenerations.Context(world.G2));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.SearchAsync("policy", k: 5));

        Assert.Contains(world.G2.PhysicalIndexName, refused.Message, StringComparison.Ordinal);
        Assert.Contains(world.G1.PhysicalIndexName, refused.Message, StringComparison.Ordinal);
    }

    private sealed class TwoGenerations
    {
        public InMemoryIndexGenerationRegistry Generations { get; } = new();

        public InMemoryGenerationIndexProvisioner Provisioner { get; } = new(name => new InMemoryVectorStore(name));

        public InMemoryEntitlementSource Entitlements { get; } = new();

        public AmbientRetrievalContextAccessor Accessor { get; } = new();

        public DisclosureGuard Guard { get; private set; } = null!;

        public IndexGeneration G1 { get; private set; } = null!;

        public IndexGeneration G2 { get; private set; } = null!;

        public static async Task<TwoGenerations> CreateAsync()
        {
            var world = new TwoGenerations();
            var sink = new CapturingAlertSink();
            // Metadata and entitlements only: each generation has its own rows, the ownership
            // index is not what this test is about.
            world.Guard = new DisclosureGuard(world.Entitlements, registry: null, new TenantGuard(sink), sink,
                new DisclosureGuardOptions { RequireOwnershipIndex = false });
            world.Entitlements.Set("tenant-a", "alice", new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty));
            world.G1 = await world.BuildAsync("g1 policy");
            world.G2 = await world.BuildAsync("g2 policy");
            return world;
        }

        public static RetrievalContext Context(IndexGeneration pinned)
        {
            var e = new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty);
            return new RetrievalContext
            {
                TenantId = "tenant-a",
                SubjectId = "alice",
                Security = e.Security,
                AclPolicyVersion = e.PolicyVersion,
                IndexGeneration = pinned.Id,
                PhysicalIndexName = pinned.PhysicalIndexName,
                RequestId = "req-" + pinned.Id,
            };
        }

        private async Task<IndexGeneration> BuildAsync(string text)
        {
            var g = await Generations.CreateAsync(Spec);
            g = await Generations.TransitionAsync(g.Id, IndexGenerationState.Preparing, g.Revision, "build");
            var store = await Provisioner.CreateAsync(g);
            var metadata = new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "a",
                new DateOnly(2026, 1, 1), "t")
            { TenantId = "tenant-a", DocumentVersion = "v-" + g.Id, IndexGeneration = g.Id };
            await store.UpsertAsync([new EmbeddedChunk(new DocumentChunk("doc-1#0", "doc-1", 0, text, 0, text.Length, metadata), Axis(0), "test")]);
            g = await Generations.TransitionAsync(g.Id, IndexGenerationState.Validating, g.Revision, "validate");
            return await Generations.TransitionAsync(g.Id, IndexGenerationState.Ready, g.Revision, "gates passed");
        }
    }
}
