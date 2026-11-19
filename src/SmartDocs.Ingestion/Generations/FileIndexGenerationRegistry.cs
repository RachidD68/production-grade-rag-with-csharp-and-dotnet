using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Persistence;

namespace SmartDocs.Ingestion.Generations;

/// <summary>
/// Reference: the durable <see cref="IIndexGenerationRegistry"/> over a JSON Lines
/// journal in a folder (<c>generations.journal.jsonl</c>, <c>generations.snapshot.json</c>,
/// <c>generations.lock</c>). Same semantics as <see cref="InMemoryIndexGenerationRegistry"/>
/// (ids <c>g-{yyyyMMdd}-{seq:000}</c>, physical names <c>{alias}__{Id}</c>, a
/// compare-and-swap on <see cref="IndexGeneration.Revision"/>), and it survives a restart.
/// </summary>
/// <remarks>
/// Each create or transition appends the whole new <see cref="IndexGeneration"/> as one
/// journal op, flushed to disk before the call returns, so replay is an upsert by id. A
/// snapshot is written every <see cref="SnapshotEvery"/> ops (or on
/// <see cref="CompactAsync"/>), and replay skips every op the snapshot already holds.
/// Only one process may hold the writer; the reindex tool is that process.
/// The journal is the shared <see cref="JsonlJournal{TOp}"/> of the document registry and
/// the erasure log (one implementation: fsync per append, torn-line recovery, a partial
/// append truncated or the writer faulted). A snapshot that fails after an op is durable
/// is logged and retried later; the transition it follows has committed and is reported
/// as such.
/// </remarks>
public sealed class FileIndexGenerationRegistry : IIndexGenerationRegistry, IAsyncDisposable
{
    /// <summary>How many journal ops trigger a snapshot.</summary>
    public const int SnapshotEvery = 256;

    private const string FileName = "generations";

    private readonly FileStream _lockFile;
    private readonly JsonlJournal<IndexGeneration> _journal;
    private readonly ILogger _logger;
    private readonly List<IndexGeneration> _generations;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _alias;
    private readonly TimeProvider _time;
    private int _disposed;
    private int _nextSnapshotAt = SnapshotEvery;

    private FileIndexGenerationRegistry(
        FileStream lockFile,
        JsonlJournal<IndexGeneration> journal,
        List<IndexGeneration> generations,
        string alias,
        TimeProvider time,
        ILogger logger)
    {
        _lockFile = lockFile;
        _journal = journal;
        _logger = logger;
        _generations = generations;
        _alias = alias;
        _time = time;
    }

    /// <summary>
    /// Open the WRITER. It takes <c>{directory}/generations.lock</c> for its lifetime, so a
    /// second writer on the same folder fails fast with an <see cref="IOException"/>.
    /// A torn final journal line (a crash mid-append) is logged and dropped.
    /// </summary>
    /// <param name="directory">The registry folder; created when missing.</param>
    /// <param name="alias">The logical index name the physical names derive from.</param>
    /// <param name="time">Clock for ids and history; the system clock by default.</param>
    /// <param name="logger">Receives the torn-line warning.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    public static Task<FileIndexGenerationRegistry> OpenWriterAsync(
        string directory,
        string alias = "smartdocs",
        TimeProvider? time = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        cancellationToken.ThrowIfCancellationRequested();

        Directory.CreateDirectory(directory);
        var log = logger ?? NullLogger.Instance;
        var lockFile = AcquireWriterLock(directory);
        try
        {
            var (journal, replay) = JsonlJournal.OpenWriter(
                Path.Combine(directory, FileName + ".journal.jsonl"),
                Path.Combine(directory, FileName + ".snapshot.json"),
                GenerationJsonContext.Default.JournalLineIndexGeneration,
                GenerationJsonContext.Default.JournalSnapshotIndexGenerationArray,
                log);

            List<IndexGeneration> generations = [.. replay.Snapshot?.State ?? []];
            foreach (var line in replay.Ops)
            {
                Upsert(generations, line.Op);
            }
            return Task.FromResult(new FileIndexGenerationRegistry(lockFile, journal, generations, alias, time ?? TimeProvider.System, log));
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public RegistryDurability Durability => RegistryDurability.Durable;

    /// <inheritdoc />
    public async Task<IndexGeneration?> GetAsync(string generationId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _generations.Find(g => string.Equals(g.Id, generationId, StringComparison.Ordinal));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<IndexGeneration> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IndexGeneration[] snapshot;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            snapshot = [.. _generations];
        }
        finally
        {
            _gate.Release();
        }
        foreach (var generation in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return generation;
        }
    }

