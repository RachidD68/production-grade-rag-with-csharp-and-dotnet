using System.Collections.Immutable;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Authorization;

/// <summary>
/// A request is pinned to the physical index of the generation that was active at its
/// start (<see cref="GenerationRoutingVectorStore"/>); the next request sees a publish.
/// </summary>
public sealed class GenerationPinningTests
{
    private static readonly IndexGenerationSpec Spec = new(
        new EmbeddingProfile("hashing", 4, "cosine"), "fixed-512", [new ParserIdentity("markdown-frontmatter", "2.0.0")], "in-memory/v1");

    [Fact]
    public async Task A_request_pinned_to_g1_keeps_reading_g1_after_the_pointer_moves_and_the_next_request_reads_g2()
    {
        var fixture = await Fixture.CreateAsync();
        var factory = new DemoRetrievalScopeFactory(fixture.Entitlements, fixture.Pointer);
        var routing = new GenerationRoutingVectorStore(fixture.Generations, fixture.Provisioner, new AmbientRetrievalContextAccessor());

        await using (var scope = await factory.BeginAsync(principal: null, "req-1"))
        {
            Assert.Equal(fixture.G1.Id, scope.Context.IndexGeneration);
            Assert.Equal("g1 text", Assert.Single(await routing.SearchAsync(Vector, 3)).Chunk.Text);

            await fixture.PublishG2Async();

            Assert.Equal("g1 text", Assert.Single(await routing.SearchAsync(Vector, 3)).Chunk.Text);
        }

        await using (var next = await factory.BeginAsync(principal: null, "req-2"))
        {
            Assert.Equal(fixture.G2.Id, next.Context.IndexGeneration);
            Assert.Equal(fixture.G2.PhysicalIndexName, next.Context.PhysicalIndexName);
            Assert.Equal("g2 text", Assert.Single(await routing.SearchAsync(Vector, 3)).Chunk.Text);
        }
    }

    [Fact]
    public async Task One_store_is_opened_per_generation_and_reused()
    {
        var fixture = await Fixture.CreateAsync();
        var counting = new CountingProvisioner(fixture.Provisioner);
        var routing = new GenerationRoutingVectorStore(fixture.Generations, counting, new AmbientRetrievalContextAccessor());
        var factory = new DemoRetrievalScopeFactory(fixture.Entitlements, fixture.Pointer);

        for (var i = 0; i < 3; i++)
        {
            await using var scope = await factory.BeginAsync(null, $"req-{i}");
            await routing.SearchAsync(Vector, 1);
        }

        Assert.Equal(1, counting.Opens);
    }

