using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;

namespace SmartDocs.UnitTests.Generations;

/// <summary>A pointer that runs a hook just before and just after the next successful swap: a concurrent writer.</summary>
internal sealed class HookPointer(IActiveGenerationPointer inner) : IActiveGenerationPointer
{
    public Func<Task>? BeforeNextSwap { get; set; }

    public Func<Task>? AfterNextSwap { get; set; }

    public string Kind => inner.Kind;

    public ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

    public async ValueTask<bool> TryCompareAndSwapAsync(ActiveGeneration? expected, IndexGeneration next, CancellationToken cancellationToken = default)
    {
        if (BeforeNextSwap is { } before)
        {
            BeforeNextSwap = null;
            await before();
        }
        var swapped = await inner.TryCompareAndSwapAsync(expected, next, cancellationToken);
        if (swapped && AfterNextSwap is { } after)
        {
            AfterNextSwap = null;
            await after();
        }
        return swapped;
    }
}

/// <summary>A registry whose next move to Published loses its revision check a set number of times.</summary>
internal sealed class FlakyPublishRegistry(IIndexGenerationRegistry inner) : IIndexGenerationRegistry
{
    public int PublishConflictsToRaise { get; set; }

    public RegistryDurability Durability => inner.Durability;

    public Task<IndexGeneration?> GetAsync(string generationId, CancellationToken cancellationToken = default) =>
        inner.GetAsync(generationId, cancellationToken);

    public IAsyncEnumerable<IndexGeneration> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);

    public Task<IndexGeneration> CreateAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default) =>
        inner.CreateAsync(spec, cancellationToken);

    public Task<IndexGeneration> TransitionAsync(
        string generationId,
        IndexGenerationState to,
        long expectedRevision,
        string reason,
        GenerationValidationReport? validation = null,
        long? erasureWatermark = null,
        CancellationToken cancellationToken = default)
    {
        if (to == IndexGenerationState.Published && PublishConflictsToRaise > 0)
        {
            PublishConflictsToRaise--;
            throw new GenerationConcurrencyException(generationId, expectedRevision, expectedRevision + 1);
        }
        return inner.TransitionAsync(generationId, to, expectedRevision, reason, validation, erasureWatermark, cancellationToken);
    }
}

/// <summary>A provisioner that records the registry state seen at each drop and can fail the next one.</summary>
internal sealed class RecordingProvisioner(IGenerationIndexProvisioner inner, IIndexGenerationRegistry registry) : IGenerationIndexProvisioner
{
    public List<IndexGenerationState> StatesAtDrop { get; } = [];

    public bool FailNextDrop { get; set; }

    public Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
        inner.CreateAsync(generation, cancellationToken);

    public IVectorStore Open(IndexGeneration generation) => inner.Open(generation);

    public async Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        StatesAtDrop.Add((await registry.GetAsync(generation.Id, cancellationToken))!.State);
        if (FailNextDrop)
        {
            FailNextDrop = false;
            throw new IOException("the index service is unavailable");
        }
        await inner.DropAsync(generation, cancellationToken);
    }
}