    /// <inheritdoc />
    public async Task<IndexGeneration> CreateAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            var now = _time.GetUtcNow();
            var prefix = "g-" + now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";
            var sequence = _generations.Count(g => g.Id.StartsWith(prefix, StringComparison.Ordinal)) + 1;
            var id = prefix + sequence.ToString("000", CultureInfo.InvariantCulture);
            var generation = new IndexGeneration(id, IndexGenerationState.Discovered, $"{_alias}__{id}", spec, 1, now, []);
            Commit(generation);
            return generation;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IndexGeneration> TransitionAsync(
        string generationId,
        IndexGenerationState to,
        long expectedRevision,
        string reason,
        GenerationValidationReport? validation = null,
        long? erasureWatermark = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(generationId);
        ArgumentNullException.ThrowIfNull(reason);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            var current = _generations.Find(g => string.Equals(g.Id, generationId, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"Generation '{generationId}' is not registered.");
            if (current.Revision != expectedRevision)
            {
                throw new GenerationConcurrencyException(generationId, expectedRevision, current.Revision);
            }
            if (!IndexGenerationTransitions.IsAllowed(current.State, to))
            {
                throw new InvalidGenerationTransitionException(generationId, current.State, to);
            }
            if (erasureWatermark is { } watermark && watermark < current.ErasureWatermark)
            {
                throw new ArgumentOutOfRangeException(nameof(erasureWatermark), watermark,
                    $"The erasure watermark of '{generationId}' only moves forward (it is at {current.ErasureWatermark}).");
            }

            var next = current with
            {
                State = to,
                Revision = current.Revision + 1,
                History = [.. current.History, new GenerationTransition(current.State, to, _time.GetUtcNow(), reason)],
                Validation = validation ?? current.Validation,
                ErasureWatermark = erasureWatermark ?? current.ErasureWatermark,
            };
            Commit(next);
            return next;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Write a snapshot of every generation, then truncate the journal.</summary>
    public async Task CompactAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            _journal.Compact<IndexGeneration[]>([.. _generations], GenerationJsonContext.Default.JournalSnapshotIndexGenerationArray);
            _nextSnapshotAt = SnapshotEvery;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Release the writer lock.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _journal.Dispose();
            _lockFile.Dispose();
        }
        finally
        {
            _gate.Release();
        }
        _gate.Dispose();
    }

    // Durable first, visible second: the op is on disk before the in-memory view changes.
    // The snapshot is housekeeping: once the append is durable the transition HAS committed,
    // so a failed snapshot is logged (and retried SnapshotEvery ops later), never thrown.
    private void Commit(IndexGeneration generation)
    {
        _journal.Append(generation);
        Upsert(_generations, generation);
        if (_journal.LinesSinceCompact < _nextSnapshotAt)
        {
            return;
        }
        try
        {
            _journal.Compact<IndexGeneration[]>([.. _generations], GenerationJsonContext.Default.JournalSnapshotIndexGenerationArray);
            _nextSnapshotAt = SnapshotEvery;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _nextSnapshotAt = _journal.LinesSinceCompact + SnapshotEvery;
            GenerationRegistryLog.SnapshotFailed(_logger, _journal.SnapshotPath, _journal.LinesSinceCompact, ex);
        }
    }

    private static FileStream AcquireWriterLock(string directory)
    {
        var lockPath = Path.Combine(directory, FileName + ".lock");
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException(
                $"Another writer holds '{lockPath}'. Only one process may write the '{FileName}' journal in '{directory}'; readers do not take this lock.",
                ex);
        }
    }

    private static void Upsert(List<IndexGeneration> generations, IndexGeneration generation)
    {
        var index = generations.FindIndex(g => string.Equals(g.Id, generation.Id, StringComparison.Ordinal));
        if (index < 0)
        {
            generations.Add(generation);
        }
        else
        {
            generations[index] = generation;
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(JournalLine<IndexGeneration>))]
[JsonSerializable(typeof(JournalSnapshot<IndexGeneration[]>))]
[JsonSerializable(typeof(PointerFile))]
internal sealed partial class GenerationJsonContext : JsonSerializerContext;

internal static partial class GenerationRegistryLog
{
    [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
        Message = "Generation registry snapshot {SnapshotPath} could not be written ({Lines} journal lines kept); the transition committed and the snapshot is retried later.")]
    public static partial void SnapshotFailed(ILogger logger, string snapshotPath, int lines, Exception exception);
}

/// <summary>The content of <c>pointer.json</c>.</summary>
internal sealed record PointerFile(string GenerationId, string PhysicalIndexName, long Revision);
