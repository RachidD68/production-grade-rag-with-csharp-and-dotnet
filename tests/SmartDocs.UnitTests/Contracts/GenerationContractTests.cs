using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Contracts;

public sealed class GenerationContractTests
{
    private static readonly IndexGenerationSpec Spec = new(
        new EmbeddingProfile("hashing-256", 256, "cosine"),
        "recursive-512",
        [new ParserIdentity("markdown-frontmatter", "2.0.0")],
        "in-memory/brute-force/v1");

    [Theory]
    [InlineData(IndexGenerationState.Discovered, IndexGenerationState.Preparing)]
    [InlineData(IndexGenerationState.Preparing, IndexGenerationState.Validating)]
    [InlineData(IndexGenerationState.Preparing, IndexGenerationState.Failed)]
    [InlineData(IndexGenerationState.Validating, IndexGenerationState.Ready)]
    [InlineData(IndexGenerationState.Validating, IndexGenerationState.Failed)]
    [InlineData(IndexGenerationState.Ready, IndexGenerationState.Published)]
    [InlineData(IndexGenerationState.Ready, IndexGenerationState.Retired)]
    [InlineData(IndexGenerationState.Published, IndexGenerationState.Retired)]
    [InlineData(IndexGenerationState.Retired, IndexGenerationState.Published)]
    [InlineData(IndexGenerationState.Retired, IndexGenerationState.Collected)]
    [InlineData(IndexGenerationState.Failed, IndexGenerationState.Collected)]
    public void Allowed_transitions(IndexGenerationState from, IndexGenerationState to)
    {
        Assert.True(IndexGenerationTransitions.IsAllowed(from, to));
        Assert.Contains(to, IndexGenerationTransitions.Next(from));
    }

    [Fact]
    public void Every_other_transition_is_forbidden()
    {
        var allowed = 0;
        foreach (var from in Enum.GetValues<IndexGenerationState>())
        {
            foreach (var to in Enum.GetValues<IndexGenerationState>())
            {
                if (IndexGenerationTransitions.IsAllowed(from, to))
                {
                    allowed++;
                }
            }
        }

        Assert.Equal(11, allowed);
        Assert.False(IndexGenerationTransitions.IsAllowed(IndexGenerationState.Preparing, IndexGenerationState.Published));
        Assert.False(IndexGenerationTransitions.IsAllowed(IndexGenerationState.Published, IndexGenerationState.Collected));
        Assert.Empty(IndexGenerationTransitions.Next(IndexGenerationState.Collected));
    }

