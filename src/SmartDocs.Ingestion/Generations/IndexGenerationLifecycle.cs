using System.Diagnostics.CodeAnalysis;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;

namespace SmartDocs.Ingestion.Generations;

/// <summary>Options of <see cref="IndexGenerationLifecycle"/>.</summary>
public sealed record GenerationLifecycleOptions
{
    /// <summary>
    /// How long a retired or failed generation stays before it may be collected. A
    /// request pinned to a retired generation finishes on it, and a rollback can bring
    /// it back, throughout this period.
    /// </summary>
    public TimeSpan RetentionPeriod { get; init; } = TimeSpan.FromHours(24);

    /// <summary>The fewest published chunks a generation needs to pass validation.</summary>
    public int MinChunkCount { get; init; } = 1;
}

/// <summary>A publish or rollback whose expected active generation was not the pointer's.</summary>
public sealed class PublishConflictException(string generationId, ActiveGeneration? expected, ActiveGeneration? actual)
    : InvalidOperationException(
        $"Cannot make '{generationId}' active: expected the pointer at '{expected?.GenerationId ?? "(unset)"}', found '{actual?.GenerationId ?? "(unset)"}'.")
{
    /// <summary>The generation that was to become active.</summary>
    public string GenerationId { get; } = generationId;

    /// <summary>What the caller expected the pointer to name.</summary>
    public ActiveGeneration? Expected { get; } = expected;

    /// <summary>What the pointer named when the move was refused (as last read).</summary>
    public ActiveGeneration? Actual { get; } = actual;
}

/// <summary>
/// Drives index generations through discover, prepare, validate, publish, rollback and
/// collect. A generation is a whole physical index; publishing one is a compare-and-swap
/// of the active pointer, never a rewrite of rows.
/// </summary>
/// <remarks>
/// <para>
/// <b>Publish and rollback run the same steps.</b>
/// (1) Re-apply every erasure past the target's <see cref="IndexGeneration.ErasureWatermark"/>
/// to its physical index, so a generation built while an erasure ran, or retired before
/// it ran, cannot serve erased rows.
/// (2) Retire the generation the pointer names (a compare-and-swap on its registry
/// revision: two publishers racing from the same active generation cannot both pass).
/// (3) Compare-and-swap the pointer from <c>expectedActive</c> to the target.
/// (4) Mark the target Published, recording the new watermark.
/// </para>
/// <para>
/// If the pointer swap loses, step 2 is compensated (Retired back to Published) and
/// <see cref="PublishConflictException"/> is thrown; the target is still Ready (or
/// Retired, for a rollback) and can be published again after re-reading the pointer.
/// Steps 2 and 4 bracket the pointer, rather than marking the target Published first,
/// because the generation state machine has no Published-to-Ready move to compensate with.
/// </para>
/// <para>
/// An erasure re-applied here deletes, in the target generation, the rows of every
/// document revision observed at or before the erasure (all its chunks, or only the
/// listed ones) and, for a whole-document erasure, tombstones the document and marks
/// those revisions Collected. A revision observed after the erasure is a re-created
/// document and is kept.
/// </para>
/// </remarks>
public sealed class IndexGenerationLifecycle
{
    private const int RegistryWriteAttempts = 8;

