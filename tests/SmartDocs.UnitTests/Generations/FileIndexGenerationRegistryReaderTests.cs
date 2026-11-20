using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Generations;

namespace SmartDocs.UnitTests.Generations;

/// <summary>
/// The lock-free generation registry reader the API opens over the reindex job's folder:
/// it reads while the writer holds its lock, sees every flushed transition, and never writes.
/// </summary>
public sealed class FileIndexGenerationRegistryReaderTests
{
    [Fact]
    public async Task The_reader_opens_beside_the_writer_and_sees_each_transition()
    {
        using var folder = new TempFolder();
        await using var writer = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path);
        var reader = FileIndexGenerationRegistryReader.Open(folder.Path);
        Assert.Null(await reader.GetAsync("g-missing"));

        var created = await writer.CreateAsync(GenerationFixtures.Spec);
        var seen = await reader.GetAsync(created.Id);
        Assert.Equal(IndexGenerationState.Discovered, seen?.State);

        var published = await GenerationFixtures.DriveAsync(writer, created, IndexGenerationState.Published);
        seen = await reader.GetAsync(created.Id);
        Assert.Equal(IndexGenerationState.Published, seen?.State);
        Assert.Equal(published.Revision, seen?.Revision);
        Assert.Equal(published.PhysicalIndexName, seen?.PhysicalIndexName);
    }

    [Fact]
    public async Task The_reader_follows_a_compaction_into_a_new_snapshot()
    {
        using var folder = new TempFolder();
        await using var writer = await FileIndexGenerationRegistry.OpenWriterAsync(folder.Path);
        var reader = FileIndexGenerationRegistryReader.Open(folder.Path);
        var first = await writer.CreateAsync(GenerationFixtures.Spec);
        Assert.NotNull(await reader.GetAsync(first.Id));

        await writer.CompactAsync();
        var second = await writer.CreateAsync(GenerationFixtures.Spec);

        var all = new List<IndexGeneration>();
        await foreach (var g in reader.ListAsync())
        {
            all.Add(g);
        }
        Assert.Equal([first.Id, second.Id], all.Select(g => g.Id));
    }

    [Fact]
    public async Task The_reader_refuses_every_write()
    {
        using var folder = new TempFolder();
        var reader = FileIndexGenerationRegistryReader.Open(folder.Path);

        await Assert.ThrowsAsync<NotSupportedException>(() => reader.CreateAsync(GenerationFixtures.Spec));
        await Assert.ThrowsAsync<NotSupportedException>(
            () => reader.TransitionAsync("g-1", IndexGenerationState.Preparing, 0, "no"));
    }

    [Fact]
    public async Task Opening_a_missing_folder_creates_nothing_and_reads_empty()
    {
        using var folder = new TempFolder();
        var missing = Path.Combine(folder.Path, "not-yet", "generations");

        // A read-only host must not write: the folder appears only when the writer runs.
        var reader = FileIndexGenerationRegistryReader.Open(missing);
        Assert.False(Directory.Exists(missing));
        Assert.False(Directory.Exists(Path.GetDirectoryName(missing)));

        Assert.Null(await reader.GetAsync("g-1"));
        var all = new List<IndexGeneration>();
        await foreach (var g in reader.ListAsync())
        {
            all.Add(g);
        }
        Assert.Empty(all);
        Assert.False(Directory.Exists(missing));

        // Once the writer creates the folder, the same reader follows it.
        await using var writer = await FileIndexGenerationRegistry.OpenWriterAsync(missing);
        var created = await writer.CreateAsync(GenerationFixtures.Spec);
        Assert.Equal(created.Id, (await reader.GetAsync(created.Id))?.Id);
    }
}
