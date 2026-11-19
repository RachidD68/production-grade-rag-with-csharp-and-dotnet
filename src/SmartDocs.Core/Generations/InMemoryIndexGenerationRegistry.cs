using System.Globalization;
using System.Runtime.CompilerServices;
using SmartDocs.Core.Registry;

namespace SmartDocs.Core.Generations;

/// <summary>
/// Reference, in-memory <see cref="IIndexGenerationRegistry"/> (volatile). Ids are
/// <c>g-{yyyyMMdd}-{seq:000}</c> with a per-day sequence, and physical names are
/// <c>{alias}__{Id}</c>.
/// </summary>
public sealed class InMemoryIndexGenerationRegistry : IIndexGenerationRegistry
{
    private readonly List<IndexGeneration> _generations = [];
    private readonly Lock _lock = new();
    private readonly string _alias;
    private readonly TimeProvider _time;

    /// <summary>Create an empty registry.</summary>
    /// <param name="alias">The logical index name the physical names derive from.</param>
    /// <param name="time">Clock for ids and history; the system clock by default.</param>
    public InMemoryIndexGenerationRegistry(string alias = "smartdocs", TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        _alias = alias;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public RegistryDurability Durability => RegistryDurability.Volatile;

    /// <inheritdoc />
    public Task<IndexGeneration?> GetAsync(string generationId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_generations.Find(g => string.Equals(g.Id, generationId, StringComparison.Ordinal)));
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<IndexGeneration> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IndexGeneration[] snapshot;
        lock (_lock)
        {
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
    public Task<IndexGeneration> CreateAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var prefix = "g-" + now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";
            var sequence = _generations.Count(g => g.Id.StartsWith(prefix, StringComparison.Ordinal)) + 1;
            var id = prefix + sequence.ToString("000", CultureInfo.InvariantCulture);
            var generation = new IndexGeneration(id, IndexGenerationState.Discovered, $"{_alias}__{id}", spec, 1, now, []);
            _generations.Add(generation);
            return Task.FromResult(generation);
        }
    }

    /// <inheritdoc />
    public Task<IndexGeneration> TransitionAsync(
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
        lock (_lock)
        {
            var index = _generations.FindIndex(g => string.Equals(g.Id, generationId, StringComparison.Ordinal));
            if (index < 0)
            {
                throw new KeyNotFoundException($"Generation '{generationId}' is not registered.");
            }
            var current = _generations[index];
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
            _generations[index] = next;
            return Task.FromResult(next);
        }
    }
}
