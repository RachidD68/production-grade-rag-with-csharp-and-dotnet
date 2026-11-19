using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Generations;

namespace SmartDocs.UnitTests.Generations;

/// <summary>The Edition2.Labs <c>PublicationModel.TryPublish(prepared, expectedRevision)</c> cases, on the real lifecycle.</summary>
public sealed class PublicationCasTests
{
    [Fact]
    public async Task An_invalid_preparation_leaves_the_active_generation_unchanged()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync("Remote work is allowed two days a week.");
        var active = await harness.Pointer.ReadAsync();

        var (g2, _) = await harness.PreparingAsync();   // nothing written: below MinChunkCount
        var failed = await harness.Lifecycle.ValidateAsync(g2.Id);

        Assert.Equal(IndexGenerationState.Failed, failed.State);
        Assert.Contains(failed.Validation!.Problems, p => p.Contains("below the minimum", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Lifecycle.PublishAsync(g2.Id, active));
        Assert.Equal(active, await harness.Pointer.ReadAsync());
        Assert.Equal(IndexGenerationState.Published, (await harness.GetAsync(g1.Id)).State);
    }

    [Fact]
    public async Task A_stale_writer_with_an_old_expected_revision_loses()
    {
        var harness = new LifecycleHarness();
        await harness.PublishedAsync("v1 text");
        var seenByBoth = await harness.Pointer.ReadAsync();
        var g2 = await harness.ReadyAsync("v2 text");
        var g3 = await harness.ReadyAsync("v3 text");

        await harness.Lifecycle.PublishAsync(g2.Id, seenByBoth);
        var afterWinner = await harness.Pointer.ReadAsync();
        var ex = await Assert.ThrowsAsync<PublishConflictException>(() => harness.Lifecycle.PublishAsync(g3.Id, seenByBoth));

        Assert.Equal((g3.Id, seenByBoth, afterWinner), (ex.GenerationId, ex.Expected, ex.Actual));
        Assert.Equal(afterWinner, await harness.Pointer.ReadAsync());
        Assert.Equal(g2.Id, afterWinner!.Value.GenerationId);
        Assert.Equal(IndexGenerationState.Ready, (await harness.GetAsync(g3.Id)).State);
    }

    [Fact]
    public async Task Publishing_a_generation_that_is_not_ready_throws()
    {
        var harness = new LifecycleHarness();
        var (preparing, _) = await harness.PreparingAsync();

        var ex = await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Lifecycle.PublishAsync(preparing.Id, null));

        Assert.Equal((IndexGenerationState.Preparing, IndexGenerationState.Published), (ex.From, ex.To));
        Assert.Null(await harness.Pointer.ReadAsync());
    }

    [Fact]
    public async Task A_lost_pointer_swap_compensates_the_registry()
    {
        var pointer = new LosingPointer(new InMemoryActiveGenerationPointer());
        var harness = new LifecycleHarness(pointer);
        var g1 = await harness.PublishedAsync("v1 text");
        var g2 = await harness.ReadyAsync("v2 text");
        var active = await pointer.ReadAsync();

        pointer.LoseNextSwap = true;   // a concurrent writer moves the pointer between the check and the swap
        var ex = await Assert.ThrowsAsync<PublishConflictException>(() => harness.Lifecycle.PublishAsync(g2.Id, active));

        Assert.Equal(g2.Id, ex.GenerationId);
        Assert.Equal(active, await pointer.ReadAsync());
        var g1After = await harness.GetAsync(g1.Id);
        var g2After = await harness.GetAsync(g2.Id);
        Assert.Equal(IndexGenerationState.Published, g1After.State);
        Assert.Equal(IndexGenerationState.Ready, g2After.State);
        Assert.Equal(
            [IndexGenerationState.Retired, IndexGenerationState.Published],
            g1After.History.TakeLast(2).Select(t => t.To));
        Assert.StartsWith("compensated", g1After.History[^1].Reason, StringComparison.Ordinal);

        // The compensated generation is still publishable once the writer re-reads the pointer.
        var published = await harness.Lifecycle.PublishAsync(g2.Id, await pointer.ReadAsync());
        Assert.Equal(IndexGenerationState.Published, published.State);
        Assert.Equal(g2.Id, (await pointer.ReadAsync())!.Value.GenerationId);
    }

    /// <summary>A pointer whose next swap loses, as if another writer won the race.</summary>
    private sealed class LosingPointer(IActiveGenerationPointer inner) : IActiveGenerationPointer
    {
        public bool LoseNextSwap { get; set; }

        public string Kind => inner.Kind;

        public ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

        public ValueTask<bool> TryCompareAndSwapAsync(ActiveGeneration? expected, IndexGeneration next, CancellationToken cancellationToken = default)
        {
            if (LoseNextSwap)
            {
                LoseNextSwap = false;
                return ValueTask.FromResult(false);
            }
            return inner.TryCompareAndSwapAsync(expected, next, cancellationToken);
        }
    }
}
