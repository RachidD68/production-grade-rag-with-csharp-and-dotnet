using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;

namespace SmartDocs.Ingestion.Persistence;

/// <summary>One line of a <see cref="JsonlJournal{TOp}"/>: <c>{"seq":N,"op":{...}}</c>.</summary>
/// <typeparam name="TOp">The operation type.</typeparam>
/// <param name="Seq">The operation's position, strictly increasing across snapshots.</param>
/// <param name="Op">The operation.</param>
public sealed record JournalLine<TOp>(long Seq, TOp Op);

/// <summary>The snapshot file of a <see cref="JsonlJournal{TOp}"/>: <c>{"lastSeq":N,"state":{...}}</c>.</summary>
/// <typeparam name="TState">The state type.</typeparam>
/// <param name="LastSeq">The sequence of the last operation folded into <paramref name="State"/>.</param>
/// <param name="State">The state after every operation up to <paramref name="LastSeq"/>.</param>
public sealed record JournalSnapshot<TState>(long LastSeq, TState State);

/// <summary>What a reader got from <see cref="JsonlJournal.ReadSince{TOp, TState}"/>.</summary>
/// <typeparam name="TState">The state type.</typeparam>
/// <typeparam name="TOp">The operation type.</typeparam>
/// <param name="Snapshot">
/// Non-null when the reader must rebuild its state from this snapshot (first read, or the
/// journal was compacted past what the reader had seen); <see langword="null"/> when
/// <paramref name="Ops"/> continue the reader's own state.
/// </param>
/// <param name="Ops">The operations to apply, in order, with no gap.</param>
/// <param name="LastSeq">The reader's sequence after applying them.</param>
public sealed record JournalDelta<TState, TOp>(
    JournalSnapshot<TState>? Snapshot,
    IReadOnlyList<JournalLine<TOp>> Ops,
    long LastSeq);

/// <summary>
/// Reference (not printed): a dependency-free, append-only JSON Lines journal with a
/// snapshot, the persistence under the file document registry, the erasure tombstone
/// log and the file generation registry.
/// </summary>
/// <remarks>
/// <para>
/// <b>Append.</b> Each operation is one line <c>{"seq":N,"op":{...}}</c>, written in a
/// single write and flushed to disk (<c>FileStream.Flush(flushToDisk: true)</c>) before
/// <see cref="Append"/> returns.
/// </para>
/// <para>
/// <b>Compact.</b> <see cref="Compact{TState}"/> writes <c>{"lastSeq":N,"state":...}</c> to
/// a temporary file, flushes it, renames it over the snapshot, and only then truncates the
/// journal. Sequences keep counting from <c>N</c>.
/// </para>
/// <para>
/// <b>Replay is idempotent.</b> Opening loads the snapshot and applies only the journal
/// lines with <c>seq &gt; lastSeq</c>. A crash between the rename and the truncate leaves
/// lines the snapshot already contains; they are skipped, so every operation is applied
/// exactly once. A torn final line (a crash mid-append) is logged as a warning and cut off;
/// a corrupt line anywhere else is an error.
/// </para>
/// <para>
/// One writer per file: the owner (for example <c>FileDocumentRegistry</c>) holds a lock
/// file. Readers never lock: <see cref="JsonlJournal.ReadSince{TOp, TState}"/> opens both files with
/// <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/> and ignores an
/// incomplete last line.
/// </para>
/// </remarks>
/// <typeparam name="TOp">The operation type.</typeparam>
public sealed class JsonlJournal<TOp> : IDisposable
{
    private const int MaxReadAttempts = 8;

    private readonly FileStream _stream;
    private readonly Stream _writer;
    private readonly JsonTypeInfo<JournalLine<TOp>> _lineType;
    private readonly Lock _lock = new();
    private long _lastSeq;
    private int _linesSinceCompact;
    private bool _disposed;
    private bool _faulted;

