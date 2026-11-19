using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Persistence;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>The durable erasure log (Ch27): sequences survive restarts and replay is exactly-once.</summary>
public sealed class FileErasureTombstoneLogTests
{
    private static ErasureTombstone Tombstone(string document) =>
        new(0, "receipt-1", "tenant-a", document, [], new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero));

    private static async Task<List<ErasureTombstone>> ReadAllAsync(FileErasureTombstoneLog log, long after = 0)
    {
        var list = new List<ErasureTombstone>();
        await foreach (var t in log.ReadSinceAsync(after))
        {
            list.Add(t);
        }
        return list;
    }

    [Fact]
    public async Task Tombstones_and_their_sequences_survive_a_restart()
    {
        using var dir = new TempDirectory();
        await using (var log = await FileErasureTombstoneLog.OpenAsync(dir.Path))
        {
            Assert.Equal(1, await log.AppendAsync(Tombstone("doc-1")));
            Assert.Equal(2, await log.AppendAsync(Tombstone("doc-2") with { Sequence = 99 }));
        }

        await using var reopened = await FileErasureTombstoneLog.OpenAsync(dir.Path);
        Assert.Equal(3, await reopened.AppendAsync(Tombstone("doc-3")));

        var since1 = await ReadAllAsync(reopened, after: 1);
        Assert.Equal([2L, 3L], since1.Select(t => t.Sequence));
        Assert.Equal(["doc-2", "doc-3"], since1.Select(t => t.DocumentId));
    }

    [Fact]
    public async Task A_crash_between_the_snapshot_rename_and_the_journal_truncate_does_not_duplicate_an_erasure()
    {
        using var dir = new TempDirectory();
        await using (var log = await FileErasureTombstoneLog.OpenAsync(dir.Path))
        {
            await log.AppendAsync(Tombstone("doc-1"));
            await log.AppendAsync(Tombstone("doc-2"));
        }
        var journal = Path.Combine(dir.Path, FileErasureTombstoneLog.JournalFileName);
        var uncompacted = File.ReadAllBytes(journal);
        await using (await FileErasureTombstoneLog.OpenAsync(dir.Path))
        {
        }
        File.WriteAllBytes(journal, uncompacted);

        await using var recovered = await FileErasureTombstoneLog.OpenAsync(dir.Path);

        Assert.Equal([1L, 2L], (await ReadAllAsync(recovered)).Select(t => t.Sequence));
        Assert.Equal(3, await recovered.AppendAsync(Tombstone("doc-3")));
    }

    [Fact]
    public async Task A_second_writer_fails_fast()
    {
        using var dir = new TempDirectory();
        await using var log = await FileErasureTombstoneLog.OpenAsync(dir.Path);

        await Assert.ThrowsAsync<IOException>(() => FileErasureTombstoneLog.OpenAsync(dir.Path));
    }
}
