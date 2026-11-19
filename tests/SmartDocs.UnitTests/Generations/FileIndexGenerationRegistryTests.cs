using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Generations;

namespace SmartDocs.UnitTests.Generations;

public sealed class FileIndexGenerationRegistryTests
{
    public static TheoryData<IndexGenerationState, IndexGenerationState> EveryPair()
    {
        var data = new TheoryData<IndexGenerationState, IndexGenerationState>();
        foreach (var from in Enum.GetValues<IndexGenerationState>())
        {
            foreach (var to in Enum.GetValues<IndexGenerationState>())
            {
                data.Add(from, to);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryPair))]
    public async Task Every_allowed_and_every_forbidden_transition(IndexGenerationState from, IndexGenerationState to)
    {
        using var folder = new TempFolder();
        await using var registry = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path);
        var generation = await GenerationFixtures.DriveAsync(registry, await registry.CreateAsync(GenerationFixtures.Spec), from);

        if (IndexGenerationTransitions.IsAllowed(from, to))
        {
            var moved = await registry.TransitionAsync(generation.Id, to, generation.Revision, "allowed");
            Assert.Equal(to, moved.State);
            Assert.Equal(generation.Revision + 1, moved.Revision);
            Assert.Equal(new GenerationTransition(from, to, moved.History[^1].AtUtc, "allowed"), moved.History[^1]);
        }
        else
        {
            var ex = await Assert.ThrowsAsync<InvalidGenerationTransitionException>(
                () => registry.TransitionAsync(generation.Id, to, generation.Revision, "forbidden"));
            Assert.Equal((from, to), (ex.From, ex.To));
            Assert.Equal(generation, await registry.GetAsync(generation.Id));
        }
    }

    [Fact]
    public async Task Is_durable_and_names_generations_per_day()
    {
        using var folder = new TempFolder();
        var time = new MutableTimeProvider(GenerationFixtures.Start);
        await using var registry = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path, "docs", time);

        var first = await registry.CreateAsync(GenerationFixtures.Spec);
        var second = await registry.CreateAsync(GenerationFixtures.Spec with { Reason = "re-chunk" });

        Assert.Equal(RegistryDurability.Durable, registry.Durability);
        Assert.Equal(("g-20261119-001", "docs__g-20261119-001", IndexGenerationState.Discovered, 1L),
            (first.Id, first.PhysicalIndexName, first.State, first.Revision));
        Assert.Equal("g-20261119-002", second.Id);
        Assert.Equal(GenerationFixtures.Start, first.CreatedUtc);
    }

    [Fact]
    public async Task Survives_a_restart_with_states_revisions_watermarks_and_reports()
    {
        using var folder = new TempFolder();
        var report = new GenerationValidationReport(true, 2, 5, [], new Dictionary<string, double> { ["recall@5"] = 0.91 });
        IndexGeneration before;
        await using (var registry = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path))
        {
            var generation = await GenerationFixtures.DriveAsync(registry, await registry.CreateAsync(GenerationFixtures.Spec), IndexGenerationState.Validating);
            before = await registry.TransitionAsync(generation.Id, IndexGenerationState.Ready, generation.Revision, "gates passed", report, erasureWatermark: 7);
        }

        await using var reopened = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path);
        var after = await reopened.GetAsync(before.Id);

        Assert.NotNull(after);
        Assert.Equal((IndexGenerationState.Ready, before.Revision, 7L), (after.State, after.Revision, after.ErasureWatermark));
        Assert.Equal(before.History, after.History);
        Assert.Equal(0.91, after.Validation!.Metrics["recall@5"]);
        Assert.Equal(before.Spec.Parsers, after.Spec.Parsers);
        Assert.Equal(before.Spec with { Parsers = after.Spec.Parsers }, after.Spec);
        Assert.Equal("g-" + DateTime.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "-002",
            (await reopened.CreateAsync(GenerationFixtures.Spec)).Id);
    }

    [Fact]
    public async Task A_stale_revision_loses()
    {
        using var folder = new TempFolder();
        await using var registry = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path);
        var generation = await registry.CreateAsync(GenerationFixtures.Spec);
        await registry.TransitionAsync(generation.Id, IndexGenerationState.Preparing, generation.Revision, "first writer");

        var ex = await Assert.ThrowsAsync<GenerationConcurrencyException>(
            () => registry.TransitionAsync(generation.Id, IndexGenerationState.Preparing, generation.Revision, "stale writer"));

        Assert.Equal((1L, 2L), (ex.Expected, ex.Actual));
    }

    [Fact]
    public async Task A_second_writer_fails_fast()
    {
        using var folder = new TempFolder();
        await using var writer = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path);

        var ex = await Assert.ThrowsAsync<IOException>(() => FileIndexGenerationRegistry.OpenWriterAsync(folder.Path));

        Assert.Contains("Another writer holds", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_torn_final_line_is_dropped_and_the_registry_opens()
    {
        using var folder = new TempFolder();
        string id;
        await using (var registry = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path))
        {
            var generation = await registry.CreateAsync(GenerationFixtures.Spec);
            id = generation.Id;
            await registry.TransitionAsync(id, IndexGenerationState.Preparing, generation.Revision, "build");
        }
        await File.AppendAllTextAsync(folder.File("generations.journal.jsonl"), "{\"seq\":3,\"op\":{\"id\":\"" + id + "\",\"sta");

        await using (var reopened = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path))
        {
            var generation = await reopened.GetAsync(id);
            Assert.Equal((IndexGenerationState.Preparing, 2L), (generation!.State, generation.Revision));
            await reopened.TransitionAsync(id, IndexGenerationState.Validating, 2, "after the torn line");
        }

        await using var third = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path);
        Assert.Equal(IndexGenerationState.Validating, (await third.GetAsync(id))!.State);
    }

    [Fact]
    public async Task A_crash_between_the_snapshot_rename_and_the_truncate_applies_each_op_once()
    {
        using var folder = new TempFolder();
        var journal = folder.File("generations.journal.jsonl");
        IndexGeneration before;
        await using (var registry = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path))
        {
            var generation = await GenerationFixtures.DriveAsync(registry, await registry.CreateAsync(GenerationFixtures.Spec), IndexGenerationState.Ready);
            before = generation;
            var journalBeforeCompaction = await ReadSharedAsync(journal);
            await registry.CompactAsync();
            Assert.Equal(0, new FileInfo(journal).Length);

            // Simulate the crash: the snapshot was moved into place but the journal was never truncated.
            await registry.DisposeAsync();
            await File.WriteAllBytesAsync(journal, journalBeforeCompaction);
        }

        await using var reopened = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path);
        var after = await reopened.GetAsync(before.Id);

        Assert.Equal(before.Revision, after!.Revision);
        Assert.Equal(before.History.Count, after.History.Count);
        var published = await reopened.TransitionAsync(before.Id, IndexGenerationState.Published, before.Revision, "after replay");
        Assert.Equal(before.Revision + 1, published.Revision);
    }

    private static async Task<byte[]> ReadSharedAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }
}
