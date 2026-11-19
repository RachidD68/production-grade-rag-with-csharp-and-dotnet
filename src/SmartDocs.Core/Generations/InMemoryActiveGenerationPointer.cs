using System.Globalization;

namespace SmartDocs.Core.Generations;

/// <summary>
/// Reference, in-memory <see cref="IActiveGenerationPointer"/> with a counter revision.
/// A composition without a generation lifecycle (samples, the offline demo) seeds it
/// with one generation whose physical index is its existing store.
/// </summary>
public sealed class InMemoryActiveGenerationPointer : IActiveGenerationPointer
{
    private readonly Lock _lock = new();
    private ActiveGeneration? _current;
    private long _counter;

    /// <summary>Create a pointer, unset or seeded with <paramref name="initial"/>.</summary>
    public InMemoryActiveGenerationPointer(ActiveGeneration? initial = null)
    {
        _current = initial;
        if (initial is { } seeded && long.TryParse(seeded.Revision, NumberStyles.None, CultureInfo.InvariantCulture, out var counter))
        {
            _counter = counter;
        }
    }

    /// <inheritdoc />
    public string Kind => "in-memory";

    /// <inheritdoc />
    public ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult(_current);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryCompareAndSwapAsync(ActiveGeneration? expected, IndexGeneration next, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (_lock)
        {
            if (_current != expected)
            {
                return ValueTask.FromResult(false);
            }
            _counter++;
            _current = new ActiveGeneration(next.Id, next.PhysicalIndexName, _counter.ToString(CultureInfo.InvariantCulture));
            return ValueTask.FromResult(true);
        }
    }
}
