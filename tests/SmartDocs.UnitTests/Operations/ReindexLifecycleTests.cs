using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Generations;
using SmartDocs.UnitTests.Generations;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// The lifecycle steps the reindex commands drive: erasure re-apply fails closed, a
/// publish reports what the erasures removed, and a publish that loses its registry step
/// never leaves the pointer silently on a generation that left its state.
/// </summary>
public sealed class ReindexLifecycleTests
{
    private const string Erased = "The medical leave of employee 4711 runs until March.";
    private const string ErasedEarlier = "The medical leave of employee 4711 runs until February.";
    private const string Kept = "Remote work is allowed two days a week.";

    private static ErasureTombstone Tombstone(LifecycleHarness harness, string documentId) =>
        new(0, "receipt-1", "tenant-a", documentId, [], harness.Time.GetUtcNow());

    [Fact]
    public async Task Erasure_re_apply_also_deletes_the_rows_of_a_revision_already_marked_collected()
    {
        var harness = new LifecycleHarness();
        var (g1, store) = await harness.PreparingAsync();
        var now = harness.Time.GetUtcNow();
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g1.Id, "tenant-a", "doc-1", Kept, now);
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g1.Id, "tenant-a", "doc-2", ErasedEarlier, now);
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g1.Id, "tenant-a", "doc-2", Erased, now, sourceSequence: 2);

        // The superseded revision is marked Collected, but its row delete never ran.
        var key = new DocumentKey(g1.Id, "tenant-a", "doc-2");
        var record = (await harness.Documents.GetAsync(key))!;
        var collected = await harness.Documents.SetStateAsync(key, "v1", PublicationState.Collected, record.Revision, "collect crashed after the registry write");
        Assert.True(collected.Succeeded, collected.Conflict);
        Assert.Contains(ErasedEarlier, await GenerationFixtures.TextsAsync(store));

        await harness.Erasures.AppendAsync(Tombstone(harness, "doc-2"));
        await harness.Lifecycle.ValidateAsync(g1.Id);
        var published = await harness.Lifecycle.PublishAsync(g1.Id, null);

        Assert.Equal([Kept], await harness.TextsAsync(published));
    }

    [Fact]
    public async Task A_publish_records_how_many_documents_the_erasures_removed_and_what_is_left()
    {
        var harness = new LifecycleHarness();
        var ready = await harness.ReadyAsync(Kept, Erased);
        await harness.Erasures.AppendAsync(Tombstone(harness, "doc-2"));

        var published = await harness.Lifecycle.PublishAsync(ready.Id, null);

        var reason = published.History[^1].Reason;
        Assert.Contains("erasures re-applied: 1 document(s)", reason, StringComparison.Ordinal);
        Assert.Contains("after erasure: 1 document(s), 1 chunk(s)", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_publish_whose_erasures_leave_fewer_chunks_than_the_minimum_is_refused_before_the_pointer_moves()
    {
        var harness = new LifecycleHarness();
        var ready = await harness.ReadyAsync(Erased);
        await harness.Erasures.AppendAsync(Tombstone(harness, "doc-1"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Lifecycle.PublishAsync(ready.Id, null));

        Assert.Contains("below the minimum", ex.Message, StringComparison.Ordinal);
        Assert.Null(await harness.Pointer.ReadAsync());
        Assert.Equal(IndexGenerationState.Ready, (await harness.GetAsync(ready.Id)).State);
    }

    [Fact]
    public async Task A_first_publish_whose_target_leaves_ready_after_the_swap_fails_loudly()
    {
        var pointer = new HookPointer(new InMemoryActiveGenerationPointer());
        var harness = new LifecycleHarness(pointer);
        var ready = await harness.ReadyAsync(Kept);

        // A racing operator retires the target right after the pointer moved to it.
        pointer.AfterNextSwap = async () =>
        {
            var current = await harness.GetAsync(ready.Id);
            await harness.Registry.TransitionAsync(ready.Id, IndexGenerationState.Retired, current.Revision, "retired by a racing operator");
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Lifecycle.PublishAsync(ready.Id, null));

        Assert.IsType<InvalidGenerationTransitionException>(ex.InnerException);
        Assert.Contains("was unset before the publish", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_publish_over_a_seeded_pointer_whose_target_leaves_ready_swaps_the_pointer_back()
    {
        var seeded = new ActiveGeneration("seed", "docs-live", "1");
        var pointer = new HookPointer(new InMemoryActiveGenerationPointer(seeded));
        var harness = new LifecycleHarness(pointer);
        var ready = await harness.ReadyAsync(Kept);

        pointer.AfterNextSwap = async () =>
        {
            var current = await harness.GetAsync(ready.Id);
            await harness.Registry.TransitionAsync(ready.Id, IndexGenerationState.Retired, current.Revision, "retired by a racing operator");
        };

        await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Lifecycle.PublishAsync(ready.Id, seeded));

        var now = (await pointer.ReadAsync())!.Value;
        Assert.Equal("seed", now.GenerationId);
        Assert.Equal("docs-live", now.PhysicalIndexName);
    }
}
