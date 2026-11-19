using System.Runtime.CompilerServices;

namespace SmartDocs.Core.Registry;

/// <summary>
/// One erasure, recorded so it can be re-applied: to a generation built while the
/// erasure ran, and to a retired generation before a rollback publishes it again.
/// </summary>
/// <param name="Sequence">Position in the log, assigned by <see cref="IErasureTombstoneLog.AppendAsync"/>.</param>
/// <param name="ReceiptId">The erasure receipt this tombstone belongs to.</param>
/// <param name="TenantId">The tenant of the erased document.</param>
/// <param name="DocumentId">The erased document.</param>
/// <param name="ChunkIds">The erased chunks; empty means the whole document.</param>
/// <param name="ErasedUtc">When the erasure ran.</param>
public sealed record ErasureTombstone(
    long Sequence,
    string ReceiptId,
    string TenantId,
    string DocumentId,
    IReadOnlyList<string> ChunkIds,
    DateTimeOffset ErasedUtc);

/// <summary>
/// The append-only log of erasures. A generation's <c>ErasureWatermark</c> is the
/// last sequence applied to it; publish and rollback re-apply everything after it.
/// </summary>
public interface IErasureTombstoneLog
{
    /// <summary>Append <paramref name="tombstone"/>; returns the assigned <see cref="ErasureTombstone.Sequence"/>.</summary>
    ValueTask<long> AppendAsync(ErasureTombstone tombstone, CancellationToken cancellationToken = default);

    /// <summary>Every tombstone with a sequence above <paramref name="afterSequence"/>, in order.</summary>
    IAsyncEnumerable<ErasureTombstone> ReadSinceAsync(long afterSequence, CancellationToken cancellationToken = default);
}

/// <summary>Reference, in-memory <see cref="IErasureTombstoneLog"/> (volatile).</summary>
public sealed class InMemoryErasureTombstoneLog : IErasureTombstoneLog
{
    private readonly List<ErasureTombstone> _log = [];
    private readonly Lock _lock = new();

    /// <inheritdoc />
    /// <remarks>The incoming <see cref="ErasureTombstone.Sequence"/> is ignored; the log assigns the next one.</remarks>
    public ValueTask<long> AppendAsync(ErasureTombstone tombstone, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tombstone);
        lock (_lock)
        {
            var sequence = _log.Count + 1L;
            _log.Add(tombstone with { Sequence = sequence });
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
            snapshot = [.. _log.Where(t => t.Sequence > afterSequence)];
        }
        foreach (var tombstone in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return tombstone;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }
}
