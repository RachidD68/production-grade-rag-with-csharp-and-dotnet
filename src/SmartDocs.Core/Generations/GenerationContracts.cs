using System.Diagnostics.CodeAnalysis;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Registry;

namespace SmartDocs.Core.Generations;

/// <summary>The registry of index generations. Transitions are compare-and-swap on <see cref="IndexGeneration.Revision"/>.</summary>
public interface IIndexGenerationRegistry
{
    /// <summary>Whether the registry survives a restart.</summary>
    RegistryDurability Durability { get; }

    /// <summary>The generation, or <see langword="null"/>.</summary>
    Task<IndexGeneration?> GetAsync(string generationId, CancellationToken cancellationToken = default);

    /// <summary>Every generation, oldest first.</summary>
    IAsyncEnumerable<IndexGeneration> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Register a new generation in state <see cref="IndexGenerationState.Discovered"/>.</summary>
    Task<IndexGeneration> CreateAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Move a generation to <paramref name="to"/>. Throws
    /// <see cref="GenerationConcurrencyException"/> on a stale revision and
    /// <see cref="InvalidGenerationTransitionException"/> on a forbidden move.
    /// </summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords",
        Justification = "'to' reads as the target state; the contract is C#-first and documented by name.")]
    Task<IndexGeneration> TransitionAsync(
        string generationId,
        IndexGenerationState to,
        long expectedRevision,
        string reason,
        GenerationValidationReport? validation = null,
        long? erasureWatermark = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// What a request is pinned to at its start: the active generation and its physical
/// index. <see cref="Revision"/> is opaque (a counter, an ETag or the alias target).
/// </summary>
public readonly record struct ActiveGeneration(string GenerationId, string PhysicalIndexName, string Revision);

/// <summary>
/// The active-generation pointer readers resolve once per request. Writers move it
/// with a compare-and-swap.
/// </summary>
public interface IActiveGenerationPointer
{
    /// <summary><c>in-memory</c>, <c>file</c>, <c>qdrant-alias</c>, <c>azure-search-alias</c> or <c>postgres-row</c>.</summary>
    string Kind { get; }

    /// <summary>The active generation, or <see langword="null"/> when the pointer is unset.</summary>
    ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the pointer was at <paramref name="expected"/> (<see langword="null"/> = unset)
    /// and now names <paramref name="next"/>.
    /// </summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords",
        Justification = "'expected' / 'next' are the compare-and-swap pair; the contract is C#-first and documented by name.")]
    ValueTask<bool> TryCompareAndSwapAsync(ActiveGeneration? expected, IndexGeneration next, CancellationToken cancellationToken = default);
}

/// <summary>
/// Creates, opens and drops the physical index of a generation.
/// <see cref="Open"/> never creates anything: a reader must not create an index
/// that shadows an alias.
/// </summary>
public interface IGenerationIndexProvisioner
{
    /// <summary>Create the physical index and return a store over it.</summary>
    Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default);

    /// <summary>A store over the existing physical index; never creates it.</summary>
    IVectorStore Open(IndexGeneration generation);

    /// <summary>Drop the physical index.</summary>
    Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the physical index of <paramref name="generation"/> exists:
    /// <see langword="true"/> or <see langword="false"/> when the provisioner can tell,
    /// <see langword="null"/> when it cannot (the default, so a provisioner written
    /// without this member still compiles and keeps its behavior). Never creates anything.
    /// </summary>
    /// <remarks>
    /// The GDPR erasure asks before it opens a <see cref="IndexGenerationState.Failed"/>
    /// generation: an index reported absent is skipped without a probe, and any failure
    /// of <see cref="Open"/> on an index that exists (or may exist) fails the erasure.
    /// </remarks>
    ValueTask<bool?> ExistsAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<bool?>(null);
}

/// <summary>An optional release gate run while a generation is <see cref="IndexGenerationState.Validating"/>.</summary>
public interface IGenerationGate
{
    /// <summary>Measure <paramref name="generation"/> through <paramref name="store"/>.</summary>
    ValueTask<GenerationValidationReport> EvaluateAsync(IndexGeneration generation, IVectorStore store, CancellationToken cancellationToken = default);
}
