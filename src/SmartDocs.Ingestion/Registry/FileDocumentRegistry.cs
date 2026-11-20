using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Persistence;

namespace SmartDocs.Ingestion.Registry;

/// <summary>
/// The durable document registry: a dependency-free file journal (JSON Lines, fsync per
/// write, snapshot plus atomic rename) in one directory. This is the <b>writer</b>; it
/// holds <c>registry.lock</c> for its lifetime, so a second writer on the same directory
/// fails fast. Any number of <see cref="FileDocumentRegistryReader"/>s can read the same
/// directory at the same time, from this or other processes.
/// </summary>
/// <remarks>
/// <para>
/// Files: <c>journal.jsonl</c> (one line per write), <c>snapshot.json</c> (every record at a
/// sequence) and <c>registry.lock</c>. Every write is a compare-and-swap on
/// <see cref="DocumentRecord.Revision"/> with the same rules as
/// <see cref="InMemoryDocumentRegistry"/>; the new record is journaled and flushed to disk
/// before the write returns, so a write that returned survives a crash.
/// </para>
/// <para>
/// Opening replays the snapshot and the journal lines past it (each exactly once, also after
/// a crash between the snapshot rename and the journal truncate), then compacts. The journal
/// is compacted again every <see cref="CompactEvery"/> writes.
/// </para>
/// </remarks>
public sealed class FileDocumentRegistry : IDocumentRegistry, IAsyncDisposable
{
    /// <summary>The journal file name inside the registry directory.</summary>
    public const string JournalFileName = "journal.jsonl";

    /// <summary>The snapshot file name inside the registry directory.</summary>
    public const string SnapshotFileName = "snapshot.json";

    /// <summary>The single-writer lock file name inside the registry directory.</summary>
    public const string LockFileName = "registry.lock";

    /// <summary>Writes between two compactions.</summary>
    public const int CompactEvery = 1024;

    private readonly FileStream _lockFile;
    private readonly JsonlJournal<RegistryOp> _journal;
    private readonly DocumentRegistryState _state;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private bool _disposed;

    private FileDocumentRegistry(string directory, FileStream lockFile, JsonlJournal<RegistryOp> journal, DocumentRegistryState state, TimeProvider time)
    {
        Directory = directory;
        _lockFile = lockFile;
        _journal = journal;
        _state = state;
        _time = time;
    }

    /// <summary>The registry directory.</summary>
    public string Directory { get; }

    /// <inheritdoc />
    public RegistryDurability Durability => RegistryDurability.Durable;

    /// <summary>
    /// Open (or create) the registry in <paramref name="directory"/> as its single writer.
    /// </summary>
    /// <param name="directory">The registry directory; created when missing.</param>
    /// <param name="time">Clock for the state-change stamps; the system clock by default.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <exception cref="IOException">Another writer holds the directory.</exception>
    public static Task<FileDocumentRegistry> OpenWriterAsync(
        string directory,
        TimeProvider? time = null,
        CancellationToken cancellationToken = default) =>
        OpenWriterAsync(directory, NullLogger.Instance, time, cancellationToken);