    private JsonlJournal(string journalPath, string snapshotPath, FileStream stream, Stream writer, JsonTypeInfo<JournalLine<TOp>> lineType, long lastSeq, int lines)
    {
        JournalPath = journalPath;
        SnapshotPath = snapshotPath;
        _stream = stream;
        _writer = writer;
        _lineType = lineType;
        _lastSeq = lastSeq;
        _linesSinceCompact = lines;
    }

    /// <summary>The journal file (<c>*.jsonl</c>).</summary>
    public string JournalPath { get; }

    /// <summary>The snapshot file.</summary>
    public string SnapshotPath { get; }

    /// <summary>The sequence of the last operation appended or replayed.</summary>
    public long LastSeq
    {
        get
        {
            lock (_lock)
            {
                return _lastSeq;
            }
        }
    }

    /// <summary>The number of lines in the journal since the last compaction.</summary>
    public int LinesSinceCompact
    {
        get
        {
            lock (_lock)
            {
                return _linesSinceCompact;
            }
        }
    }

    /// <summary>
    /// Open the journal for writing and recover it: load the snapshot, cut a torn final line
    /// (logged as a warning), and return the journal lines with a sequence above the
    /// snapshot's. The caller must already hold the single-writer lock.
    /// </summary>
    /// <param name="journalPath">The journal file; created when missing.</param>
    /// <param name="snapshotPath">The snapshot file; may be missing.</param>
    /// <param name="lineType">Source-generated metadata for a journal line.</param>
    /// <param name="snapshotType">Source-generated metadata for the snapshot.</param>
    /// <param name="logger">Receives the torn-line warning.</param>
    /// <param name="writeThrough">
    /// Test seam: wraps the journal file for appends and truncation (a stream that fails
    /// part-way through a write). <see langword="null"/> writes the file directly.
    /// </param>
    /// <returns>
    /// The open journal, and the state to rebuild: <see cref="JournalDelta{TState, TOp}.Snapshot"/>
    /// (<see langword="null"/> when there is none) then <see cref="JournalDelta{TState, TOp}.Ops"/>,
    /// each to be applied exactly once.
    /// </returns>
    /// <exception cref="InvalidDataException">A line other than the last is corrupt, or a sequence is missing.</exception>
    internal static (JsonlJournal<TOp> Journal, JournalDelta<TState, TOp> Replay) OpenWriterCore<TState>(
        string journalPath,
        string snapshotPath,
        JsonTypeInfo<JournalLine<TOp>> lineType,
        JsonTypeInfo<JournalSnapshot<TState>> snapshotType,
        ILogger? logger = null,
        Func<FileStream, Stream>? writeThrough = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(journalPath);
        ArgumentException.ThrowIfNullOrEmpty(snapshotPath);
        ArgumentNullException.ThrowIfNull(lineType);
        ArgumentNullException.ThrowIfNull(snapshotType);

        var snapshot = ReadSnapshot(snapshotPath, snapshotType);
        var lastSeq = snapshot?.LastSeq ?? 0;

        var stream = new FileStream(journalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        try
        {
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            var (lines, goodLength, torn) = ParseLines(bytes, lineType, journalPath, strict: true);
            if (torn)
            {
                JournalLog.TornLine(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, journalPath, bytes.Length - goodLength);
                stream.SetLength(goodLength);
                stream.Flush(flushToDisk: true);
            }
            var replay = new List<JournalLine<TOp>>(lines.Count);
            foreach (var line in lines)
            {
                if (line.Seq <= lastSeq)
                {
                    continue;   // already folded into the snapshot (crash between rename and truncate)
                }
                if (line.Seq != lastSeq + 1)
                {
                    throw new InvalidDataException(
                        $"Journal '{journalPath}' jumps from sequence {lastSeq} to {line.Seq}; an operation is missing.");
                }
                replay.Add(line);
                lastSeq = line.Seq;
            }
            stream.Seek(0, SeekOrigin.End);
            var journal = new JsonlJournal<TOp>(journalPath, snapshotPath, stream, writeThrough?.Invoke(stream) ?? stream, lineType, lastSeq, lines.Count);
            return (journal, new JournalDelta<TState, TOp>(snapshot, replay, lastSeq));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Append <paramref name="op"/> as the next sequence and flush it to disk.
    /// </summary>
    /// <remarks>
    /// A write that fails part-way is truncated back to the length before the append, so a
    /// partial line never stays in the middle of the journal (the next open would reject it
    /// as corruption and the registry could not be opened). If that truncation fails too,
    /// the writer is faulted: every later append throws, and reopening the journal drops
    /// the torn final line.
    /// </remarks>
    /// <returns>The sequence assigned to the operation.</returns>
    /// <exception cref="IOException">The append failed (nothing was recorded), or the writer is faulted.</exception>
    public long Append(TOp op)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_faulted)
            {
                throw new IOException($"The journal writer of '{JournalPath}' is faulted after a failed append; reopen the journal to recover.");
            }
            var seq = _lastSeq + 1;
            var json = JsonSerializer.SerializeToUtf8Bytes(new JournalLine<TOp>(seq, op), _lineType);
            var buffer = new byte[json.Length + 1];
            json.CopyTo(buffer, 0);
            buffer[^1] = (byte)'\n';
            var lengthBefore = _stream.Length;
            try
            {
                _writer.Write(buffer);
                FlushToDisk();
            }
            catch (IOException)
            {
                TruncateOrFault(lengthBefore);
                throw;
            }
            _lastSeq = seq;
            _linesSinceCompact++;
            return seq;
        }
    }