    [Fact]
    public async Task Registry_creates_discovered_generations_with_dated_ids_and_physical_names()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero));
        var registry = new InMemoryIndexGenerationRegistry("smartdocs", time);

        var g1 = await registry.CreateAsync(Spec);
        var g2 = await registry.CreateAsync(Spec with { Reason = "model migration" });

        Assert.Equal("g-20261119-001", g1.Id);
        Assert.Equal("g-20261119-002", g2.Id);
        Assert.Equal("smartdocs__g-20261119-001", g1.PhysicalIndexName);
        Assert.Equal(IndexGenerationState.Discovered, g1.State);
        Assert.Equal(1, g1.Revision);
        Assert.Empty(g1.History);
        Assert.Equal(RegistryDurability.Volatile, registry.Durability);
        Assert.Equal(2, await registry.ListAsync().CountAsync());
    }

    [Fact]
    public async Task Transition_is_a_compare_and_swap_and_records_history()
    {
        var registry = new InMemoryIndexGenerationRegistry();
        var g = await registry.CreateAsync(Spec);

        var preparing = await registry.TransitionAsync(g.Id, IndexGenerationState.Preparing, g.Revision, "build started");
        var stale = await Assert.ThrowsAsync<GenerationConcurrencyException>(() =>
            registry.TransitionAsync(g.Id, IndexGenerationState.Validating, g.Revision, "stale writer"));
        var forbidden = await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() =>
            registry.TransitionAsync(g.Id, IndexGenerationState.Published, preparing.Revision, "skip validation"));

        Assert.Equal(2, preparing.Revision);
        var step = Assert.Single(preparing.History);
        Assert.Equal((IndexGenerationState.Discovered, IndexGenerationState.Preparing, "build started"), (step.From, step.To, step.Reason));
        Assert.Equal((1L, 2L), (stale.Expected, stale.Actual));
        Assert.Equal(IndexGenerationState.Published, forbidden.To);
        Assert.Equal(IndexGenerationState.Preparing, (await registry.GetAsync(g.Id))!.State);
    }

    [Fact]
    public async Task Transition_carries_the_validation_report_and_the_erasure_watermark()
    {
        var registry = new InMemoryIndexGenerationRegistry();
        var g = await registry.CreateAsync(Spec);
        g = await registry.TransitionAsync(g.Id, IndexGenerationState.Preparing, g.Revision, "build");
        g = await registry.TransitionAsync(g.Id, IndexGenerationState.Validating, g.Revision, "built", erasureWatermark: 4);
        var report = new GenerationValidationReport(true, 12, 48, [], new Dictionary<string, double> { ["recall@5"] = 0.92 });

        g = await registry.TransitionAsync(g.Id, IndexGenerationState.Ready, g.Revision, "gates passed", report);

        Assert.Same(report, g.Validation);
        Assert.Equal(4, g.ErasureWatermark);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            registry.TransitionAsync(g.Id, IndexGenerationState.Published, g.Revision, "publish", erasureWatermark: 3));
    }

    [Fact]
    public async Task Pointer_compare_and_swap_succeeds_once_and_fails_on_a_stale_expectation()
    {
        var registry = new InMemoryIndexGenerationRegistry();
        var g1 = await registry.CreateAsync(Spec);
        var g2 = await registry.CreateAsync(Spec);
        var pointer = new InMemoryActiveGenerationPointer();

        Assert.Equal("in-memory", pointer.Kind);
        Assert.Null(await pointer.ReadAsync());
        Assert.True(await pointer.TryCompareAndSwapAsync(null, g1));
        var active = await pointer.ReadAsync();
        Assert.Equal(new ActiveGeneration(g1.Id, g1.PhysicalIndexName, "1"), active);

        Assert.False(await pointer.TryCompareAndSwapAsync(null, g2));            // expected unset, but it is set
        Assert.True(await pointer.TryCompareAndSwapAsync(active, g2));
        Assert.False(await pointer.TryCompareAndSwapAsync(active, g1));          // the old expectation is stale now
        Assert.Equal(g2.Id, (await pointer.ReadAsync())!.Value.GenerationId);
    }

    [Fact]
    public async Task A_seeded_pointer_names_an_existing_store()
    {
        var pointer = new InMemoryActiveGenerationPointer(new ActiveGeneration("gen-0", "smartdocs", "0"));

        Assert.Equal("smartdocs", (await pointer.ReadAsync())!.Value.PhysicalIndexName);
    }

    [Fact]
    public async Task Provisioner_creates_opens_and_drops_but_open_never_creates()
    {
        var registry = new InMemoryIndexGenerationRegistry();
        var g = await registry.CreateAsync(Spec);
        var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));

        Assert.Throws<InvalidOperationException>(() => provisioner.Open(g));

        IVectorStore created = await provisioner.CreateAsync(g);
        Assert.Equal(g.PhysicalIndexName, created.CollectionName);
        Assert.Same(created, provisioner.Open(g));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.CreateAsync(g));

        await provisioner.DropAsync(g);
        Assert.Throws<InvalidOperationException>(() => provisioner.Open(g));
    }

    [Fact]
    public async Task Provisioner_can_adopt_an_existing_store()
    {
        var existing = new InMemoryVectorStore("smartdocs");
        var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
        provisioner.Attach(existing);
        var registry = new InMemoryIndexGenerationRegistry();
        var g = (await registry.CreateAsync(Spec)) with { PhysicalIndexName = "smartdocs" };

        Assert.Same(existing, provisioner.Open(g));
    }
}
