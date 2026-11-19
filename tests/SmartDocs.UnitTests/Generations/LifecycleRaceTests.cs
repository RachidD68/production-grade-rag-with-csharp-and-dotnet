using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Generations;

namespace SmartDocs.UnitTests.Generations;

/// <summary>Collect against rollback, and the registry step that follows the pointer swap.</summary>
public sealed class LifecycleRaceTests
{
    private static readonly GenerationLifecycleOptions NoRetention = new() { RetentionPeriod = TimeSpan.Zero };

    [Fact]
    public async Task Collect_wins_the_registry_move_before_it_drops_the_index()
    {
        RecordingProvisioner? provisioner = null;
        var harness = new LifecycleHarness(
            options: NoRetention,
            wrapProvisioner: (inner, registry) => provisioner = new RecordingProvisioner(inner, registry));
        var g1 = await harness.PublishedAsync("v1");
        await harness.PublishedAsync("v2");

        await harness.Lifecycle.CollectAsync(g1.Id);

        Assert.Equal([IndexGenerationState.Collected], provisioner!.StatesAtDrop);
    }

    [Fact]
    public async Task A_failed_drop_is_retried_by_collecting_again()
    {
        RecordingProvisioner? provisioner = null;
        var harness = new LifecycleHarness(
            options: NoRetention,
            wrapProvisioner: (inner, registry) => provisioner = new RecordingProvisioner(inner, registry));
        var g1 = await harness.PublishedAsync("v1");
        await harness.PublishedAsync("v2");

        provisioner!.FailNextDrop = true;
        await Assert.ThrowsAsync<IOException>(() => harness.Lifecycle.CollectAsync(g1.Id));
        Assert.Equal(IndexGenerationState.Collected, (await harness.GetAsync(g1.Id)).State);
        Assert.Equal(["v1"], await harness.TextsAsync(g1));   // not dropped yet

        var collected = await harness.Lifecycle.CollectAsync(g1.Id);

        Assert.Equal(IndexGenerationState.Collected, collected.State);
        Assert.Throws<InvalidOperationException>(() => harness.Provisioner.Open(g1));
    }

    [Fact]
    public async Task A_rollback_that_loses_to_collect_just_before_the_swap_ends_with_the_pointer_where_it_was()
    {
        var pointer = new HookPointer(new InMemoryActiveGenerationPointer());
        var harness = new LifecycleHarness(pointer, options: NoRetention);
        var g1 = await harness.PublishedAsync("v1");
        var g2 = await harness.PublishedAsync("v2");
        var active = (await pointer.ReadAsync())!.Value;

        pointer.BeforeNextSwap = async () => await harness.Lifecycle.CollectAsync(g1.Id);

        await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Lifecycle.RollbackAsync(g1.Id, active));

        Assert.Equal(g2.Id, (await pointer.ReadAsync())!.Value.GenerationId);
        Assert.Equal(IndexGenerationState.Published, (await harness.GetAsync(g2.Id)).State);
        Assert.Equal(IndexGenerationState.Collected, (await harness.GetAsync(g1.Id)).State);
    }

    [Fact]
    public async Task A_rollback_whose_target_is_collected_after_the_swap_moves_the_pointer_back()
    {
        var pointer = new HookPointer(new InMemoryActiveGenerationPointer());
        var harness = new LifecycleHarness(pointer, options: NoRetention);
        var g1 = await harness.PublishedAsync("v1");
        var g2 = await harness.PublishedAsync("v2");
        var active = (await pointer.ReadAsync())!.Value;

        // Collect checked the pointer before the swap and moves the registry right after it.
        pointer.AfterNextSwap = async () =>
        {
            var retired = await harness.GetAsync(g1.Id);
            await harness.Registry.TransitionAsync(g1.Id, IndexGenerationState.Collected, retired.Revision, "collected by a racing collect");
        };

        await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Lifecycle.RollbackAsync(g1.Id, active));

        Assert.Equal(g2.Id, (await pointer.ReadAsync())!.Value.GenerationId);
        Assert.Equal(IndexGenerationState.Published, (await harness.GetAsync(g2.Id)).State);
    }

    [Fact]
    public async Task The_registry_step_after_the_swap_is_retried_on_a_revision_conflict()
    {
        FlakyPublishRegistry? registry = null;
        var harness = new LifecycleHarness(wrapRegistry: inner => registry = new FlakyPublishRegistry(inner));
        var g1 = await harness.PublishedAsync("v1");
        var g2 = await harness.ReadyAsync("v2");

        registry!.PublishConflictsToRaise = 2;
        var published = await harness.Lifecycle.PublishAsync(g2.Id, await harness.Pointer.ReadAsync());

        Assert.Equal(IndexGenerationState.Published, published.State);
        Assert.Equal(g2.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
        Assert.Equal(IndexGenerationState.Retired, (await harness.GetAsync(g1.Id)).State);
    }

    [Fact]
    public async Task A_publish_left_half_done_is_recovered_by_publishing_again_from_the_target()
    {
        FlakyPublishRegistry? registry = null;
        var harness = new LifecycleHarness(wrapRegistry: inner => registry = new FlakyPublishRegistry(inner));
        await harness.PublishedAsync("v1");
        var g2 = await harness.ReadyAsync("v2");

        registry!.PublishConflictsToRaise = int.MaxValue;
        var expected = await harness.Pointer.ReadAsync();
        await Assert.ThrowsAsync<GenerationConcurrencyException>(() => harness.Lifecycle.PublishAsync(g2.Id, expected));
        var halfDone = (await harness.Pointer.ReadAsync())!.Value;
        Assert.Equal(g2.Id, halfDone.GenerationId);
        Assert.Equal(IndexGenerationState.Ready, (await harness.GetAsync(g2.Id)).State);

        registry.PublishConflictsToRaise = 0;
        var published = await harness.Lifecycle.PublishAsync(g2.Id, halfDone);

        Assert.Equal(IndexGenerationState.Published, published.State);
        Assert.Equal(g2.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
    }
}