    /// <summary>
    /// Write <paramref name="state"/> as the snapshot at <see cref="LastSeq"/>, then truncate
    /// the journal. The caller passes the state that includes every appended operation.
    /// </summary>
    public void Compact<TState>(TState state, JsonTypeInfo<JournalSnapshot<TState>> snapshotType)
    {
        ArgumentNullException.ThrowIfNull(snapshotType);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var tmp = SnapshotPath + ".tmp";
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new JournalSnapshot<TState>(_lastSeq, state), snapshotType);
                file.Flush(flushToDisk: true);
            }
            MoveWithRetry(tmp, SnapshotPath);

            // Only now is it safe to drop the journal: the snapshot holds every line.
            _stream.SetLength(0);
            _stream.Flush(flushToDisk: true);
            _linesSinceCompact = 0;
        }
    }

    /// <summary>
    /// Lock-free read for a reader that has applied operations up to <paramref name="afterSeq"/>.
    /// </summary>
    /// <param name="journalPath">The journal file.</param>
    /// <param name="snapshotPath">The snapshot file.</param>
    /// <param name="lineType">Source-generated metadata for a journal line.</param>
    /// <param name="snapshotType">Source-generated metadata for the snapshot.</param>
    /// <param name="empty">The state when there is no snapshot.</param>
    /// <param name="afterSeq">The reader's last applied sequence; ignored when <paramref name="fullReload"/>.</param>
    /// <param name="fullReload">True to rebuild from the snapshot (first read, or the snapshot changed).</param>
    /// <returns>
    /// Either the operations after <paramref name="afterSeq"/> (no gap), or a snapshot plus the
    /// operations after it. When the journal was compacted past <paramref name="afterSeq"/>, a
    /// snapshot is returned even if <paramref name="fullReload"/> is false.
    /// </returns>
    internal static JournalDelta<TState, TOp> ReadSinceCore<TState>(
        string journalPath,
        string snapshotPath,
        JsonTypeInfo<JournalLine<TOp>> lineType,
        JsonTypeInfo<JournalSnapshot<TState>> snapshotType,
        Func<TState> empty,
        long afterSeq,
        bool fullReload)
    {
        ArgumentNullException.ThrowIfNull(lineType);
        ArgumentNullException.ThrowIfNull(empty);
        ArgumentNullException.ThrowIfNull(snapshotType);

        if (!fullReload)
        {
            var lines = ReadCompleteLines(journalPath, lineType);
            var after = lines.Where(l => l.Seq > afterSeq).ToList();
            if (after.Count == 0 || after[0].Seq == afterSeq + 1)
            {
                if (IsContiguous(after, afterSeq))
                {
                    return new JournalDelta<TState, TOp>(null, after, after.Count == 0 ? afterSeq : after[^1].Seq);
                }
            }
            // A gap: the writer compacted the journal past us. Fall through to a full read.
        }

        for (var attempt = 0; attempt < MaxReadAttempts; attempt++)
        {
            var snapshot = ReadSnapshot(snapshotPath, snapshotType);
            var lines = ReadCompleteLines(journalPath, lineType);
            var from = snapshot?.LastSeq ?? 0;
            var after = lines.Where(l => l.Seq > from).ToList();
            if (IsContiguous(after, from))
            {
                return new JournalDelta<TState, TOp>(
                    snapshot ?? new JournalSnapshot<TState>(0, empty()),
                    after,
                    after.Count == 0 ? from : after[^1].Seq);
            }
            // The writer compacted between our two reads; read both again.
            Thread.Sleep(10 * (attempt + 1));
        }
        throw new IOException($"Journal '{journalPath}' kept changing during {MaxReadAttempts} read attempts.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _stream.Dispose();
        }
    }

    private void TruncateOrFault(long length)
    {
        try
        {
            _writer.SetLength(length);
            _writer.Seek(0, SeekOrigin.End);
            FlushToDisk();
        }
        catch (IOException)
        {
            _faulted = true;
        }
    }

    private void FlushToDisk()
    {
        if (ReferenceEquals(_writer, _stream))
        {
            _stream.Flush(flushToDisk: true);
        }
        else
        {
            _writer.Flush();
        }
    }

    private static bool IsContiguous(List<JournalLine<TOp>> lines, long from)
    {
        var expected = from + 1;
        foreach (var line in lines)
        {
            if (line.Seq != expected)
            {
                return false;
            }
            expected++;
        }
        return true;
    }

    private static JournalSnapshot<TState>? ReadSnapshot<TState>(string path, JsonTypeInfo<JournalSnapshot<TState>> type)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize(file, type)
                    ?? throw new InvalidDataException($"Snapshot '{path}' is empty.");
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;   // no snapshot yet, or no folder yet (a reader never creates one)
            }
            catch (IOException) when (attempt < MaxReadAttempts)
            {
                Thread.Sleep(10 * (attempt + 1));   // the writer is renaming the snapshot
            }
        }
    }

    private static List<JournalLine<TOp>> ReadCompleteLines(string path, JsonTypeInfo<JournalLine<TOp>> type)
    {
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            file.CopyTo(copy);
            bytes = copy.ToArray();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];   // no journal yet, or no folder yet (a reader never creates one)
        }
        return ParseLines(bytes, type, path, strict: false).Lines;
    }

    /// <summary>
    /// Split into complete lines. The last segment counts as torn when it has no newline or
    /// does not parse. <paramref name="strict"/> rejects a corrupt line before the last one;
    /// a reader is lenient and stops at the first line it cannot parse (a write in progress).
    /// </summary>
    private static (List<JournalLine<TOp>> Lines, int GoodLength, bool Torn) ParseLines(
        byte[] bytes, JsonTypeInfo<JournalLine<TOp>> type, string path, bool strict)
    {
        var lines = new List<JournalLine<TOp>>();
        var start = 0;
        while (start < bytes.Length)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n', start);
            if (newline < 0)
            {
                return (lines, start, true);   // no terminator: torn
            }
            var isLast = newline == bytes.Length - 1;
            var segment = new ReadOnlySpan<byte>(bytes, start, newline - start);
            if (segment.Trim((byte)'\r').IsEmpty)
            {
                start = newline + 1;
                continue;
            }
            JournalLine<TOp>? line;
            try
            {
                line = JsonSerializer.Deserialize(segment, type);
            }
            catch (JsonException ex)
            {
                if (isLast || !strict)
                {
                    return (lines, start, true);
                }
                throw new InvalidDataException(
                    $"Journal '{path}' has a corrupt line at byte {start}: {Encoding.UTF8.GetString(segment)[..Math.Min(80, segment.Length)]}", ex);
            }
            if (line is null)
            {
                throw new InvalidDataException($"Journal '{path}' has a null line at byte {start}.");
            }
            lines.Add(line);
            start = newline + 1;
        }
        return (lines, start, false);
    }

    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < MaxReadAttempts)
            {
                Thread.Sleep(10 * (attempt + 1));   // a reader has the snapshot open without delete sharing
            }
        }
    }
}

