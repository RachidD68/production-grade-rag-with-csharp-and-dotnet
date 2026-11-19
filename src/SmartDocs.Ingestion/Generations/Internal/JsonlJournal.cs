using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;

namespace SmartDocs.Ingestion.Generations.Internal;

/// <summary>One journal line: <c>{ "seq": n, "op": ... }</c>.</summary>
internal sealed record JournalLine<TOp>(long Seq, TOp Op);

/// <summary>The snapshot file: <c>{ "lastSeq": n, "state": ... }</c>.</summary>
internal sealed record JournalSnapshot<TState>(long LastSeq, TState State);

/// <summary>What <see cref="JsonlJournal{TOp, TState}.Open"/> found on disk.</summary>
internal sealed record JournalReplay<TOp, TState>(TState? Snapshot, IReadOnlyList<TOp> Ops);

/// <summary>
/// Private copy of the JSON Lines journal of the contracts design (section 3.2), used by
/// the generation registry until the shared <c>Persistence/JsonlJournal</c> lands and
/// the reindex wave points this folder at it.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Each op line is <c>{ "seq": n, "op": ... }</c>, flushed to disk on every append.</item>
/// <item>A snapshot is written to a temporary file, flushed, moved over the snapshot, and
/// only THEN is the journal truncated.</item>
/// <item>Replay loads the snapshot, then applies the journal ops whose <c>seq</c> is above the
/// snapshot's <c>lastSeq</c> only, so a crash between the move and the truncate replays nothing
/// twice. A torn final line is logged and truncated; a torn line anywhere else is corruption.</item>
/// <item>The writer holds <c>{name}.lock</c> with <see cref="FileShare.None"/> for its lifetime,
/// so a second writer fails fast.</item>
/// </list>
/// </remarks>
internal sealed class JsonlJournal<TOp, TState> : IDisposable
    where TOp : class
    where TState : class
{
    private readonly string _snapshotPath;
    private readonly JsonTypeInfo<JournalLine<TOp>> _lineInfo;
    private readonly JsonTypeInfo<JournalSnapshot<TState>> _snapshotInfo;
    private readonly FileStream _lockStream;
    private readonly FileStream _journal;
    private bool _faulted;

    private JsonlJournal(
        string snapshotPath,
        JsonTypeInfo<JournalLine<TOp>> lineInfo,
        JsonTypeInfo<JournalSnapshot<TState>> snapshotInfo,
        FileStream lockStream,
        FileStream journal,
        long lastSequence,
        int opsSinceSnapshot)
    {
        _snapshotPath = snapshotPath;
        _lineInfo = lineInfo;
        _snapshotInfo = snapshotInfo;
        _lockStream = lockStream;
        _journal = journal;
        LastSequence = lastSequence;
        OpsSinceSnapshot = opsSinceSnapshot;
    }

    /// <summary>The sequence of the last op written or replayed.</summary>
    public long LastSequence { get; private set; }

    /// <summary>Ops in the journal file since the last snapshot.</summary>
    public int OpsSinceSnapshot { get; private set; }

    /// <summary>Take the writer lock, replay the files and open the journal for appends.</summary>
    /// <param name="directory">The folder that holds the files.</param>
    /// <param name="name">File-name prefix: <c>{name}.journal.jsonl</c>, <c>{name}.snapshot.json</c>, <c>{name}.lock</c>.</param>
    /// <param name="lineInfo">Source-generated metadata of a journal line.</param>
    /// <param name="snapshotInfo">Source-generated metadata of the snapshot.</param>
    /// <param name="logger">Receives the torn-line warning.</param>
    /// <param name="replay">The snapshot state and the ops to apply after it, in order.</param>
    public static JsonlJournal<TOp, TState> Open(
        string directory,
        string name,
        JsonTypeInfo<JournalLine<TOp>> lineInfo,
        JsonTypeInfo<JournalSnapshot<TState>> snapshotInfo,
        ILogger logger,
        out JournalReplay<TOp, TState> replay)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Directory.CreateDirectory(directory);

        var lockPath = Path.Combine(directory, name + ".lock");
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException(
                $"Another writer holds '{lockPath}'. Only one process may write the '{name}' journal in '{directory}'; readers do not take this lock.",
                ex);
        }

        try
        {
            var snapshotPath = Path.Combine(directory, name + ".snapshot.json");
            var journalPath = Path.Combine(directory, name + ".journal.jsonl");

            JournalSnapshot<TState>? snapshot = null;
            if (File.Exists(snapshotPath))
            {
                var bytes = File.ReadAllBytes(snapshotPath);
                snapshot = JsonSerializer.Deserialize(bytes, snapshotInfo)
                    ?? throw new InvalidDataException($"Snapshot '{snapshotPath}' is empty.");
            }

            var journal = new FileStream(journalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
            try
            {
                var lastSequence = snapshot?.LastSeq ?? 0;
                var (ops, linesInFile, validLength) = ReadOps(journal, journalPath, lineInfo, logger, ref lastSequence);
                if (validLength < journal.Length)
                {
                    journal.SetLength(validLength);
                    journal.Flush(flushToDisk: true);
                }
                journal.Seek(0, SeekOrigin.End);
                replay = new JournalReplay<TOp, TState>(snapshot?.State, ops);
                return new JsonlJournal<TOp, TState>(snapshotPath, lineInfo, snapshotInfo, lockStream, journal, lastSequence, linesInFile);
            }
            catch
            {
                journal.Dispose();
                throw;
            }
        }
        catch
        {
            lockStream.Dispose();
            throw;
        }
    }

    /// <summary>Append one op, flushed to disk; returns its sequence.</summary>
    /// <remarks>
    /// A write that fails part-way is truncated back to the length before the append, so a
    /// partial line never ends up in the middle of the journal (which the next open would
    /// reject as corruption). If that truncation fails too, the writer is faulted and every
    /// later append throws; reopening the journal drops the torn final line.
    /// </remarks>
    public long Append(TOp op)
    {
        ArgumentNullException.ThrowIfNull(op);
        if (_faulted)
        {
            throw new IOException("The journal writer is faulted after a failed append; reopen the journal to recover.");
        }
        var sequence = LastSequence + 1;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new JournalLine<TOp>(sequence, op), _lineInfo);
        var lengthBefore = _journal.Length;
        try
        {
            _journal.Write(bytes);
            _journal.WriteByte((byte)'\n');
            _journal.Flush(flushToDisk: true);
        }
        catch (IOException)
        {
            try
            {
                _journal.SetLength(lengthBefore);
                _journal.Seek(0, SeekOrigin.End);
                _journal.Flush(flushToDisk: true);
            }
            catch (IOException)
            {
                _faulted = true;
            }
            throw;
        }
        LastSequence = sequence;
        OpsSinceSnapshot++;
        return sequence;
    }

    /// <summary>
    /// Write <paramref name="state"/> as the snapshot at <see cref="LastSequence"/>
    /// (temporary file, flush, atomic move), then truncate the journal.
    /// </summary>
    public void WriteSnapshot(TState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var temporary = _snapshotPath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new JournalSnapshot<TState>(LastSequence, state), _snapshotInfo);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _snapshotPath, overwrite: true);
        _journal.SetLength(0);
        _journal.Flush(flushToDisk: true);
        OpsSinceSnapshot = 0;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _journal.Dispose();
        _lockStream.Dispose();
    }

    private static (List<TOp> Ops, int Lines, long ValidLength) ReadOps(
        FileStream journal,
        string journalPath,
        JsonTypeInfo<JournalLine<TOp>> lineInfo,
        ILogger logger,
        ref long lastSequence)
    {
        var content = new byte[journal.Length];
        journal.Seek(0, SeekOrigin.Begin);
        journal.ReadExactly(content);

        List<TOp> ops = [];
        var lines = 0;
        var start = 0;
        while (start < content.Length)
        {
            var newline = Array.IndexOf(content, (byte)'\n', start);
            var end = newline < 0 ? content.Length : newline;
            var isLast = newline < 0 || newline == content.Length - 1;
            ReadOnlySpan<byte> segment = content.AsSpan(start, end - start);

            JournalLine<TOp>? line = null;
            var torn = newline < 0;   // no terminating newline: the append did not finish
            if (!torn && !segment.IsWhiteSpace())
            {
                try
                {
                    line = JsonSerializer.Deserialize(segment, lineInfo);
                    torn = line is null;
                }
                catch (JsonException)
                {
                    torn = true;
                }
            }

            if (torn && !segment.IsWhiteSpace())
            {
                if (!isLast)
                {
                    throw new InvalidDataException(
                        $"Journal '{journalPath}' is corrupt at byte {start}: only the final line may be torn.");
                }
                JournalLog.TornFinalLine(logger, journalPath, start, content.Length - start);
                return (ops, lines, start);
            }

            if (line is not null)
            {
                lines++;
                if (line.Seq > lastSequence)
                {
                    ops.Add(line.Op);
                    lastSequence = line.Seq;
                }
            }
            start = end + 1;
        }
        return (ops, lines, content.Length);
    }
}

file static class SpanExtensions
{
    public static bool IsWhiteSpace(this ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
        {
            if (b is not ((byte)' ' or (byte)'\r' or (byte)'\t'))
            {
                return false;
            }
        }
        return true;
    }
}


internal static partial class JournalLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
        Message = "Journal {JournalPath}: dropping a torn final line at byte {Offset} ({Length} bytes); the last append did not complete.")]
    public static partial void TornFinalLine(ILogger logger, string journalPath, int offset, int length);
}
