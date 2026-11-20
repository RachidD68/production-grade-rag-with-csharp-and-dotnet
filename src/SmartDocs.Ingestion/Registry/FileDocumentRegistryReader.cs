using System.Runtime.CompilerServices;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Persistence;

namespace SmartDocs.Ingestion.Registry;

/// <summary>
/// Lock-free reader of a <see cref="FileDocumentRegistry"/> directory. It takes no lock, so
/// the API, the MCP host and the reindex tool can all read while one writer appends.
/// </summary>
/// <remarks>
/// <para>
/// It opens <c>snapshot.json</c> and <c>journal.jsonl</c> with
/// <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/>, applies the journal
/// lines past its own last sequence, and ignores a line the writer has not finished. It
/// reloads when a <see cref="FileSystemWatcher"/> reports a change, or when
/// <c>reloadInterval</c> (default 2 s) has passed since the last reload, whichever comes
/// first; the reload happens lazily, on the next read. A missing directory reads as empty
/// and is never created by the reader; once a writer creates it, the next read starts the
/// watcher and loads what the writer has written.
/// </para>
/// <para>
/// Reads are therefore at most <c>reloadInterval</c> stale. The disclosure guard's
/// unpublished-version check and the collect grace period both tolerate that.
/// </para>
/// </remarks>
public sealed class FileDocumentRegistryReader : IDocumentRegistryReader, IAsyncDisposable
{
    /// <summary>The default reload interval.</summary>
    public static readonly TimeSpan DefaultReloadInterval = TimeSpan.FromSeconds(2);

    private readonly string _journalPath;
    private readonly string _snapshotPath;
    private readonly TimeSpan _reloadInterval;
    private readonly TimeProvider _time;
    private FileSystemWatcher? _watcher;
    private bool _awaitingDirectory;
    private readonly Lock _lock = new();
    private DocumentRegistryState _state = new();
    private long _lastSeq;
    private DateTimeOffset _lastReload;
    private (DateTime WriteUtc, long Length) _snapshotStamp;
    private volatile bool _changed;
    private bool _disposed;

    private FileDocumentRegistryReader(string directory, TimeSpan reloadInterval, TimeProvider time)
    {
        Directory = directory;
        _journalPath = Path.Combine(directory, FileDocumentRegistry.JournalFileName);
        _snapshotPath = Path.Combine(directory, FileDocumentRegistry.SnapshotFileName);
        _reloadInterval = reloadInterval;
        _time = time;
        // The reader never creates the writer's directory. A missing one reads as empty, and
        // the watcher starts on the first read after a writer has created it.
        _awaitingDirectory = !System.IO.Directory.Exists(directory);
        if (!_awaitingDirectory)
        {
            _watcher = StartWatcher(directory);
        }
    }

    /// <summary>The registry directory.</summary>
    public string Directory { get; }

    /// <inheritdoc />
    public RegistryDurability Durability => RegistryDurability.Durable;

    /// <summary>
    /// Open a reader over <paramref name="directory"/>. The directory may be empty or missing
    /// (no writer has run yet); the reader then sees no records until one does. The reader never
    /// creates the directory: only <see cref="FileDocumentRegistry.OpenWriterAsync(string, TimeProvider?, CancellationToken)"/> does.
    /// </summary>
    /// <param name="directory">The registry directory.</param>
    /// <param name="reloadInterval">The maximum staleness of a read; 2 s by default.</param>
    /// <param name="time">The clock that times the reload interval; the system clock by default.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    public static Task<FileDocumentRegistryReader> OpenAsync(
        string directory,
        TimeSpan? reloadInterval = null,
        TimeProvider? time = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var interval = reloadInterval ?? DefaultReloadInterval;
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.Zero, nameof(reloadInterval));
        cancellationToken.ThrowIfCancellationRequested();

        var full = Path.GetFullPath(directory);
        var reader = new FileDocumentRegistryReader(full, interval, time ?? TimeProvider.System);
        lock (reader._lock)
        {
            reader.Reload(full: true);
        }
        return Task.FromResult(reader);
    }

    /// <inheritdoc />
    public Task<DocumentRecord?> GetAsync(DocumentKey key, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            Refresh();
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
            Refresh();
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
            Refresh();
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
            Refresh();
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
    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _disposed = true;
                _watcher?.Dispose();
            }
        }
        return ValueTask.CompletedTask;
    }

    private void OnChanged(object sender, FileSystemEventArgs e) => _changed = true;

    private FileSystemWatcher? StartWatcher(string directory)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directory)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
            };
            watcher.Changed += OnChanged;
            watcher.Created += OnChanged;
            watcher.Renamed += OnChanged;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            // Some file systems (network shares, containers) have no change notifications;
            // the reload interval alone bounds staleness then.
            watcher?.Dispose();
            return null;
        }
    }

    private void Refresh()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_awaitingDirectory && System.IO.Directory.Exists(Directory))
        {
            // A writer created the directory after this reader opened: watch it from now on and
            // read whatever it has written so far.
            _awaitingDirectory = false;
            _watcher = StartWatcher(Directory);
            _changed = true;
        }
        if (_changed || _time.GetUtcNow() - _lastReload >= _reloadInterval)
        {
            Reload(full: SnapshotStamp() != _snapshotStamp);
        }
    }

    private void Reload(bool full)
    {
        _changed = false;
        var stamp = SnapshotStamp();
        var delta = JsonlJournal.ReadSince(
            _journalPath,
            _snapshotPath,
            RegistryJsonContext.Default.JournalLineRegistryOp,
            RegistryJsonContext.Default.JournalSnapshotRegistrySnapshotState,
            () => new RegistrySnapshotState([]),
            _lastSeq,
            full);
        if (delta.Snapshot is not null)
        {
            _state = DocumentRegistryState.From(delta.Snapshot.State);
            _snapshotStamp = stamp;
        }
        foreach (var line in delta.Ops)
        {
            _state.Put(line.Op.Record);
        }
        _lastSeq = delta.LastSeq;
        _lastReload = _time.GetUtcNow();
    }

    private (DateTime, long) SnapshotStamp()
    {
        var info = new FileInfo(_snapshotPath);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (default, 0);
    }
}