    [Fact]
    public async Task Without_a_context_the_routing_store_refuses_to_guess_an_index()
    {
        var fixture = await Fixture.CreateAsync();
        var routing = new GenerationRoutingVectorStore(fixture.Generations, fixture.Provisioner, new AmbientRetrievalContextAccessor());

        await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => routing.SearchAsync(Vector, 1));
        Assert.Equal("smartdocs", routing.CollectionName);
    }

    [Fact]
    public async Task A_context_whose_physical_index_disagrees_with_the_registry_is_refused()
    {
        var fixture = await Fixture.CreateAsync();
        var routing = new GenerationRoutingVectorStore(fixture.Generations, fixture.Provisioner, new AmbientRetrievalContextAccessor());
        var ctx = Context(fixture.G1.Id, "smartdocs__somewhere-else");

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => routing.SearchAsync(Vector, 1));
        }
        using (AmbientRetrievalContextAccessor.Begin(Context("g-unknown", "smartdocs__g-unknown", "req-2")))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => routing.SearchAsync(Vector, 1));
        }
    }

    [Fact]
    public async Task Writes_are_refused_because_writers_name_their_generation()
    {
        var fixture = await Fixture.CreateAsync();
        var routing = new GenerationRoutingVectorStore(fixture.Generations, fixture.Provisioner, new AmbientRetrievalContextAccessor());

        await Assert.ThrowsAsync<NotSupportedException>(() => routing.UpsertAsync([]));
        await Assert.ThrowsAsync<NotSupportedException>(() => routing.DeleteAsync(["doc-1#0"]));
        await Assert.ThrowsAsync<NotSupportedException>(() => routing.DeleteByStorageKeyAsync([StorageKey.Unstamped("doc-1#0")]));
        await routing.EnsureCollectionExistsAsync();   // never creates: a reader only opens
    }

    [Fact]
    public async Task A_first_caller_that_cancels_does_not_fail_a_concurrent_second_caller()
    {
        var fixture = await Fixture.CreateAsync();
        var registry = new GatedRegistry(fixture.Generations);
        var routing = new GenerationRoutingVectorStore(registry, fixture.Provisioner, new AmbientRetrievalContextAccessor());
        using var first = new CancellationTokenSource();

        Task<IReadOnlyList<RetrievalResult>> a, b;
        using (AmbientRetrievalContextAccessor.Begin(Context(fixture.G1.Id, fixture.G1.PhysicalIndexName)))
        {
            a = routing.SearchAsync(Vector, 1, cancellationToken: first.Token);
            b = routing.SearchAsync(Vector, 1);
        }
        await first.CancelAsync();
        registry.Open();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        Assert.Equal("g1 text", Assert.Single(await b).Chunk.Text);
    }

    [Fact]
    public async Task Generation_state_is_rechecked_on_every_open_not_only_the_first()
    {
        var fixture = await Fixture.CreateAsync();
        var counting = new CountingProvisioner(fixture.Provisioner);
        var routing = new GenerationRoutingVectorStore(fixture.Generations, counting, new AmbientRetrievalContextAccessor());
        var ctx = Context(fixture.G1.Id, fixture.G1.PhysicalIndexName);

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            Assert.Single(await routing.SearchAsync(Vector, 1));
        }

        var g1 = await fixture.Generations.TransitionAsync(fixture.G1.Id, IndexGenerationState.Retired, fixture.G1.Revision, "superseded");
        await fixture.Generations.TransitionAsync(g1.Id, IndexGenerationState.Collected, g1.Revision, "collected");

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => routing.SearchAsync(Vector, 1));
            Assert.Contains("Collected", ex.Message, StringComparison.Ordinal);
        }
        Assert.Equal(1, counting.Opens);
    }

    private static readonly float[] Vector = [1f, 0f, 0f, 0f];

    private static RetrievalContext Context(string generation, string physical, string requestId = "req-1")
    {
        var e = new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty);
        return new RetrievalContext
        {
            TenantId = "contoso-demo",
            SubjectId = "demo-user",
            Security = e.Security,
            AclPolicyVersion = e.PolicyVersion,
            IndexGeneration = generation,
            PhysicalIndexName = physical,
            RequestId = requestId,
        };
    }

    private sealed class Fixture
    {
        public InMemoryIndexGenerationRegistry Generations { get; } = new();

        public InMemoryGenerationIndexProvisioner Provisioner { get; } = new(name => new InMemoryVectorStore(name));

        public InMemoryActiveGenerationPointer Pointer { get; } = new();

        public InMemoryEntitlementSource Entitlements { get; } = new();

        public IndexGeneration G1 { get; private set; } = null!;

        public IndexGeneration G2 { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            f.Entitlements.Set("contoso-demo", "demo-user", new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty));
            f.G1 = await f.BuildAsync("g1 text");
            f.G1 = await f.Generations.TransitionAsync(f.G1.Id, IndexGenerationState.Published, f.G1.Revision, "publish");
            Assert.True(await f.Pointer.TryCompareAndSwapAsync(null, f.G1));
            f.G2 = await f.BuildAsync("g2 text");
            return f;
        }

        public async Task PublishG2Async()
        {
            var expected = await Pointer.ReadAsync();
            G1 = await Generations.TransitionAsync(G1.Id, IndexGenerationState.Retired, G1.Revision, "superseded");
            G2 = await Generations.TransitionAsync(G2.Id, IndexGenerationState.Published, G2.Revision, "publish");
            Assert.True(await Pointer.TryCompareAndSwapAsync(expected, G2));
        }

        private async Task<IndexGeneration> BuildAsync(string text)
        {
            var g = await Generations.CreateAsync(Spec);
            g = await Generations.TransitionAsync(g.Id, IndexGenerationState.Preparing, g.Revision, "build");
            var store = await Provisioner.CreateAsync(g);
            var meta = new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "a",
                new DateOnly(2026, 1, 1), "t")
            { TenantId = "contoso-demo", DocumentVersion = "v-" + g.Id, IndexGeneration = g.Id };
            await store.UpsertAsync([new EmbeddedChunk(new DocumentChunk("doc-1#0", "doc-1", 0, text, 0, text.Length, meta), Vector, "test")]);
            g = await Generations.TransitionAsync(g.Id, IndexGenerationState.Validating, g.Revision, "validate");
            return await Generations.TransitionAsync(g.Id, IndexGenerationState.Ready, g.Revision, "gates passed");
        }
    }

    /// <summary>A registry whose lookups wait at a gate, honoring each caller's own token.</summary>
    private sealed class GatedRegistry(IIndexGenerationRegistry inner) : IIndexGenerationRegistry
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RegistryDurability Durability => inner.Durability;

        public void Open() => _gate.TrySetResult();

        public async Task<IndexGeneration?> GetAsync(string generationId, CancellationToken cancellationToken = default)
        {
            await _gate.Task.WaitAsync(cancellationToken);
            return await inner.GetAsync(generationId, cancellationToken);
        }

        public IAsyncEnumerable<IndexGeneration> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);

        public Task<IndexGeneration> CreateAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(spec, cancellationToken);

        public Task<IndexGeneration> TransitionAsync(
            string generationId,
            IndexGenerationState to,
            long expectedRevision,
            string reason,
            GenerationValidationReport? validation = null,
            long? erasureWatermark = null,
            CancellationToken cancellationToken = default) =>
            inner.TransitionAsync(generationId, to, expectedRevision, reason, validation, erasureWatermark, cancellationToken);
    }

    private sealed class CountingProvisioner(IGenerationIndexProvisioner inner) : IGenerationIndexProvisioner
    {
        public int Opens { get; private set; }

        public Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(generation, cancellationToken);

        public IVectorStore Open(IndexGeneration generation)
        {
            Opens++;
            return inner.Open(generation);
        }

        public Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
            inner.DropAsync(generation, cancellationToken);
    }
}
