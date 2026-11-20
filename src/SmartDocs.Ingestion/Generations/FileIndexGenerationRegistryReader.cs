using System.Runtime.CompilerServices;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Persistence;

namespace SmartDocs.Ingestion.Generations;

/// <summary>
/// Reference: the lock-free reader of a <see cref="FileIndexGenerationRegistry"/> folder.
/// It takes no lock, so the API and the MCP hosts can resolve a pinned generation while
/// the reindex job (the single writer) appends to the same folder.
/// </summary>
/// <remarks>
/// <para>
/// Every read applies the journal lines past the reader's own last sequence (a full reload
/// when the writer compacted into a new snapshot), so a read never misses a transition the
/// writer had flushed before the read began. Generations change a few times a day and the
/// readers cache the store they open per generation id, so re-reading on each call costs
/// one small file read and keeps the reader free of timers and watchers.
/// </para>
/// <para>
/// <see cref="CreateAsync"/> and <see cref="TransitionAsync"/> throw
/// <see cref="NotSupportedException"/>: only the writer changes generations.
/// </para>
/// </remarks>
public sealed class FileIndexGenerationRegistryReader : IIndexGenerationRegistry
{
    private const string FileName = "generations";

    private readonly string _journalPath;
    private readonly string _snapshotPath;
    private readonly Lock _lock = new();
    private List<IndexGeneration> _generations = [];
    private long _lastSeq;
    private (DateTime WriteUtc, long Length) _snapshotStamp;
    private bool _loaded;

    private FileIndexGenerationRegistryReader(string directory)
    {
        Directory = directory;
        _journalPath = Path.Combine(directory, FileName + ".journal.jsonl");
        _snapshotPath = Path.Combine(directory, FileName + ".snapshot.json");
    }

    /// <summary>The registry folder.</summary>
    public string Directory { get; }

    /// <inheritdoc />
    public RegistryDurability Durability => RegistryDurability.Durable;

    /// <summary>
    /// Open a reader over <paramref name="directory"/>. The folder may be empty or missing (no
    /// writer has run yet); the reader then sees no generation until one does. Opening never
    /// creates the folder or any file, so a read-only host can open it.
    /// </summary>
    /// <param name="directory">The registry folder the reindex job writes.</param>
    public static FileIndexGenerationRegistryReader Open(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var full = Path.GetFullPath(directory);
        var reader = new FileIndexGenerationRegistryReader(full);
        lock (reader._lock)
        {
            reader.Refresh();
        }
        return reader;
    }

    /// <inheritdoc />
    public Task<IndexGeneration?> GetAsync(string generationId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            Refresh();
            return Task.FromResult(_generations.Find(g => string.Equals(g.Id, generationId, StringComparison.Ordinal)));
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<IndexGeneration> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IndexGeneration[] snapshot;
        lock (_lock)
        {
            Refresh();
            snapshot = [.. _generations];
        }
        foreach (var generation in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return generation;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always: the reader never writes.</exception>
    public Task<IndexGeneration> CreateAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default) =>
        throw ReadOnly();

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always: the reader never writes.</exception>
    public Task<IndexGeneration> TransitionAsync(
        string generationId,
        IndexGenerationState to,
        long expectedRevision,
        string reason,
        GenerationValidationReport? validation = null,
        long? erasureWatermark = null,
        CancellationToken cancellationToken = default) =>
        throw ReadOnly();

    private void Refresh()
    {
        var stamp = SnapshotStamp();
        var delta = JsonlJournal.ReadSince(
            _journalPath,
            _snapshotPath,
            GenerationJsonContext.Default.JournalLineIndexGeneration,
            GenerationJsonContext.Default.JournalSnapshotIndexGenerationArray,
            () => [],
            _lastSeq,
            fullReload: !_loaded || stamp != _snapshotStamp);
        if (delta.Snapshot is not null)
        {
            _generations = [.. delta.Snapshot.State];
            _snapshotStamp = stamp;
        }
        foreach (var line in delta.Ops)
        {
            var index = _generations.FindIndex(g => string.Equals(g.Id, line.Op.Id, StringComparison.Ordinal));
            if (index < 0)
            {
                _generations.Add(line.Op);
            }
            else
            {
                _generations[index] = line.Op;
            }
        }
        _lastSeq = delta.LastSeq;
        _loaded = true;
    }

    private (DateTime, long) SnapshotStamp()
    {
        var info = new FileInfo(_snapshotPath);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (default, 0);
    }

    private static NotSupportedException ReadOnly() =>
        new("FileIndexGenerationRegistryReader is read-only: the reindex job is the single writer (FileIndexGenerationRegistry).");
}