/// <summary>Opens and reads <see cref="JsonlJournal{TOp}"/> files.</summary>
public static class JsonlJournal
{
    /// <summary>
    /// Open the journal for writing and recover it: load the snapshot, cut a torn final line
    /// (logged as a warning), and return the journal lines with a sequence above the
    /// snapshot's. The caller must already hold the single-writer lock.
    /// </summary>
    /// <typeparam name="TOp">The operation type.</typeparam>
    /// <typeparam name="TState">The snapshot state type.</typeparam>
    /// <param name="journalPath">The journal file; created when missing.</param>
    /// <param name="snapshotPath">The snapshot file; may be missing.</param>
    /// <param name="lineType">Source-generated metadata for a journal line.</param>
    /// <param name="snapshotType">Source-generated metadata for the snapshot.</param>
    /// <param name="logger">Receives the torn-line warning.</param>
    /// <returns>
    /// The open journal, and the state to rebuild: <see cref="JournalDelta{TState, TOp}.Snapshot"/>
    /// (<see langword="null"/> when there is none) then <see cref="JournalDelta{TState, TOp}.Ops"/>,
    /// each to be applied exactly once.
    /// </returns>
    /// <exception cref="InvalidDataException">A line other than the last is corrupt, or a sequence is missing.</exception>
    public static (JsonlJournal<TOp> Journal, JournalDelta<TState, TOp> Replay) OpenWriter<TOp, TState>(
        string journalPath,
        string snapshotPath,
        JsonTypeInfo<JournalLine<TOp>> lineType,
        JsonTypeInfo<JournalSnapshot<TState>> snapshotType,
        ILogger? logger = null) =>
        JsonlJournal<TOp>.OpenWriterCore(journalPath, snapshotPath, lineType, snapshotType, logger);

