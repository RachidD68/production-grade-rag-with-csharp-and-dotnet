using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Ingestion.Persistence;
using SmartDocs.UnitTests.Generations;
using SmartDocs.UnitTests.Ingestion;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// The shared journal under every registry the reindex tool writes (documents,
/// tombstones, generations): an append that fails part-way must never leave a corrupt
/// line in the middle of the journal, which would make the registry impossible to open.
/// </summary>
public sealed class ReindexJournalFaultTests
{
    private static (JsonlJournal<long> Journal, long Total) Open(TempFolder dir, FaultingStream.Holder? holder = null)
    {
        var (journal, replay) = JsonlJournal<long>.OpenWriterCore(
            dir.File("journal.jsonl"), dir.File("snapshot.json"),
            CounterJournalJson.Default.JournalLineInt64, CounterJournalJson.Default.JournalSnapshotInt64,
            NullLogger.Instance,
            holder is null ? null : file => holder.Stream = new FaultingStream(file));
        return (journal, (replay.Snapshot?.State ?? 0) + replay.Ops.Sum(l => l.Op));
    }

    [Fact]
    public void A_partial_append_is_truncated_so_the_next_append_and_the_reopen_succeed()
    {
        using var dir = new TempFolder();
        var holder = new FaultingStream.Holder();
        var (journal, _) = Open(dir, holder);
        journal.Append(5);

        holder.Stream!.FailNextWriteHalfway = true;
        Assert.Throws<IOException>(() => journal.Append(100));
        Assert.Equal(2, journal.Append(7));   // the failed op never got a sequence
        journal.Dispose();

        var (reopened, total) = Open(dir);
        using (reopened)
        {
            Assert.Equal(12, total);
            Assert.Equal(2, reopened.LastSeq);
        }
    }

    [Fact]
    public void A_partial_append_that_cannot_be_truncated_faults_the_writer_and_the_reopen_drops_the_torn_line()
    {
        using var dir = new TempFolder();
        var holder = new FaultingStream.Holder();
        var (journal, _) = Open(dir, holder);
        journal.Append(5);

        holder.Stream!.FailNextWriteHalfway = true;
        holder.Stream.FailSetLength = true;
        Assert.Throws<IOException>(() => journal.Append(100));
        var faulted = Assert.Throws<IOException>(() => journal.Append(7));
        Assert.Contains("faulted", faulted.Message, StringComparison.Ordinal);
        journal.Dispose();

        var (reopened, total) = Open(dir);
        using (reopened)
        {
            Assert.Equal(5, total);
            Assert.Equal(1, reopened.LastSeq);
        }
    }

    /// <summary>Writes through to the journal file, and can fail half-way through one write.</summary>
    internal sealed class FaultingStream(FileStream inner) : Stream
    {
        public sealed class Holder
        {
            public FaultingStream? Stream { get; set; }
        }

        public bool FailNextWriteHalfway { get; set; }

        public bool FailSetLength { get; set; }

        public override bool CanRead => false;

        public override bool CanSeek => true;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (FailNextWriteHalfway)
            {
                FailNextWriteHalfway = false;
                inner.Write(buffer[..(buffer.Length / 2)]);
                inner.Flush(flushToDisk: true);
                throw new IOException("simulated: the disk filled up half-way through the append");
            }
            inner.Write(buffer);
        }

        public override void SetLength(long value)
        {
            if (FailSetLength)
            {
                throw new IOException("simulated: the truncate failed too");
            }
            inner.SetLength(value);
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void Flush() => inner.Flush(flushToDisk: true);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
