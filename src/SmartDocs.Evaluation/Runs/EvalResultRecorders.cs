using System.Text;
using System.Text.Json;

namespace SmartDocs.Evaluation.Runs;

/// <summary>
/// Receives a run as it happens: its identity first, then one record per case,
/// then completion, which returns the whole <see cref="EvalRunRecord"/>.
/// </summary>
public interface IEvalResultRecorder : IAsyncDisposable
{
    /// <summary>Start the run. Called once, before any case.</summary>
    ValueTask BeginAsync(EvalRunIdentity identity, CancellationToken cancellationToken = default);

    /// <summary>Record one finished case.</summary>
    ValueTask RecordAsync(EvalCaseRecord record, CancellationToken cancellationToken = default);

    /// <summary>Finish the run and return it. No case can be recorded afterwards.</summary>
    ValueTask<EvalRunRecord> CompleteAsync(CancellationToken cancellationToken = default);
}

/// <summary>Keeps the run in memory (reference).</summary>
public sealed class InMemoryEvalResultRecorder : IEvalResultRecorder
{
    private readonly RecorderState _state = new();

    /// <inheritdoc />
    public ValueTask BeginAsync(EvalRunIdentity identity, CancellationToken cancellationToken = default)
    {
        _state.Begin(identity);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask RecordAsync(EvalCaseRecord record, CancellationToken cancellationToken = default)
    {
        _state.Add(record);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<EvalRunRecord> CompleteAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_state.Complete());

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Writes the run as JSON Lines while it happens: line 1 is
/// <c>{ "schemaVersion": 4, "identity": { ... } }</c>, then one case per line,
/// each flushed as soon as it is recorded, every line ending in LF. A run cut
/// short leaves a readable prefix, and <see cref="JsonlEvalRunReader"/> refuses a
/// torn last line instead of reading half a case.
/// </summary>
/// <param name="path">The <c>.jsonl</c> file to create (replaced if it exists).</param>
public sealed class JsonlEvalResultRecorder(string path) : IEvalResultRecorder
{
    private readonly RecorderState _state = new();
    private StreamWriter? _writer;

    /// <inheritdoc />
    public async ValueTask BeginAsync(EvalRunIdentity identity, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _state.Begin(identity);
        _writer = new StreamWriter(
            new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        { NewLine = "\n" };
        await WriteLineAsync(
            JsonSerializer.Serialize(new EvalRunHeader(EvalRunRecord.CurrentSchemaVersion, identity),
                EvalRunSerialization.TypeInfo<EvalRunHeader>(EvalRunSerialization.Compact)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RecordAsync(EvalCaseRecord record, CancellationToken cancellationToken = default)
    {
        _state.Add(record);
        await WriteLineAsync(
            JsonSerializer.Serialize(record, EvalRunSerialization.TypeInfo<EvalCaseRecord>(EvalRunSerialization.Compact)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<EvalRunRecord> CompleteAsync(CancellationToken cancellationToken = default)
    {
        var run = _state.Complete();
        await DisposeAsync().ConfigureAwait(false);
        return run;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_writer is not null)
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
            _writer = null;
        }
    }

    private async Task WriteLineAsync(string json, CancellationToken cancellationToken)
    {
        var writer = _writer ?? throw new InvalidOperationException("The recorder was not begun.");
        await writer.WriteAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.WriteAsync("\n".AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Reads a run written by <see cref="JsonlEvalResultRecorder"/> (reference).</summary>
public static class JsonlEvalRunReader
{
    /// <summary>Read <paramref name="path"/> back into an <see cref="EvalRunRecord"/>.</summary>
    /// <exception cref="InvalidDataException">
    /// The header is missing or of another schema version, a line is not a complete
    /// case, or the last line has no terminating newline (a torn write).
    /// </exception>
    public static async Task<EvalRunRecord> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var text = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        if (text.Length == 0)
        {
            throw new InvalidDataException($"{path} is empty: no run header.");
        }
        if (!text.EndsWith('\n'))
        {
            throw new InvalidDataException(
                $"{path}: the last line has no terminating newline; the run was torn mid-write and is refused.");
        }
        var lines = text[..^1].Split('\n');

        EvalRunSerialization.RequireCurrentSchema(lines[0], $"run header of {path}");
        EvalRunHeader? header;
        try
        {
            header = JsonSerializer.Deserialize(lines[0], EvalRunSerialization.TypeInfo<EvalRunHeader>(EvalRunSerialization.Compact));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path}:1: not a run header: {ex.Message}", ex);
        }
        if (header?.Identity is null)
        {
            throw new InvalidDataException($"{path}:1: the run header has no identity.");
        }

        var cases = new List<EvalCaseRecord>(lines.Length - 1);
        for (int i = 1; i < lines.Length; i++)
        {
            EvalCaseRecord? record = null;
            try
            {
                record = JsonSerializer.Deserialize(lines[i], EvalRunSerialization.TypeInfo<EvalCaseRecord>(EvalRunSerialization.Compact));
            }
            catch (JsonException)
            {
                // Reported below with the line number.
            }
            if (record is null || record.CaseId is null)
            {
                throw new InvalidDataException($"{path}:{i + 1}: the line is not a complete case; the run is torn and is refused.");
            }
            cases.Add(record);
        }
        return new EvalRunRecord(header.SchemaVersion, header.Identity, cases);
    }
}

/// <summary>The begin → record → complete protocol shared by the recorders.</summary>
internal sealed class RecorderState
{
    private readonly List<EvalCaseRecord> _cases = [];
    private EvalRunIdentity? _identity;
    private bool _completed;

    public void Begin(EvalRunIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (_identity is not null)
        {
            throw new InvalidOperationException("The run was already begun.");
        }
        _identity = identity;
    }

    public void Add(EvalCaseRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        EnsureOpen();
        _cases.Add(record);
    }

    public EvalRunRecord Complete()
    {
        EnsureOpen();
        _completed = true;
        return new EvalRunRecord(EvalRunRecord.CurrentSchemaVersion, _identity!, [.. _cases]);
    }

    private void EnsureOpen()
    {
        if (_identity is null)
        {
            throw new InvalidOperationException("Begin the run before recording a case.");
        }
        if (_completed)
        {
            throw new InvalidOperationException("The run is complete; no case can be recorded.");
        }
    }
}