    /// <summary>
    /// Lock-free read for a reader that has applied operations up to <paramref name="afterSeq"/>.
    /// </summary>
    /// <typeparam name="TOp">The operation type.</typeparam>
    /// <typeparam name="TState">The snapshot state type.</typeparam>
    /// <param name="journalPath">The journal file.</param>
    /// <param name="snapshotPath">The snapshot file.</param>
    /// <param name="lineType">Source-generated metadata for a journal line.</param>
    /// <param name="snapshotType">Source-generated metadata for the snapshot.</param>
    /// <param name="empty">The state when there is no snapshot.</param>
    /// <param name="afterSeq">The reader's last applied sequence; ignored when <paramref name="fullReload"/>.</param>
    /// <param name="fullReload">True to rebuild from the snapshot (first read, or the snapshot changed).</param>
    /// <returns>
    /// Either the operations after <paramref name="afterSeq"/> (no gap), or a snapshot plus the
    /// operations after it. When the journal was compacted past <paramref name="afterSeq"/>, a
    /// snapshot is returned even if <paramref name="fullReload"/> is false.
    /// </returns>
    public static JournalDelta<TState, TOp> ReadSince<TOp, TState>(
        string journalPath,
        string snapshotPath,
        JsonTypeInfo<JournalLine<TOp>> lineType,
        JsonTypeInfo<JournalSnapshot<TState>> snapshotType,
        Func<TState> empty,
        long afterSeq,
        bool fullReload) =>
        JsonlJournal<TOp>.ReadSinceCore(journalPath, snapshotPath, lineType, snapshotType, empty, afterSeq, fullReload);
}

internal static partial class JournalLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
        Message = "Journal {Path} ended with a torn line ({Bytes} bytes, a crash during an append); the line was dropped.")]
    public static partial void TornLine(ILogger logger, string path, int bytes);
}
