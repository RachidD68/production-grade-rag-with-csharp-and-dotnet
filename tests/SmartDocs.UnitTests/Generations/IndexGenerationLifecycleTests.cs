using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Generations;

namespace SmartDocs.UnitTests.Generations;

public sealed class IndexGenerationLifecycleTests
{
    [Fact]
    public async Task Discover_prepare_validate_publish_moves_the_pointer()
    {
        var harness = new LifecycleHarness();

        var discovered = await harness.Lifecycle.DiscoverAsync(GenerationFixtures.Spec);
        var (preparing, store) = await harness.Lifecycle.BeginPreparingAsync(discovered.Id);
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, preparing.Id, "tenant-a", "doc-1", "Remote work is allowed.", harness.Time.GetUtcNow(), chunkCount: 3);
        var ready = await harness.Lifecycle.ValidateAsync(preparing.Id);
        var published = await harness.Lifecycle.PublishAsync(ready.Id, expectedActive: null);

        Assert.Equal(IndexGenerationState.Discovered, discovered.State);
        Assert.Equal(IndexGenerationState.Preparing, preparing.State);
        Assert.Same(store, harness.Provisioner.Open(preparing));
        Assert.Equal((true, 1, 3), (ready.Validation!.Passed, ready.Validation.DocumentCount, ready.Validation.ChunkCount));
        Assert.Equal(IndexGenerationState.Published, published.State);
        Assert.Equal(new ActiveGeneration(published.Id, published.PhysicalIndexName, "1"), await harness.Pointer.ReadAsync());
    }

    [Fact]
    public async Task Publishing_the_next_generation_retires_the_previous_one()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync("v1");

        var g2 = await harness.PublishedAsync("v2");

        Assert.Equal(IndexGenerationState.Retired, (await harness.GetAsync(g1.Id)).State);
        Assert.Equal(IndexGenerationState.Published, g2.State);
        Assert.Equal(g2.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
    }

    [Fact]
    public async Task Rollback_restores_the_previous_generation_id()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync("v1 text");
        var g2 = await harness.PublishedAsync("v2 text");

        var restored = await harness.Lifecycle.RollbackAsync(g1.Id, (await harness.Pointer.ReadAsync())!.Value);

        Assert.Equal(IndexGenerationState.Published, restored.State);
        Assert.Equal(g1.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
        Assert.Equal(IndexGenerationState.Retired, (await harness.GetAsync(g2.Id)).State);
        Assert.Equal(["v1 text"], await harness.TextsAsync(restored));
    }

    [Fact]
    public async Task Rollback_needs_a_retired_generation_and_the_current_pointer()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync("v1");
        var stale = (await harness.Pointer.ReadAsync())!.Value;
        await harness.PublishedAsync("v2");
        var g3 = await harness.ReadyAsync("v3");
        var current = (await harness.Pointer.ReadAsync())!.Value;

        await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Lifecycle.RollbackAsync(g3.Id, current));
        await Assert.ThrowsAsync<PublishConflictException>(() => harness.Lifecycle.RollbackAsync(g1.Id, stale));
        Assert.Equal(IndexGenerationState.Retired, (await harness.GetAsync(g1.Id)).State);
    }

    [Fact]
    public async Task Collect_refuses_the_active_generation()
    {
        var harness = new LifecycleHarness(options: new GenerationLifecycleOptions { RetentionPeriod = TimeSpan.Zero });
        var g1 = await harness.PublishedAsync("v1");

        await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Lifecycle.CollectAsync(g1.Id));

        // A retired generation the pointer still names (moved outside the lifecycle) is refused too.
        var g2 = await harness.ReadyAsync("v2");
        var retired = await harness.Registry.TransitionAsync(g2.Id, IndexGenerationState.Retired, g2.Revision, "test");
        Assert.True(await harness.Pointer.TryCompareAndSwapAsync(await harness.Pointer.ReadAsync(), retired));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Lifecycle.CollectAsync(g2.Id));
        Assert.Contains("active", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Collect_refuses_a_generation_inside_retention_and_drops_it_after()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync("v1");
        await harness.PublishedAsync("v2");

        harness.Time.Advance(TimeSpan.FromHours(23));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Lifecycle.CollectAsync(g1.Id));
        Assert.Contains("retention", ex.Message, StringComparison.Ordinal);
        Assert.Equal(["v1"], await harness.TextsAsync(g1));

        harness.Time.Advance(TimeSpan.FromHours(1));
        var collected = await harness.Lifecycle.CollectAsync(g1.Id);

        Assert.Equal(IndexGenerationState.Collected, collected.State);
        Assert.Throws<InvalidOperationException>(() => harness.Provisioner.Open(g1));
    }

    [Fact]
    public async Task Failed_generations_are_collected_after_retention()
    {
        var harness = new LifecycleHarness();
        var (g1, _) = await harness.PreparingAsync();
        await harness.Lifecycle.ValidateAsync(g1.Id);   // empty: Failed

        harness.Time.Advance(TimeSpan.FromHours(24));
        var collected = await harness.Lifecycle.CollectAsync(g1.Id);

        Assert.Equal(IndexGenerationState.Collected, collected.State);
    }

    [Fact]
    public async Task Gates_decide_ready_or_failed_and_their_reports_are_kept()
    {
        var failingReport = new GenerationValidationReport(false, 0, 0, ["recall@5 0.41 < 0.80"], new Dictionary<string, double> { ["recall@5"] = 0.41 });
        var failing = new LifecycleHarness(gates: [new FixedGate(failingReport)]);
        var (g1, store) = await failing.PreparingAsync();
        await GenerationFixtures.SeedDocumentAsync(failing.Documents, store, g1.Id, "tenant-a", "doc-1", "text", failing.Time.GetUtcNow());

        var failed = await failing.Lifecycle.ValidateAsync(g1.Id);

        Assert.Equal(IndexGenerationState.Failed, failed.State);
        Assert.Equal(["recall@5 0.41 < 0.80"], failed.Validation!.Problems);
        Assert.Equal(0.41, failed.Validation.Metrics["recall@5"]);
        Assert.Equal((1, 1), (failed.Validation.DocumentCount, failed.Validation.ChunkCount));

        var passingReport = new GenerationValidationReport(true, 0, 0, [], new Dictionary<string, double> { ["recall@5"] = 0.93 });
        var passing = new LifecycleHarness(gates: [new FixedGate(passingReport)]);
        var ready = await passing.ReadyAsync("text");
        Assert.Equal(0.93, ready.Validation!.Metrics["recall@5"]);
    }

    private sealed class FixedGate(GenerationValidationReport report) : IGenerationGate
    {
        public ValueTask<GenerationValidationReport> EvaluateAsync(IndexGeneration generation, IVectorStore store, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(report);
    }
}