    /// <summary>
    /// Open (or create) the registry in <paramref name="directory"/> as its single writer, with
    /// a logger for the recovery warnings.
    /// </summary>
    /// <param name="directory">The registry directory; created when missing.</param>
    /// <param name="logger">Receives the torn-line warning when the last write was cut by a crash.</param>
    /// <param name="time">Clock for the state-change stamps; the system clock by default.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <exception cref="IOException">Another writer holds the directory.</exception>
    public static Task<FileDocumentRegistry> OpenWriterAsync(
        string directory,
        ILogger logger,
        TimeProvider? time = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellationToken.ThrowIfCancellationRequested();
        var full = Path.GetFullPath(directory);
        System.IO.Directory.CreateDirectory(full);

        var lockFile = AcquireWriterLock(full);
        try
        {
            var (journal, replay) = JsonlJournal.OpenWriter(
                Path.Combine(full, JournalFileName),
                Path.Combine(full, SnapshotFileName),
                RegistryJsonContext.Default.JournalLineRegistryOp,
                RegistryJsonContext.Default.JournalSnapshotRegistrySnapshotState,
                logger);
            var registryState = DocumentRegistryState.From(replay.Snapshot?.State);
            foreach (var line in replay.Ops)
            {
                registryState.Put(line.Op.Record);
            }

            var registry = new FileDocumentRegistry(full, lockFile, journal, registryState, time ?? TimeProvider.System);
            if (journal.LinesSinceCompact > 0)
            {
                journal.Compact(registryState.ToSnapshot(), RegistryJsonContext.Default.JournalSnapshotRegistrySnapshotState);
            }
            return Task.FromResult(registry);
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public Task<DocumentRecord?> GetAsync(DocumentKey key, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_state.Get(key));
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<DocumentKey, string?>> GetPublishedVersionsAsync(
        IReadOnlyCollection<DocumentKey> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyDictionary<DocumentKey, string?>>(_state.PublishedVersions(keys));
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<StorageKey, string?>> GetOwnersAsync(
        string indexGeneration,
        IReadOnlyCollection<StorageKey> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(indexGeneration);
        ArgumentNullException.ThrowIfNull(keys);
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyDictionary<StorageKey, string?>>(_state.Owners(indexGeneration, keys));
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DocumentRecord> ListAsync(
        string indexGeneration,
        string? tenantId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(indexGeneration);
        DocumentRecord[] snapshot;
        lock (_lock)
        {
            snapshot = _state.List(indexGeneration, tenantId);
        }
        foreach (var record in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<RegistryWriteResult> RecordPreparedAsync(
        DocumentKey key,
        RevisionEntry prepared,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write("prepared", key, expectedRevision, allowCreate: true, DocumentRegistryState.Prepared(key, prepared));

    /// <inheritdoc />
    public Task<RegistryWriteResult> RecordRechunkedAsync(
        DocumentKey key,
        RevisionEntry prepared,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write("rechunked", key, expectedRevision, allowCreate: false, DocumentRegistryState.Rechunked(key, prepared));

    /// <inheritdoc />
    public Task<RegistryWriteResult> AcknowledgeSequenceAsync(
        DocumentKey key,
        long sourceSequence,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write("acknowledged", key, expectedRevision, allowCreate: true, DocumentRegistryState.Acknowledged(sourceSequence));

    /// <inheritdoc />
    public Task<RegistryWriteResult> SetStateAsync(
        DocumentKey key,
        string version,
        PublicationState state,
        long expectedRevision,
        string? reason = null,
        CancellationToken cancellationToken = default) =>
        Write("state", key, expectedRevision, allowCreate: false, DocumentRegistryState.StateSet(version, state, reason));

    /// <inheritdoc />
    public Task<RegistryWriteResult> PublishAsync(
        DocumentKey key,
        string version,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write("published", key, expectedRevision, allowCreate: false, DocumentRegistryState.Published(version));

    /// <inheritdoc />
    public Task<RegistryWriteResult> TombstoneAsync(
        DocumentKey key,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write("tombstoned", key, expectedRevision, allowCreate: false, DocumentRegistryState.Tombstoned);

    /// <summary>Release the writer lock. Every completed write is already on disk.</summary>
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

    private Task<RegistryWriteResult> Write(
        string op,
        DocumentKey key,
        long expectedRevision,
        bool allowCreate,
        Func<DocumentRecord, DateTimeOffset, (DocumentRecord?, string?)> apply)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var (result, next) = _state.Write(key, expectedRevision, allowCreate, _time.GetUtcNow(), apply);
            if (next is null)
            {
                return Task.FromResult(result);
            }

            // Journal first: memory changes only once the write is durable.
            _journal.Append(new RegistryOp(op, next));
            _state.Put(next);
            if (_journal.LinesSinceCompact >= CompactEvery)
            {
                _journal.Compact(_state.ToSnapshot(), RegistryJsonContext.Default.JournalSnapshotRegistrySnapshotState);
            }
            return Task.FromResult(result);
        }
    }

    internal static FileStream AcquireWriterLock(string directory)
    {
        var path = Path.Combine(directory, LockFileName);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException(
                $"The document registry in '{directory}' is already open by another writer ('{LockFileName}' is locked). " +
                "Only one process may write a registry; open a FileDocumentRegistryReader to read it.",
                ex);
        }
    }
}
