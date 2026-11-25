using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Retrieval.Generations;

namespace SmartDocs.Operations.Generations;

/// <summary>Options of <see cref="ReindexCommands"/>.</summary>
public sealed record ReindexOptions
{
    /// <summary>Pacing, batch size and retries of a <c>build</c>.</summary>
    public GenerationBackfillOptions Backfill { get; init; } = new();

    /// <summary>Grace period and limits of the per-document lifecycle; the defaults when <see langword="null"/>.</summary>
    public PublicationOptions? Publication { get; init; }

    /// <summary>Told after every document publish inside a build (cache invalidation).</summary>
    public IReadOnlyList<IPublicationObserver> Observers { get; init; } = [];

    /// <summary>
    /// Called after <c>publish</c> or <c>rollback</c> moved the active pointer, with the
    /// generation now active: the reindex tool broadcasts it on the cache-invalidation bus
    /// so every API instance drops the entries it cached under the previous generation.
    /// </summary>
    public Func<IndexGeneration, CancellationToken, ValueTask>? GenerationActivated { get; init; }

    /// <summary>
    /// The folder of a file pointer (<c>{state}/generations</c>), printed by <c>publish</c> as
    /// the pointer it moved; ignored for an alias pointer, which is described by its alias name.
    /// </summary>
    public string? FilePointerDirectory { get; init; }
}

/// <summary>
/// Reads the source documents of a build, chunked with <paramref name="chunker"/> and
/// stamped with one of <paramref name="parsers"/>: both come from the generation's spec
/// (<see cref="IndexGenerationSpec.ChunkerId"/>, <see cref="IndexGenerationSpec.Parsers"/>).
/// </summary>
/// <param name="chunker">The chunker the spec names.</param>
/// <param name="parsers">The parsers the spec lists, in order.</param>
public delegate IAsyncEnumerable<BackfillDocument> ReindexSourceReader(IChunker chunker, IReadOnlyList<ParserIdentity> parsers);

/// <summary>What a <c>build</c> wrote.</summary>
/// <param name="Generation">The generation, still Preparing: <see cref="ReindexCommands.ValidateAsync"/> is next.</param>
/// <param name="Backfill">The per-document outcome of the build.</param>
public sealed record ReindexBuildResult(IndexGeneration Generation, GenerationBackfillReport Backfill);

/// <summary>What <see cref="ReindexCommands.StatusAsync"/> found.</summary>
/// <param name="Active">What the active pointer names; <see langword="null"/> when unset.</param>
/// <param name="Generations">Every registered generation, oldest first.</param>
public sealed record ReindexStatus(ActiveGeneration? Active, IReadOnlyList<IndexGeneration> Generations)
{
    /// <summary>One line for the pointer, then one per generation (the active one starred).</summary>
    public IReadOnlyList<string> Describe()
    {
        var lines = new List<string>(Generations.Count + 1)
        {
            Active is { } active
                ? $"active: {active.GenerationId} -> {active.PhysicalIndexName} (pointer revision {active.Revision})"
                : "active: (unset)",
        };
        foreach (var g in Generations)
        {
            var star = Active is { } a && string.Equals(a.GenerationId, g.Id, StringComparison.Ordinal) ? "*" : " ";
            var counts = g.Validation is { } v
                ? string.Create(CultureInfo.InvariantCulture, $"docs={v.DocumentCount} chunks={v.ChunkCount}")
                : "docs=- chunks=-";
            var recall = g.Validation?.Metrics.TryGetValue(RetrievalEvaluationGate.RecallMetric, out var r) == true
                ? string.Create(CultureInfo.InvariantCulture, $" recall={r:0.000}")
                : string.Empty;
            var reason = g.History.Count > 0 ? g.History[^1].Reason : "discovered";
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"{star} {g.Id}  {g.State,-10}  {g.Spec.Embedding.ModelId}/{g.Spec.Embedding.Dimensions}  {counts}{recall}  erasures<={g.ErasureWatermark}  {reason}"));
        }
        return lines;
    }
}

