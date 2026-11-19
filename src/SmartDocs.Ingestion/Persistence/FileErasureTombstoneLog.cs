using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Registry;

namespace SmartDocs.Ingestion.Persistence;

/// <summary>The snapshot state of a <see cref="FileErasureTombstoneLog"/>.</summary>
internal sealed record TombstoneSnapshotState(IReadOnlyList<ErasureTombstone> Tombstones);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(JournalLine<ErasureTombstone>))]
[JsonSerializable(typeof(JournalSnapshot<TombstoneSnapshotState>))]
internal sealed partial class TombstoneJsonContext : JsonSerializerContext;

/// <summary>
/// Reference (not printed): the durable <see cref="IErasureTombstoneLog"/>, a
/// <see cref="JsonlJournal{TOp}"/> of erasures in one directory
/// (<c>tombstones.jsonl</c>, <c>tombstones.snapshot.json</c>, <c>tombstones.lock</c>).
/// </summary>
/// <remarks>
/// The journal sequence is the tombstone <see cref="ErasureTombstone.Sequence"/>, so a
/// generation's erasure watermark stays meaningful across restarts and compactions.
/// Appending is not idempotent (two appends are two erasures); replay applies each journal
/// line exactly once, also after a crash between the snapshot rename and the journal
/// truncate. One writer per directory, like <see cref="FileDocumentRegistry"/>; the journal is
/// compacted on open and every <see cref="CompactEvery"/> appends. Other processes read
/// without the lock through <see cref="ReadFromDirectoryAsync"/>.
/// </remarks>
public sealed class FileErasureTombstoneLog : IErasureTombstoneLog, IAsyncDisposable
{
    /// <summary>The journal file name.</summary>
    public const string JournalFileName = "tombstones.jsonl";

    /// <summary>The snapshot file name.</summary>
    public const string SnapshotFileName = "tombstones.snapshot.json";

    /// <summary>The single-writer lock file name.</summary>
    public const string LockFileName = "tombstones.lock";

    /// <summary>Appends between two compactions while the writer runs (it also compacts on open).</summary>
    public const int CompactEvery = 1024;

    private readonly FileStream _lockFile;
    private readonly JsonlJournal<ErasureTombstone> _journal;
    private readonly List<ErasureTombstone> _tombstones;
    private readonly Lock _lock = new();
    private bool _disposed;

    private FileErasureTombstoneLog(FileStream lockFile, JsonlJournal<ErasureTombstone> journal, List<ErasureTombstone> tombstones)
    {
        _lockFile = lockFile;
        _journal = journal;
        _tombstones = tombstones;
    }

    /// <summary>Open (or create) the log in <paramref name="directory"/> as its single writer.</summary>
    /// <param name="directory">The log directory; created when missing.</param>
    /// <param name="logger">Receives the torn-line warning.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <exception cref="IOException">Another writer holds the directory.</exception>
    public static Task<FileErasureTombstoneLog> OpenAsync(
        string directory,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellationToken.ThrowIfCancellationRequested();
        var full = Path.GetFullPath(directory);
        Directory.CreateDirectory(full);

        FileStream lockFile;
        try
        {
            lockFile = new FileStream(Path.Combine(full, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException($"The erasure tombstone log in '{full}' is already open by another writer ('{LockFileName}' is locked).", ex);
        }

        try
        {
            var (journal, replay) = JsonlJournal.OpenWriter(
                Path.Combine(full, JournalFileName),
                Path.Combine(full, SnapshotFileName),
                TombstoneJsonContext.Default.JournalLineErasureTombstone,
                TombstoneJsonContext.Default.JournalSnapshotTombstoneSnapshotState,
                logger);
            List<ErasureTombstone> tombstones = [.. replay.Snapshot?.State.Tombstones ?? []];
            tombstones.AddRange(replay.Ops.Select(l => l.Op with { Sequence = l.Seq }));
            if (journal.LinesSinceCompact > 0)
            {
                journal.Compact(new TombstoneSnapshotState(tombstones), TombstoneJsonContext.Default.JournalSnapshotTombstoneSnapshotState);
            }
            return Task.FromResult(new FileErasureTombstoneLog(lockFile, journal, tombstones));
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>The incoming <see cref="ErasureTombstone.Sequence"/> is ignored; the log assigns the next one.</remarks>
    public ValueTask<long> AppendAsync(ErasureTombstone tombstone, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tombstone);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var sequence = _journal.LastSeq + 1;
            var stamped = tombstone with { Sequence = sequence };
            var written = _journal.Append(stamped);
            if (written != sequence)
            {
                throw new InvalidOperationException($"Tombstone journal assigned {written}, expected {sequence}.");
            }
            _tombstones.Add(stamped);
            if (_journal.LinesSinceCompact >= CompactEvery)
            {
                _journal.Compact(new TombstoneSnapshotState([.. _tombstones]), TombstoneJsonContext.Default.JournalSnapshotTombstoneSnapshotState);
            }
            return ValueTask.FromResult(sequence);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ErasureTombstone> ReadSinceAsync(
        long afterSequence,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ErasureTombstone[] snapshot;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            snapshot = [.. _tombstones.Where(t => t.Sequence > afterSequence)];
        }
        foreach (var tombstone in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return tombstone;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Lock-free read of the log in <paramref name="directory"/>, for another process (the
    /// generation lifecycle, the erasure store in the API) while the writer holds
    /// <see cref="LockFileName"/>: every tombstone with a sequence above
    /// <paramref name="afterSequence"/>, in order, as of the moment of the call.
    /// </summary>
    /// <remarks>
    /// Opens the snapshot and the journal with <see cref="FileShare.ReadWrite"/> |
    /// <see cref="FileShare.Delete"/> (<see cref="JsonlJournal.ReadSince{TOp, TState}"/>), so a
    /// compaction running at the same time is tolerated, and an incomplete last line (an append
    /// in flight) is ignored. A missing directory or log reads as empty.
    /// </remarks>
    /// <param name="directory">The log directory.</param>
    /// <param name="afterSequence">Only tombstones with a greater sequence are returned.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    public static async IAsyncEnumerable<ErasureTombstone> ReadFromDirectoryAsync(
        string directory,
        long afterSequence,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var full = Path.GetFullPath(directory);
        ErasureTombstone[] found = [];
        if (Directory.Exists(full))
        {
            var delta = JsonlJournal.ReadSince(
                Path.Combine(full, JournalFileName),
                Path.Combine(full, SnapshotFileName),
                TombstoneJsonContext.Default.JournalLineErasureTombstone,
                TombstoneJsonContext.Default.JournalSnapshotTombstoneSnapshotState,
                () => new TombstoneSnapshotState([]),
                afterSeq: 0,
                fullReload: true);
            found =
            [
                .. (delta.Snapshot?.State.Tombstones ?? [])
                    .Concat(delta.Ops.Select(l => l.Op with { Sequence = l.Seq }))
                    .Where(t => t.Sequence > afterSequence)
                    .OrderBy(t => t.Sequence),
            ];
        }
        foreach (var tombstone in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return tombstone;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Release the writer lock. Every completed append is already on disk.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _disposed = true;
                _journal.Dispose();
                _lockFile.Dispose();
            }
        }
        return ValueTask.CompletedTask;
    }
}
