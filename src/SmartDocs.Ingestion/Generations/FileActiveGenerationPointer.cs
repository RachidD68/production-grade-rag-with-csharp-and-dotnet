using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SmartDocs.Core.Generations;

namespace SmartDocs.Ingestion.Generations;

/// <summary>
/// Reference: the active-generation pointer as <c>{directory}/pointer.json</c> with a
/// counter revision (<c>"1"</c>, <c>"2"</c>, ...). Readers open the file without a lock;
/// a swap takes <c>{directory}/pointer.lock</c> for the duration of the
/// read-compare-write, so it is a true compare-and-swap across processes.
/// </summary>
/// <remarks>
/// The new value is written to <c>pointer.json.tmp</c>, flushed to disk and moved over
/// <c>pointer.json</c>, so a reader sees the old pointer or the new one, never a mix.
/// </remarks>
public sealed class FileActiveGenerationPointer : IActiveGenerationPointer
{
    private const int ReadAttempts = 5;

    private readonly string _pointerPath;
    private readonly string _lockPath;
    private readonly TimeSpan _lockTimeout;

    /// <summary>Create a pointer over <c>{directory}/pointer.json</c>.</summary>
    /// <param name="directory">The folder; created when missing.</param>
    /// <param name="lockTimeout">How long a swap waits for another swap to finish (5 s by default).</param>
    public FileActiveGenerationPointer(string directory, TimeSpan? lockTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);
        _pointerPath = Path.Combine(directory, "pointer.json");
        _lockPath = Path.Combine(directory, "pointer.lock");
        _lockTimeout = lockTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <inheritdoc />
    public string Kind => "file";

    /// <inheritdoc />
    public async ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return ToActive(await ReadFileAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (IOException) when (attempt < ReadAttempts)
            {
                // A swap is replacing the file right now; the next read sees the new one.
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryCompareAndSwapAsync(ActiveGeneration? expected, IndexGeneration next, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        await using var held = await AcquireLockAsync(cancellationToken).ConfigureAwait(false);

        var current = await ReadFileAsync(cancellationToken).ConfigureAwait(false);
        if (ToActive(current) != expected)
        {
            return false;
        }

        var replacement = new PointerFile(next.Id, next.PhysicalIndexName, (current?.Revision ?? 0) + 1);
        var temporary = _pointerPath + ".tmp";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, replacement, GenerationJsonContext.Default.PointerFile, cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _pointerPath, overwrite: true);
        return true;
    }

    private async Task<PointerFile?> ReadFileAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_pointerPath))
        {
            return null;
        }
        try
        {
            await using var stream = new FileStream(_pointerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync(stream, GenerationJsonContext.Default.PointerFile, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private async Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (clock.Elapsed < _lockTimeout)
            {
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new IOException(
                    $"Timed out after {_lockTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s waiting for '{_lockPath}': another swap holds it.", ex);
            }
        }
    }

    private static ActiveGeneration? ToActive(PointerFile? file) =>
        file is null
            ? null
            : new ActiveGeneration(file.GenerationId, file.PhysicalIndexName, file.Revision.ToString(CultureInfo.InvariantCulture));
}
