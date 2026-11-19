using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SmartDocs.Ingestion.Persistence;

namespace SmartDocs.UnitTests.Ingestion;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JournalLine<long>))]
[JsonSerializable(typeof(JournalSnapshot<long>))]
internal sealed partial class CounterJournalJson : JsonSerializerContext;

/// <summary>
/// The journal under the file registries: fsync'd appends, snapshot + rename + truncate,
/// replay of lines past the snapshot only, and torn-line recovery. The op is "add n to a
/// counter", which is NOT idempotent, so double application would show.
/// </summary>
public sealed class JsonlJournalTests
{
    private static (JsonlJournal<long> Journal, long Total) Open(TempDirectory dir, ILogger? logger = null)
    {
        var (journal, replay) = JsonlJournal.OpenWriter(
            dir.File("journal.jsonl"), dir.File("snapshot.json"),
            CounterJournalJson.Default.JournalLineInt64, CounterJournalJson.Default.JournalSnapshotInt64, logger);
        return (journal, (replay.Snapshot?.State ?? 0) + replay.Ops.Sum(l => l.Op));
    }

    [Fact]
    public void Appended_ops_are_replayed_on_reopen_with_their_sequences()
    {
        using var dir = new TempDirectory();
        var (journal, _) = Open(dir);
        Assert.Equal(1, journal.Append(5));
        Assert.Equal(2, journal.Append(7));
        journal.Dispose();

        var (reopened, total) = Open(dir);
        using (reopened)
        {
            Assert.Equal(12, total);
            Assert.Equal(2, reopened.LastSeq);
            Assert.Equal(3, reopened.Append(1));
        }
        Assert.Equal("{\"seq\":1,\"op\":5}", File.ReadLines(dir.File("journal.jsonl")).First());
    }

    [Fact]
    public void A_crash_between_the_snapshot_rename_and_the_journal_truncate_applies_each_op_once()
    {
        using var dir = new TempDirectory();
        var (journal, _) = Open(dir);
        journal.Append(5);
        journal.Append(7);
        byte[] beforeCompact;
        using (var shared = new FileStream(dir.File("journal.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var copy = new MemoryStream())
        {
            shared.CopyTo(copy);   // the writer still holds the file
            beforeCompact = copy.ToArray();
        }
        journal.Compact(12L, CounterJournalJson.Default.JournalSnapshotInt64);
        journal.Dispose();

        // Simulate the crash: the snapshot (lastSeq 2) was renamed into place, but the
        // journal still holds lines 1 and 2.
        File.WriteAllBytes(dir.File("journal.jsonl"), beforeCompact);

        var (reopened, total) = Open(dir);
        using (reopened)
        {
            Assert.Equal(12, total);
            Assert.Equal(2, reopened.LastSeq);
            Assert.Equal(3, reopened.Append(1));
        }
    }

    [Fact]
    public void A_torn_final_line_is_dropped_logged_and_cut_off()
    {
        using var dir = new TempDirectory();
        var (journal, _) = Open(dir);
        journal.Append(5);
        journal.Append(7);
        journal.Dispose();
        var bytes = File.ReadAllBytes(dir.File("journal.jsonl"));
        File.WriteAllBytes(dir.File("journal.jsonl"), bytes[..^4]);   // the crash cut the last append

        var logger = new CapturingLogger();
        var (reopened, total) = Open(dir, logger);
        using (reopened)
        {
            Assert.Equal(5, total);
            Assert.Equal(1, reopened.LastSeq);
            Assert.Equal(2, reopened.Append(3));
        }
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("torn", StringComparison.Ordinal));
        Assert.Equal(2, File.ReadAllLines(dir.File("journal.jsonl")).Length);
    }

    [Fact]
    public void A_corrupt_line_before_the_last_is_an_error_not_a_silent_skip()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("journal.jsonl"), "{\"seq\":1,\"op\":5}\nnot json\n{\"seq\":3,\"op\":1}\n");

        Assert.Throws<InvalidDataException>(() => Open(dir));
    }

    [Fact]
    public void A_reader_follows_appends_and_rebuilds_from_the_snapshot_after_a_compaction()
    {
        using var dir = new TempDirectory();
        var (journal, _) = Open(dir);
        using (journal)
        {
            journal.Append(5);
            var first = Read(dir, afterSeq: 0, full: true);
            Assert.Equal((0L, 1L, 5L), (first.Snapshot!.LastSeq, first.LastSeq, first.Ops.Sum(l => l.Op)));

            journal.Append(7);
            var second = Read(dir, afterSeq: 1, full: false);
            Assert.Null(second.Snapshot);
            Assert.Equal([7L], second.Ops.Select(l => l.Op));

            journal.Compact(12L, CounterJournalJson.Default.JournalSnapshotInt64);
            journal.Append(1);
            // The reader saw up to 1; lines 2 is now only in the snapshot, so it must rebuild.
            var third = Read(dir, afterSeq: 1, full: false);
            Assert.NotNull(third.Snapshot);
            Assert.Equal(13, third.Snapshot!.State + third.Ops.Sum(l => l.Op));
            Assert.Equal(3, third.LastSeq);
        }
    }

    private static JournalDelta<long, long> Read(TempDirectory dir, long afterSeq, bool full) =>
        JsonlJournal.ReadSince(
            dir.File("journal.jsonl"), dir.File("snapshot.json"),
            CounterJournalJson.Default.JournalLineInt64, CounterJournalJson.Default.JournalSnapshotInt64,
            () => 0L, afterSeq, full);
}