    private readonly IIndexGenerationRegistry _registry;
    private readonly IActiveGenerationPointer _pointer;
    private readonly IGenerationIndexProvisioner _provisioner;
    private readonly IErasureTombstoneLog _erasures;
    private readonly IDocumentRegistry _documents;
    private readonly IReadOnlyList<IGenerationGate> _gates;
    private readonly GenerationLifecycleOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Create the lifecycle.</summary>
    /// <param name="registry">The generation registry: the serialization point for every move.</param>
    /// <param name="pointer">The active pointer readers resolve once per request.</param>
    /// <param name="provisioner">Creates, opens and drops physical indexes.</param>
    /// <param name="erasures">The erasure log re-applied on publish and rollback.</param>
    /// <param name="documents">The document registry: per-generation manifests (storage keys) and counts.</param>
    /// <param name="gates">Release gates run during validation.</param>
    /// <param name="options">Retention and minimum size.</param>
    /// <param name="time">The clock; the system clock by default.</param>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name",
        Justification = "'pointer' is the active-generation pointer of the contracts design, not a native pointer.")]
    public IndexGenerationLifecycle(
        IIndexGenerationRegistry registry,
        IActiveGenerationPointer pointer,
        IGenerationIndexProvisioner provisioner,
        IErasureTombstoneLog erasures,
        IDocumentRegistry documents,
        IEnumerable<IGenerationGate>? gates = null,
        GenerationLifecycleOptions? options = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(pointer);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(erasures);
        ArgumentNullException.ThrowIfNull(documents);
        _registry = registry;
        _pointer = pointer;
        _provisioner = provisioner;
        _erasures = erasures;
        _documents = documents;
        _gates = gates?.ToList() ?? [];
        _options = options ?? new GenerationLifecycleOptions();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Register a new generation (state Discovered).</summary>
    public Task<IndexGeneration> DiscoverAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return _registry.CreateAsync(spec, cancellationToken);
    }

    /// <summary>
    /// Move a Discovered generation to Preparing and create its physical index. The
    /// returned store is where the build writes (through <c>DocumentPublicationService</c>).
    /// If the index cannot be created the generation is marked Failed.
    /// </summary>
    public async Task<(IndexGeneration Generation, IVectorStore Store)> BeginPreparingAsync(string generationId, CancellationToken cancellationToken = default)
    {
        var generation = await RequireAsync(generationId, cancellationToken).ConfigureAwait(false);
        var preparing = await _registry.TransitionAsync(
            generationId, IndexGenerationState.Preparing, generation.Revision, "build started", cancellationToken: cancellationToken).ConfigureAwait(false);
        try
        {
            var store = await _provisioner.CreateAsync(preparing, cancellationToken).ConfigureAwait(false);
            return (preparing, store);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _registry.TransitionAsync(
                generationId, IndexGenerationState.Failed, preparing.Revision, "physical index creation failed: " + ex.Message,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Validate a Preparing (or interrupted Validating) generation: count its published
    /// documents and chunks against <see cref="GenerationLifecycleOptions.MinChunkCount"/>,
    /// run every gate, and move it to Ready or Failed with the merged report. A gate that
    /// throws leaves the generation in Validating, so validation can be retried.
    /// </summary>
    public async Task<IndexGeneration> ValidateAsync(string generationId, CancellationToken cancellationToken = default)
    {
        var generation = await RequireAsync(generationId, cancellationToken).ConfigureAwait(false);
        if (generation.State == IndexGenerationState.Preparing)
        {
            generation = await _registry.TransitionAsync(
                generationId, IndexGenerationState.Validating, generation.Revision, "build finished", cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else if (generation.State != IndexGenerationState.Validating)
        {
            throw new InvalidGenerationTransitionException(generationId, generation.State, IndexGenerationState.Validating);
        }

        var (documentCount, chunkCount) = await CountPublishedAsync(generationId, cancellationToken).ConfigureAwait(false);
        List<string> problems = [];
        if (chunkCount < _options.MinChunkCount)
        {
            problems.Add($"chunk count {chunkCount} is below the minimum {_options.MinChunkCount}");
        }

        var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
        var passed = problems.Count == 0;
        var store = _provisioner.Open(generation);
        foreach (var gate in _gates)
        {
            var report = await gate.EvaluateAsync(generation, store, cancellationToken).ConfigureAwait(false);
            passed &= report.Passed;
            problems.AddRange(report.Problems);
            foreach (var (name, value) in report.Metrics)
            {
                metrics[name] = value;
            }
        }

        var validation = new GenerationValidationReport(passed, documentCount, chunkCount, problems, metrics);
        return await _registry.TransitionAsync(
            generationId,
            validation.Passed ? IndexGenerationState.Ready : IndexGenerationState.Failed,
            generation.Revision,
            validation.Passed ? "gates passed" : "gates failed: " + string.Join("; ", problems),
            validation,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Publish a Ready generation: re-apply erasures past its watermark, retire the
    /// generation the pointer names, swap the pointer from <paramref name="expectedActive"/>,
    /// and mark the target Published. Throws <see cref="InvalidGenerationTransitionException"/>
    /// when the target is not Ready and <see cref="PublishConflictException"/> when the
    /// pointer is not at <paramref name="expectedActive"/>; in both cases the pointer is unchanged.
    /// </summary>
    public Task<IndexGeneration> PublishAsync(string generationId, ActiveGeneration? expectedActive, CancellationToken cancellationToken = default) =>
        ActivateAsync(generationId, IndexGenerationState.Ready, expectedActive, "published", cancellationToken);

    /// <summary>
    /// Publish a Retired generation again. The erasures recorded since it was last
    /// brought up to date are re-applied BEFORE the pointer moves back to it.
    /// </summary>
    public Task<IndexGeneration> RollbackAsync(string retiredGenerationId, ActiveGeneration expectedActive, CancellationToken cancellationToken = default) =>
        ActivateAsync(retiredGenerationId, IndexGenerationState.Retired, expectedActive, "rolled back", cancellationToken);

    /// <summary>
    /// Drop the physical index of a Retired or Failed generation and mark it Collected.
    /// Refused for the generation the pointer names and for one that left service less
    /// than <see cref="GenerationLifecycleOptions.RetentionPeriod"/> ago.
    /// </summary>
    public async Task<IndexGeneration> CollectAsync(string generationId, CancellationToken cancellationToken = default)
    {
        var generation = await RequireAsync(generationId, cancellationToken).ConfigureAwait(false);
        if (generation.State is not (IndexGenerationState.Retired or IndexGenerationState.Failed))
        {
            throw new InvalidGenerationTransitionException(generationId, generation.State, IndexGenerationState.Collected);
        }
        var active = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (active is { } current && string.Equals(current.GenerationId, generationId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Generation '{generationId}' is the active generation; it cannot be collected.");
        }
        var leftServiceUtc = generation.History.Count > 0 ? generation.History[^1].AtUtc : generation.CreatedUtc;
        var age = _time.GetUtcNow() - leftServiceUtc;
        if (age < _options.RetentionPeriod)
        {
            throw new InvalidOperationException(
                $"Generation '{generationId}' is inside its retention period ({age} of {_options.RetentionPeriod}); in-flight requests and rollback may still need it.");
        }

        await _provisioner.DropAsync(generation, cancellationToken).ConfigureAwait(false);
        return await _registry.TransitionAsync(
            generationId, IndexGenerationState.Collected, generation.Revision, "collected after retention", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<IndexGeneration> ActivateAsync(
        string generationId,
        IndexGenerationState requiredState,
        ActiveGeneration? expectedActive,
        string reason,
        CancellationToken cancellationToken)
    {
        var target = await RequireAsync(generationId, cancellationToken).ConfigureAwait(false);
        if (target.State != requiredState)
        {
            throw new InvalidGenerationTransitionException(generationId, target.State, IndexGenerationState.Published);
        }
        var actual = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (actual != expectedActive)
        {
            throw new PublishConflictException(generationId, expectedActive, actual);
        }

        // 1. Erasures first: nothing below runs until the target holds no erased row.
        var watermark = await ReapplyErasuresAsync(target, cancellationToken).ConfigureAwait(false);

        // 2. Retire what the pointer names (the serialization point between publishers).
        var previous = await RetireActiveAsync(generationId, expectedActive, cancellationToken).ConfigureAwait(false);

        // 3. The pointer.
        bool swapped;
        try
        {
            swapped = await _pointer.TryCompareAndSwapAsync(expectedActive, target, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RestoreAsync(previous, "compensated: the pointer swap failed").ConfigureAwait(false);
            throw;
        }
        if (!swapped)
        {
            await RestoreAsync(previous, "compensated: the pointer swap lost").ConfigureAwait(false);
            throw new PublishConflictException(generationId, expectedActive, await _pointer.ReadAsync(CancellationToken.None).ConfigureAwait(false));
        }

        // 4. The registry follows the pointer. Only a writer that bypasses the lifecycle can
        //    change the target's revision in between, and then this throws with the pointer moved.
        return await _registry.TransitionAsync(
            generationId, IndexGenerationState.Published, target.Revision, reason, erasureWatermark: watermark,
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<IndexGeneration?> RetireActiveAsync(string targetId, ActiveGeneration? active, CancellationToken cancellationToken)
    {
        if (active is not { } current)
        {
            return null;
        }
        var previous = await _registry.GetAsync(current.GenerationId, cancellationToken).ConfigureAwait(false);
        if (previous is null || previous.State != IndexGenerationState.Published)
        {
            return null;   // a pointer seeded outside the lifecycle: nothing to retire
        }
        try
        {
            return await _registry.TransitionAsync(
                previous.Id, IndexGenerationState.Retired, previous.Revision, "superseded by " + targetId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (GenerationConcurrencyException)
        {
            throw new PublishConflictException(targetId, active, await _pointer.ReadAsync(CancellationToken.None).ConfigureAwait(false));
        }
    }

    private async Task RestoreAsync(IndexGeneration? retired, string reason)
    {
        if (retired is not null)
        {
            await _registry.TransitionAsync(retired.Id, IndexGenerationState.Published, retired.Revision, reason, cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private async Task<long> ReapplyErasuresAsync(IndexGeneration generation, CancellationToken cancellationToken)
    {
        var watermark = generation.ErasureWatermark;
        IVectorStore? store = null;
        await foreach (var tombstone in _erasures.ReadSinceAsync(generation.ErasureWatermark, cancellationToken).ConfigureAwait(false))
        {
            store ??= _provisioner.Open(generation);
            await ApplyAsync(generation.Id, store, tombstone, cancellationToken).ConfigureAwait(false);
            watermark = Math.Max(watermark, tombstone.Sequence);
        }
        return watermark;
    }

    private async Task ApplyAsync(string generationId, IVectorStore store, ErasureTombstone tombstone, CancellationToken cancellationToken)
    {
        var key = new DocumentKey(generationId, tombstone.TenantId, tombstone.DocumentId);
        var wholeDocument = tombstone.ChunkIds.Count == 0;
        var chunkIds = tombstone.ChunkIds.ToHashSet(StringComparer.Ordinal);

        for (var attempt = 1; ; attempt++)
        {
            var record = await _documents.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return;   // this generation never held the document
            }
            var erased = record.Revisions.Where(r => r.Revision.ObservedUtc <= tombstone.ErasedUtc).ToList();
            if (erased.Count == 0)
            {
                return;   // every revision was observed after the erasure: a re-created document
            }

            List<StorageKey> keys = [.. erased
                .Where(r => r.State != PublicationState.Collected)
                .SelectMany(r => r.Chunks)
                .Where(c => wholeDocument || chunkIds.Contains(c.ChunkId))
                .Select(c => c.StorageKey)
                .Distinct()];
            if (keys.Count > 0)
            {
                await store.DeleteByStorageKeyAsync(keys, cancellationToken).ConfigureAwait(false);
            }
            if (!wholeDocument || await MarkErasedAsync(record, erased, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
            if (attempt >= RegistryWriteAttempts)
            {
                throw new InvalidOperationException(
                    $"Could not record the erasure of '{key.TenantId}/{key.DocumentId}' in generation '{generationId}': the document registry kept changing.");
            }
        }
    }

    // Tombstone the document when its published revision is erased, then mark every erased
    // revision Collected (its rows are gone). False when a concurrent writer won a CAS.
    private async Task<bool> MarkErasedAsync(DocumentRecord record, List<RevisionEntry> erased, CancellationToken cancellationToken)
    {
        var revision = record.Revision;
        var erasedVersions = erased.Select(r => r.Revision.Version).ToHashSet(StringComparer.Ordinal);
        var publishedIsErased = record.PublishedVersion is { } published && erasedVersions.Contains(published);
        var nothingSurvives = record.PublishedVersion is null && !record.Tombstoned && erased.Count == record.Revisions.Count;
        if (publishedIsErased || nothingSurvives)
        {
            var result = await _documents.TombstoneAsync(record.Key, revision, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return false;
            }
            revision = result.Revision;
        }
        foreach (var version in erasedVersions)
        {
            var current = await _documents.GetAsync(record.Key, cancellationToken).ConfigureAwait(false);
            var entry = current?.Revisions.FirstOrDefault(r => string.Equals(r.Revision.Version, version, StringComparison.Ordinal));
            if (current is null || entry is null || entry.State == PublicationState.Collected)
            {
                continue;
            }
            if (current.Revision != revision)
            {
                return false;
            }
            var result = await _documents.SetStateAsync(record.Key, version, PublicationState.Collected, revision, "erased", cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return false;
            }
            revision = result.Revision;
        }
        return true;
    }

    private async Task<(int Documents, int Chunks)> CountPublishedAsync(string generationId, CancellationToken cancellationToken)
    {
        var documents = 0;
        var chunks = 0;
        await foreach (var record in _documents.ListAsync(generationId, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (record.Tombstoned || record.PublishedVersion is not { } version)
            {
                continue;
            }
            var published = record.Revisions.FirstOrDefault(r => string.Equals(r.Revision.Version, version, StringComparison.Ordinal));
            if (published is null)
            {
                continue;
            }
            documents++;
            chunks += published.Chunks.Count;
        }
        return (documents, chunks);
    }

    private async Task<IndexGeneration> RequireAsync(string generationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(generationId);
        return await _registry.GetAsync(generationId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Generation '{generationId}' is not registered.");
    }
}