/// <summary>
/// The operator verbs of the Ch25 generation runbook, over <see cref="IndexGenerationLifecycle"/>
/// (the generation scope) and <see cref="DocumentPublicationService"/> (the document scope
/// inside one generation): <c>discover | build | validate | publish | rollback | retire |
/// collect | status</c>. <c>tools/SmartDocs.Reindex</c> is a thin command line over this class.
/// </summary>
/// <remarks>
/// <para>
/// A model migration is a NEW generation: <see cref="DiscoverAsync"/> registers its spec,
/// <see cref="BuildAsync(string, ReindexSourceReader, CancellationToken)"/> creates its physical index and writes every source document
/// through prepare, validate and publish inside it (a <see cref="BackfillScheduler"/> run),
/// <see cref="ValidateAsync"/> runs the lifecycle's size check and release gates, and
/// <see cref="PublishAsync"/> moves the active pointer with a compare-and-swap after
/// re-applying erasures. Readers stay pinned to the old generation until then.
/// </para>
/// <para>
/// Every verb reads the state it acts on, so the commands can run in separate processes
/// over the durable registries; the expected pointer of a publish or rollback is the one
/// read at the start of that call, and a concurrent move makes it fail with
/// <see cref="PublishConflictException"/> rather than overwrite.
/// </para>
/// </remarks>
public sealed class ReindexCommands
{
    private readonly IndexGenerationLifecycle _lifecycle;
    private readonly IIndexGenerationRegistry _generations;
    private readonly IActiveGenerationPointer _pointer;
    private readonly IGenerationIndexProvisioner _provisioner;
    private readonly IDocumentRegistry _documents;
    private readonly Func<IndexGeneration, IEmbeddingService> _embedderFor;
    private readonly Func<IndexGeneration, IChunker> _chunkerFor;
    private readonly ReindexOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Create the commands over one composition.</summary>
    /// <param name="lifecycle">The generation lifecycle (built over the same registry, pointer and provisioner).</param>
    /// <param name="generations">The generation registry.</param>
    /// <param name="pointer">The active pointer.</param>
    /// <param name="provisioner">Opens a generation's physical index to resume a build.</param>
    /// <param name="documents">The document registry every generation's manifests live in.</param>
    /// <param name="embedderFor">The embedder of a generation; it must match the generation's spec.</param>
    /// <param name="options">Build and publication options.</param>
    /// <param name="time">The clock of the document lifecycle.</param>
    /// <param name="chunkerFor">
    /// The chunker of a generation; it must match the generation's spec. By default
    /// <see cref="ReindexChunkers.Resolve"/> of <see cref="IndexGenerationSpec.ChunkerId"/>.
    /// </param>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name",
        Justification = "'pointer' is the active-generation pointer of the contracts design, not a native pointer.")]
    public ReindexCommands(
        IndexGenerationLifecycle lifecycle,
        IIndexGenerationRegistry generations,
        IActiveGenerationPointer pointer,
        IGenerationIndexProvisioner provisioner,
        IDocumentRegistry documents,
        Func<IndexGeneration, IEmbeddingService> embedderFor,
        ReindexOptions? options = null,
        TimeProvider? time = null,
        Func<IndexGeneration, IChunker>? chunkerFor = null)
    {
        ArgumentNullException.ThrowIfNull(lifecycle);
        ArgumentNullException.ThrowIfNull(generations);
        ArgumentNullException.ThrowIfNull(pointer);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(embedderFor);
        _lifecycle = lifecycle;
        _generations = generations;
        _pointer = pointer;
        _provisioner = provisioner;
        _documents = documents;
        _embedderFor = embedderFor;
        _chunkerFor = chunkerFor ?? (generation => ReindexChunkers.Resolve(generation.Spec.ChunkerId));
        _options = options ?? new ReindexOptions();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// The pointer <c>publish</c> and <c>rollback</c> move, as <c>publish</c> prints it:
    /// <c>alias {name} ({kind})</c> for a Qdrant or Azure AI Search alias,
    /// <c>file {directory}</c> for the file pointer (with <see cref="ReindexOptions.FilePointerDirectory"/>),
    /// otherwise the pointer's <see cref="IActiveGenerationPointer.Kind"/>.
    /// </summary>
    public string ActivePointerDescription => _pointer switch
    {
        QdrantAliasGenerationPointer qdrant => $"alias {qdrant.AliasName} ({qdrant.Kind})",
        AzureSearchAliasGenerationPointer search => $"alias {search.AliasName} ({search.Kind})",
        _ when _pointer.Kind == "file" && _options.FilePointerDirectory is { } directory => $"file {directory}",
        _ => _pointer.Kind,
    };

    /// <summary><c>discover</c>: register a new generation (state Discovered).</summary>
    public Task<IndexGeneration> DiscoverAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default) =>
        _lifecycle.DiscoverAsync(spec, cancellationToken);

    /// <summary>
    /// <c>build</c>: create the physical index of a Discovered generation (or reopen a
    /// Preparing one, to resume) and write every source document into it through the
    /// document lifecycle, chunked with the chunker the spec names and read with the
    /// parsers it lists. The generation stays Preparing.
    /// </summary>
    /// <param name="generationId">The generation to build.</param>
    /// <param name="source">Reads the source with the spec's chunker and parsers.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <exception cref="InvalidOperationException">
    /// The embedder or the chunker does not match the generation's spec, or the spec names
    /// an unknown chunker (checked before anything is created).
    /// </exception>
    /// <exception cref="InvalidGenerationTransitionException">The generation is neither Discovered nor Preparing.</exception>
    public async Task<ReindexBuildResult> BuildAsync(
        string generationId,
        ReindexSourceReader source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var generation = await RequireAsync(generationId, cancellationToken).ConfigureAwait(false);
        var embedder = RequireMatchingEmbedder(generation);
        var chunker = _chunkerFor(generation);
        var chunkerId = ReindexChunkers.IdOf(chunker) ?? chunker.Strategy;
        if (!string.Equals(chunkerId, generation.Spec.ChunkerId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Generation '{generationId}' is specified for chunker {generation.Spec.ChunkerId}, but the chunker is {chunkerId}.");
        }
        var documents = source(chunker, generation.Spec.Parsers);
        return await BuildCoreAsync(generation, embedder, documents, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>build</c> from documents that are already chunked: the caller answers for the
    /// chunker and the parsers matching the spec. Only the embedder is checked.
    /// </summary>
    /// <exception cref="InvalidOperationException">The embedder does not match the generation's spec (checked before anything is created).</exception>
    /// <exception cref="InvalidGenerationTransitionException">The generation is neither Discovered nor Preparing.</exception>
    public async Task<ReindexBuildResult> BuildAsync(
        string generationId,
        IAsyncEnumerable<BackfillDocument> source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var generation = await RequireAsync(generationId, cancellationToken).ConfigureAwait(false);
        var embedder = RequireMatchingEmbedder(generation);
        return await BuildCoreAsync(generation, embedder, source, cancellationToken).ConfigureAwait(false);
    }

    private IEmbeddingService RequireMatchingEmbedder(IndexGeneration generation)
    {
        var embedder = _embedderFor(generation);
        var profile = generation.Spec.Embedding;
        if (!string.Equals(embedder.EmbeddingModel, profile.ModelId, StringComparison.Ordinal) || embedder.Dimensions != profile.Dimensions)
        {
            throw new InvalidOperationException(
                $"Generation '{generation.Id}' is specified for {profile.ModelId}/{profile.Dimensions}, but the embedder is {embedder.EmbeddingModel}/{embedder.Dimensions}.");
        }
        return embedder;
    }

    private async Task<ReindexBuildResult> BuildCoreAsync(
        IndexGeneration generation,
        IEmbeddingService embedder,
        IAsyncEnumerable<BackfillDocument> source,
        CancellationToken cancellationToken)
    {
        IVectorStore store;
        switch (generation.State)
        {
            case IndexGenerationState.Discovered:
                (generation, store) = await _lifecycle.BeginPreparingAsync(generation.Id, cancellationToken).ConfigureAwait(false);
                break;
            case IndexGenerationState.Preparing:
                store = _provisioner.Open(generation);   // resume an interrupted build
                break;
            default:
                throw new InvalidGenerationTransitionException(generation.Id, generation.State, IndexGenerationState.Preparing);
        }

        var publication = new DocumentPublicationService(
            embedder, store, _documents, generation.Id, _options.Publication, _options.Observers, _time);
        var report = await new BackfillScheduler(publication, _documents)
            .RunAsync(source, _options.Backfill, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ReindexBuildResult(generation, report);
    }

    /// <summary><c>validate</c>: run the size check and every release gate; Ready or Failed.</summary>
    public Task<IndexGeneration> ValidateAsync(string generationId, CancellationToken cancellationToken = default) =>
        _lifecycle.ValidateAsync(generationId, cancellationToken);

    /// <summary>
    /// <c>publish</c>: make a Ready generation active. The expected pointer is the one read
    /// now; erasures are re-applied before the pointer moves.
    /// </summary>
    public async Task<IndexGeneration> PublishAsync(string generationId, CancellationToken cancellationToken = default)
    {
        var expected = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
        var published = await _lifecycle.PublishAsync(generationId, expected, cancellationToken).ConfigureAwait(false);
        await NotifyActivatedAsync(published, cancellationToken).ConfigureAwait(false);
        return published;
    }

    /// <summary>
    /// <c>rollback</c>: make a Retired generation active again. Without an id, the
    /// generation most recently retired after having been published.
    /// </summary>
    /// <exception cref="InvalidOperationException">The pointer is unset, or there is nothing to roll back to.</exception>
    public async Task<IndexGeneration> RollbackAsync(string? generationId = null, CancellationToken cancellationToken = default)
    {
        var expected = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The active pointer is unset: there is no active generation to roll back from.");
        var target = generationId ?? await LastRetiredAsync(expected, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No retired generation that was once published is left to roll back to.");
        var restored = await _lifecycle.RollbackAsync(target, expected, cancellationToken).ConfigureAwait(false);
        await NotifyActivatedAsync(restored, cancellationToken).ConfigureAwait(false);
        return restored;
    }

    private ValueTask NotifyActivatedAsync(IndexGeneration active, CancellationToken cancellationToken) =>
        _options.GenerationActivated?.Invoke(active, cancellationToken) ?? ValueTask.CompletedTask;

    /// <summary>
    /// <c>retire</c>: take a Ready generation out of the release path without publishing
    /// it (it can still be rolled back to, or collected after the retention period). The
    /// active generation is never retired here: publish another one, or roll back.
    /// </summary>
    public async Task<IndexGeneration> RetireAsync(string generationId, CancellationToken cancellationToken = default)
    {
        var generation = await RequireAsync(generationId, cancellationToken).ConfigureAwait(false);
        var active = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (active is { } current && string.Equals(current.GenerationId, generationId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Generation '{generationId}' is the active generation; publish another generation or roll back instead of retiring it.");
        }
        if (generation.State != IndexGenerationState.Ready)
        {
            throw new InvalidGenerationTransitionException(generationId, generation.State, IndexGenerationState.Retired);
        }
        return await _generations.TransitionAsync(
            generationId, IndexGenerationState.Retired, generation.Revision, "retired by operator", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>collect</c>: drop a Retired or Failed generation after its retention period.</summary>
    public Task<IndexGeneration> CollectAsync(string generationId, CancellationToken cancellationToken = default) =>
        _lifecycle.CollectAsync(generationId, cancellationToken);

    /// <summary><c>status</c>: the pointer and every generation.</summary>
    public async Task<ReindexStatus> StatusAsync(CancellationToken cancellationToken = default)
    {
        var active = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
        List<IndexGeneration> all = [];
        await foreach (var generation in _generations.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            all.Add(generation);
        }
        return new ReindexStatus(active, all);
    }

    private async Task<string?> LastRetiredAsync(ActiveGeneration active, CancellationToken cancellationToken)
    {
        IndexGeneration? best = null;
        await foreach (var generation in _generations.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (generation.State != IndexGenerationState.Retired
                || string.Equals(generation.Id, active.GenerationId, StringComparison.Ordinal)
                || !generation.History.Any(t => t.To == IndexGenerationState.Published))
            {
                continue;
            }
            if (best is null || generation.History[^1].AtUtc >= best.History[^1].AtUtc)
            {
                best = generation;
            }
        }
        return best?.Id;
    }

    private async Task<IndexGeneration> RequireAsync(string generationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(generationId);
        return await _generations.GetAsync(generationId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Generation '{generationId}' is not registered.");
    }
}
