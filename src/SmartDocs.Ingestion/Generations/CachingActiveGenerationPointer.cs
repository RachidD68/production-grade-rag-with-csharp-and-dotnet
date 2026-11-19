using SmartDocs.Core.Generations;

namespace SmartDocs.Ingestion.Generations;

/// <summary>
/// Reference: caches <see cref="ReadAsync"/> for at most a TTL (one second by default).
/// A swap always passes through to the inner pointer and refreshes the cache, whether
/// it won or lost.
/// </summary>
/// <remarks>
/// The cost is stated, not hidden: for up to one TTL after another process publishes,
/// a request may still be pinned to the previous generation. That generation stays
/// queryable for the whole retention period, so the request completes on a consistent
/// index; it just does not see the new one yet.
/// </remarks>
public sealed class CachingActiveGenerationPointer : IActiveGenerationPointer
{
    /// <summary>The TTL used when none is given: one second.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(1);

    private readonly IActiveGenerationPointer _inner;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private ActiveGeneration? _cached;
    private DateTimeOffset? _cachedAt;

    /// <summary>Create the cache.</summary>
    /// <param name="inner">The pointer that holds the truth.</param>
    /// <param name="ttl">How long a read may be served from the cache; <see cref="DefaultTtl"/> by default, zero disables caching.</param>
    /// <param name="time">The clock; the system clock by default.</param>
    public CachingActiveGenerationPointer(IActiveGenerationPointer inner, TimeSpan? ttl = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        var effective = ttl ?? DefaultTtl;
        ArgumentOutOfRangeException.ThrowIfLessThan(effective, TimeSpan.Zero, nameof(ttl));
        _inner = inner;
        _ttl = effective;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string Kind => _inner.Kind;

    /// <inheritdoc />
    public async ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_cachedAt is { } at && _time.GetUtcNow() - at < _ttl)
            {
                return _cached;
            }
        }
        return await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryCompareAndSwapAsync(ActiveGeneration? expected, IndexGeneration next, CancellationToken cancellationToken = default)
    {
        var swapped = await _inner.TryCompareAndSwapAsync(expected, next, cancellationToken).ConfigureAwait(false);
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return swapped;
    }

    private async ValueTask<ActiveGeneration?> RefreshAsync(CancellationToken cancellationToken)
    {
        var value = await _inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            _cached = value;
            _cachedAt = _time.GetUtcNow();
        }
        return value;
    }
}
