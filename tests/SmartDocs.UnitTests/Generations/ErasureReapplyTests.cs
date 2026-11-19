using SmartDocs.Core.Registry;

namespace SmartDocs.UnitTests.Generations;

/// <summary>Contracts design section 4.4: publish and rollback re-apply erasures before the pointer moves.</summary>
public sealed class ErasureReapplyTests
{
    private const string Erased = "The medical leave of employee 4711 runs until March.";
    private const string Kept = "Remote work is allowed two days a week.";

    private static ErasureTombstone Tombstone(LifecycleHarness harness, string documentId, params string[] chunkIds) =>
        new(0, "receipt-1", "tenant-a", documentId, chunkIds, harness.Time.GetUtcNow());

    [Fact]
    public async Task Erasing_while_a_generation_is_preparing_then_publishing_it_hides_the_erased_text()
    {
        var harness = new LifecycleHarness();
        await harness.PublishedAsync(Kept, Erased);
        var (g2, store) = await harness.PreparingAsync();
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g2.Id, "tenant-a", "doc-1", Kept, harness.Time.GetUtcNow());
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g2.Id, "tenant-a", "doc-2", Erased, harness.Time.GetUtcNow());

        // The erasure runs while g2 is still being built; only the log records it for g2.
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        var sequence = await harness.Erasures.AppendAsync(Tombstone(harness, "doc-2"));
        var ready = await harness.Lifecycle.ValidateAsync(g2.Id);
        Assert.Contains(Erased, await harness.TextsAsync(ready));

        var published = await harness.Lifecycle.PublishAsync(g2.Id, await harness.Pointer.ReadAsync());

        Assert.Equal([Kept], await harness.TextsAsync(published));
        Assert.Equal(sequence, published.ErasureWatermark);
        var record = await harness.Documents.GetAsync(new DocumentKey(g2.Id, "tenant-a", "doc-2"));
        Assert.True(record!.Tombstoned);
        Assert.Null(record.PublishedVersion);
        Assert.All(record.Revisions, r => Assert.Equal(PublicationState.Collected, r.State));
    }

    [Fact]
    public async Task Erasing_then_rolling_back_hides_the_erased_text()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync(Kept, Erased);
        await harness.PublishedAsync(Kept);   // g2 never held the document

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await harness.Erasures.AppendAsync(Tombstone(harness, "doc-2"));
        Assert.Contains(Erased, await harness.TextsAsync(g1));   // the retired generation still holds it

        var restored = await harness.Lifecycle.RollbackAsync(g1.Id, (await harness.Pointer.ReadAsync())!.Value);

        Assert.Equal(g1.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
        Assert.Equal([Kept], await harness.TextsAsync(restored));
        Assert.Equal(1, restored.ErasureWatermark);
    }

    [Fact]
    public async Task Tombstones_at_or_below_the_watermark_are_not_re_applied()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync(Kept);
        await harness.Erasures.AppendAsync(Tombstone(harness, "doc-9"));
        var g2 = await harness.PublishedAsync(Kept);
        Assert.Equal(1, g2.ErasureWatermark);

        // Rolling back to g1 re-applies tombstone 1 and moves g1's watermark to 1. A row that the
        // tombstone would match is then written into g1: only a re-applied tombstone could remove it.
        var restored = await harness.Lifecycle.RollbackAsync(g1.Id, (await harness.Pointer.ReadAsync())!.Value);
        Assert.Equal(1, restored.ErasureWatermark);
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, harness.Provisioner.Open(g1), g1.Id, "tenant-a", "doc-9", "re-created",
            GenerationFixtures.Start.AddHours(-1));

        var again = await harness.Lifecycle.RollbackAsync(g2.Id, (await harness.Pointer.ReadAsync())!.Value);
        var back = await harness.Lifecycle.RollbackAsync(g1.Id, (await harness.Pointer.ReadAsync())!.Value);

        Assert.Equal(1, again.ErasureWatermark);
        Assert.Contains("re-created", await harness.TextsAsync(back));
    }

    [Fact]
    public async Task A_document_observed_after_its_erasure_is_kept()
    {
        var harness = new LifecycleHarness();
        await harness.Erasures.AppendAsync(Tombstone(harness, "doc-1"));
        harness.Time.Advance(TimeSpan.FromDays(30));

        var published = await harness.PublishedAsync("A new, unrelated document that reuses the id doc-1.");

        Assert.Single(await harness.TextsAsync(published));
        Assert.Equal(1, published.ErasureWatermark);
    }

    [Fact]
    public async Task A_chunk_level_erasure_deletes_only_the_listed_chunks()
    {
        var harness = new LifecycleHarness();
        var (g1, store) = await harness.PreparingAsync();
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g1.Id, "tenant-a", "doc-1", "Policy", harness.Time.GetUtcNow(), chunkCount: 3);
        await harness.Lifecycle.ValidateAsync(g1.Id);
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await harness.Erasures.AppendAsync(Tombstone(harness, "doc-1", "doc-1#1"));

        var published = await harness.Lifecycle.PublishAsync(g1.Id, null);

        Assert.Equal(["Policy (part 0)", "Policy (part 2)"], (await harness.TextsAsync(published)).Order(StringComparer.Ordinal));
        var record = await harness.Documents.GetAsync(new DocumentKey(g1.Id, "tenant-a", "doc-1"));
        Assert.Equal("v1", record!.PublishedVersion);
    }

    [Fact]
    public async Task An_erasure_in_another_tenant_leaves_the_same_document_id_alone()
    {
        var harness = new LifecycleHarness();
        var (g1, store) = await harness.PreparingAsync();
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g1.Id, "tenant-a", "doc-1", "tenant A text", harness.Time.GetUtcNow());
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g1.Id, "tenant-b", "doc-1", "tenant B text", harness.Time.GetUtcNow());
        await harness.Lifecycle.ValidateAsync(g1.Id);
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        await harness.Erasures.AppendAsync(new ErasureTombstone(0, "receipt-2", "tenant-b", "doc-1", [], harness.Time.GetUtcNow()));

        var published = await harness.Lifecycle.PublishAsync(g1.Id, null);

        Assert.Equal(["tenant A text"], await harness.TextsAsync(published));
    }
}
