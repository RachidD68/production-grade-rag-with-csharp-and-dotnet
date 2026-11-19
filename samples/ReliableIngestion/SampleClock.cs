namespace RagInDotNet.Samples.ReliableIngestion;

/// <summary>
/// A clock the sample moves by hand, so a collect grace period or a generation's
/// retention period passes without waiting. Every registry and the lifecycle read it.
/// </summary>
internal sealed class SampleClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _lock = new();
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        lock (_lock)
        {
            _now += by;
        }
    }
}
