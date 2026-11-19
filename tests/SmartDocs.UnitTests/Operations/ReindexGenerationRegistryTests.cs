using Microsoft.Extensions.Logging;
using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Generations;
using SmartDocs.UnitTests.Generations;
using SmartDocs.UnitTests.Ingestion;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// The generation registry the reindex tool writes, now over the shared
/// <c>Persistence/JsonlJournal</c> (one journal implementation for every registry).
/// </summary>
public sealed class ReindexGenerationRegistryTests
{
    [Fact]
    public async Task A_failed_snapshot_after_a_durable_append_still_reports_the_committed_transition()
    {
        using var dir = new TempFolder();
        // A directory where the snapshot's temporary file must go: every snapshot write fails.
        Directory.CreateDirectory(dir.File("generations.snapshot.json.tmp"));
        var logger = new CapturingLogger();

        await using (var registry = await FileIndexGenerationRegistry.OpenWriterAsync(dir.Path, "docs", logger: logger))
        {
            for (var i = 0; i < FileIndexGenerationRegistry.SnapshotEvery; i++)
            {
                // The last create crosses SnapshotEvery and triggers the (failing) snapshot.
                await registry.CreateAsync(GenerationFixtures.Spec);
            }
            Assert.Equal(FileIndexGenerationRegistry.SnapshotEvery, await CountAsync(registry));
        }

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("snapshot", StringComparison.OrdinalIgnoreCase));

        await using var reopened = await FileIndexGenerationRegistry.OpenWriterAsync(dir.Path, "docs");
        Assert.Equal(FileIndexGenerationRegistry.SnapshotEvery, await CountAsync(reopened));
    }

    [Fact]
    public async Task The_registry_files_keep_their_names_and_line_format_after_the_journal_dedup()
    {
        using var dir = new TempFolder();
        await using (var registry = await FileIndexGenerationRegistry.OpenWriterAsync(dir.Path, "docs"))
        {
            var created = await registry.CreateAsync(GenerationFixtures.Spec);
            await registry.TransitionAsync(created.Id, IndexGenerationState.Preparing, created.Revision, "build started");
            await registry.CompactAsync();
            await registry.TransitionAsync(created.Id, IndexGenerationState.Failed, created.Revision + 1, "broken");
        }

        Assert.True(File.Exists(dir.File("generations.snapshot.json")));
        Assert.True(File.Exists(dir.File("generations.lock")));
        var line = Assert.Single(File.ReadAllLines(dir.File("generations.journal.jsonl")));
        Assert.StartsWith("{\"seq\":3,\"op\":{", line, StringComparison.Ordinal);

        await using var reopened = await FileIndexGenerationRegistry.OpenWriterAsync(dir.Path, "docs");
        var generation = Assert.Single(await ListAsync(reopened));
        Assert.Equal(IndexGenerationState.Failed, generation.State);
        Assert.Equal(3, generation.Revision);
    }

    [Fact]
    public async Task A_second_writer_on_the_same_folder_fails_fast()
    {
        using var dir = new TempFolder();
        await using var first = await FileIndexGenerationRegistry.OpenWriterAsync(dir.Path, "docs");
        var ex = await Assert.ThrowsAsync<IOException>(() => FileIndexGenerationRegistry.OpenWriterAsync(dir.Path, "docs"));
        Assert.Contains("generations.lock", ex.Message, StringComparison.Ordinal);
    }

    private static async Task<int> CountAsync(IIndexGenerationRegistry registry) => (await ListAsync(registry)).Count;

    private static async Task<List<IndexGeneration>> ListAsync(IIndexGenerationRegistry registry)
    {
        List<IndexGeneration> all = [];
        await foreach (var generation in registry.ListAsync())
        {
            all.Add(generation);
        }
        return all;
    }
}
