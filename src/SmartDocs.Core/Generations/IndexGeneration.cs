using SmartDocs.Core.Documents;

namespace SmartDocs.Core.Generations;

/// <summary>
/// The generation-scope lifecycle. A generation is a whole physical index (a Qdrant
/// collection, an Azure AI Search index or a pgvector table).
/// </summary>
public enum IndexGenerationState
{
    /// <summary>Registered; nothing built yet.</summary>
    Discovered,

    /// <summary>Rows are being written into the physical index.</summary>
    Preparing,

    /// <summary>The release gates run against the built index.</summary>
    Validating,

    /// <summary>Gates passed; can be published.</summary>
    Ready,

    /// <summary>The active pointer names this generation.</summary>
    Published,

    /// <summary>Replaced by a newer generation; kept for rollback through the retention period.</summary>
    Retired,

    /// <summary>The physical index is dropped.</summary>
    Collected,

    /// <summary>The build or the gates failed; never published.</summary>
    Failed,
}

/// <summary>The embedding model a generation was built with.</summary>
/// <param name="ModelId">Model id.</param>
/// <param name="Dimensions">Vector dimension.</param>
/// <param name="Distance"><c>cosine</c>, <c>dot</c> or <c>euclid</c>.</param>
public sealed record EmbeddingProfile(string ModelId, int Dimensions, string Distance);

/// <summary>Everything that, when it changes, needs a new generation.</summary>
/// <param name="Embedding">The embedding model.</param>
/// <param name="ChunkerId">The chunker and its settings.</param>
/// <param name="Parsers">The parsers documents were read with.</param>
/// <param name="IndexFormatVersion">The physical format, e.g. <c>qdrant/hnsw-m16-ef128/v1</c>.</param>
/// <param name="Reason">Why the generation was created (model migration, re-chunk...).</param>
public sealed record IndexGenerationSpec(
    EmbeddingProfile Embedding,
    string ChunkerId,
    IReadOnlyList<ParserIdentity> Parsers,
    string IndexFormatVersion,
    string? Reason = null);

/// <summary>One recorded state change.</summary>
public sealed record GenerationTransition(IndexGenerationState From, IndexGenerationState To, DateTimeOffset AtUtc, string Reason);

/// <summary>What the release gates measured on a generation.</summary>
public sealed record GenerationValidationReport(
    bool Passed,
    int DocumentCount,
    int ChunkCount,
    IReadOnlyList<string> Problems,
    IReadOnlyDictionary<string, double> Metrics);

/// <summary>One index generation as the registry records it.</summary>
/// <param name="Id"><c>g-{yyyyMMdd}-{seq:000}</c>.</param>
/// <param name="State">The lifecycle state.</param>
/// <param name="PhysicalIndexName"><c>{alias}__{Id}</c>: the index readers query directly.</param>
/// <param name="Spec">What the generation was built with.</param>
/// <param name="Revision">Compare-and-swap counter.</param>
/// <param name="CreatedUtc">When the generation was discovered.</param>
/// <param name="History">Every state change, oldest first.</param>
/// <param name="ErasureWatermark">The last erasure-log sequence applied to this generation.</param>
/// <param name="Validation">The last gate report.</param>
/// <param name="SupersededBy">The generation that replaced this one, when known.</param>
public sealed record IndexGeneration(
    string Id,
    IndexGenerationState State,
    string PhysicalIndexName,
    IndexGenerationSpec Spec,
    long Revision,
    DateTimeOffset CreatedUtc,
    IReadOnlyList<GenerationTransition> History,
    long ErasureWatermark = 0,
    GenerationValidationReport? Validation = null,
    string? SupersededBy = null);

/// <summary>The generation state machine.</summary>
public static class IndexGenerationTransitions
{
    private static readonly Dictionary<IndexGenerationState, IndexGenerationState[]> Allowed = new()
    {
        [IndexGenerationState.Discovered] = [IndexGenerationState.Preparing],
        [IndexGenerationState.Preparing] = [IndexGenerationState.Validating, IndexGenerationState.Failed],
        [IndexGenerationState.Validating] = [IndexGenerationState.Ready, IndexGenerationState.Failed],
        [IndexGenerationState.Ready] = [IndexGenerationState.Published, IndexGenerationState.Retired],
        [IndexGenerationState.Published] = [IndexGenerationState.Retired],
        [IndexGenerationState.Retired] = [IndexGenerationState.Published, IndexGenerationState.Collected],
        [IndexGenerationState.Failed] = [IndexGenerationState.Collected],
        [IndexGenerationState.Collected] = [],
    };

    /// <summary>
    /// Discovered to Preparing; Preparing to Validating or Failed; Validating to Ready or
    /// Failed; Ready to Published or Retired; Published to Retired; Retired to Published
    /// (rollback) or Collected; Failed to Collected.
    /// </summary>
    public static bool IsAllowed(IndexGenerationState from, IndexGenerationState to) =>
        Allowed.TryGetValue(from, out var next) && Array.IndexOf(next, to) >= 0;

    /// <summary>The states reachable from <paramref name="from"/> in one step.</summary>
    public static IReadOnlyList<IndexGenerationState> Next(IndexGenerationState from) =>
        Allowed.TryGetValue(from, out var next) ? next : [];
}

/// <summary>A state change the generation state machine forbids.</summary>
public sealed class InvalidGenerationTransitionException(string id, IndexGenerationState from, IndexGenerationState to)
    : InvalidOperationException($"Generation '{id}' cannot move from {from} to {to}.")
{
    /// <summary>The generation.</summary>
    public string GenerationId { get; } = id;

    /// <summary>The current state.</summary>
    public IndexGenerationState From { get; } = from;

    /// <summary>The refused target state.</summary>
    public IndexGenerationState To { get; } = to;
}

/// <summary>A generation write whose expected revision is stale.</summary>
public sealed class GenerationConcurrencyException(string id, long expected, long actual)
    : InvalidOperationException($"Generation '{id}' is at revision {actual}, not the expected {expected}.")
{
    /// <summary>The generation.</summary>
    public string GenerationId { get; } = id;

    /// <summary>The revision the writer expected.</summary>
    public long Expected { get; } = expected;

    /// <summary>The revision the registry holds.</summary>
    public long Actual { get; } = actual;
}
