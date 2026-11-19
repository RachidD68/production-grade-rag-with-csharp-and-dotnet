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
/// Step 4 runs after the pointer has committed, so it is retried on a revision conflict
/// (it re-reads the target and keeps the higher watermark). If the target is no longer
/// in the state it was activated from (a racing collect moved it), the pointer is swapped
/// back to the generation it named, that generation is restored to Published, and
/// <see cref="InvalidGenerationTransitionException"/> is thrown. If step 4 still fails
/// (the registry kept refusing it), the pointer names a generation the registry lists as
/// Ready (or Retired) and the previous one is Retired; publishing the same target again
/// with <c>expectedActive</c> set to what the pointer now reads completes the move.
/// A pointer seeded outside the lifecycle is swapped back to the index it named. A
/// pointer that was unset before the move cannot be unset again, so that case throws an
/// <see cref="InvalidOperationException"/> that says so (the refused transition is its
/// inner exception) instead of leaving the pointer silently on the target.
/// </para>
/// <para>
/// After step 1 the published documents and chunks are counted again: erasures can
/// empty a generation that passed validation, and one left below
/// <see cref="GenerationLifecycleOptions.MinChunkCount"/> is not activated. The Published
/// transition's reason records how many documents the erasures removed and the counts
/// that are left.
/// </para>
/// <para>
/// An erasure re-applied here deletes, in the target generation, the rows of EVERY
/// revision of the document that exists when the tombstone is applied, Collected ones
/// included (fail closed: a collect may have crashed before its delete), all its chunks
/// (or only the listed ones), and, for a whole-document erasure, tombstones the document
/// and marks those revisions Collected. Wall-clock times are never compared: a revision
/// the build reached after the erasure, from a source not purged yet, or one stamped by
/// a host whose clock disagrees with the eraser's, is erased all the same.
/// </para>
/// <para>
/// Events are ordered by the erasure log instead. A tombstone at or below a generation's
/// watermark is never applied to it again, so a document re-created under an erased id
/// AFTER the generation's watermark covers that erasure (written into it once it is
/// published, or once the erasure store has advanced its watermark) is kept. A
/// generation discovered later starts at watermark 0 and replays the whole log: a
/// re-created document there is erased too (fail closed) until it is written again
/// after the publish.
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
    /// Mark a Retired or Failed generation Collected, then drop its physical index.
    /// Refused for the generation the pointer names and for one that left service less
    /// than <see cref="GenerationLifecycleOptions.RetentionPeriod"/> ago.
    /// </summary>
    /// <remarks>
    /// The registry move comes first: it is a compare-and-swap that wins or loses against
    /// a concurrent rollback of the same generation, and the index is dropped only once it
    /// has won. If the drop fails, the generation stays Collected and calling this method
    /// again retries the drop.
    /// </remarks>
    public async Task<IndexGeneration> CollectAsync(string generationId, CancellationToken cancellationToken = default)
    {
        var generation = await RequireAsync(generationId, cancellationToken).ConfigureAwait(false);
        if (generation.State == IndexGenerationState.Collected)
        {
            await DropUnlessActiveAsync(generation, cancellationToken).ConfigureAwait(false);   // retry of a failed drop
            return generation;
        }
        if (generation.State is not (IndexGenerationState.Retired or IndexGenerationState.Failed))
        {
            throw new InvalidGenerationTransitionException(generationId, generation.State, IndexGenerationState.Collected);
        }
        await ThrowIfActiveAsync(generationId, cancellationToken).ConfigureAwait(false);
        var leftServiceUtc = generation.History.Count > 0 ? generation.History[^1].AtUtc : generation.CreatedUtc;
        var age = _time.GetUtcNow() - leftServiceUtc;
        if (age < _options.RetentionPeriod)
        {
            throw new InvalidOperationException(
                $"Generation '{generationId}' is inside its retention period ({age} of {_options.RetentionPeriod}); in-flight requests and rollback may still need it.");
        }

        var collected = await _registry.TransitionAsync(
            generationId, IndexGenerationState.Collected, generation.Revision, "collected after retention", cancellationToken: cancellationToken).ConfigureAwait(false);
        await DropUnlessActiveAsync(collected, cancellationToken).ConfigureAwait(false);
        return collected;
    }

    // A rollback that read the generation before the Collected move can still swap the
    // pointer to it; it then fails its own registry step and swaps the pointer back. Until
    // it has, the index is kept, and a later collect drops it.
    private async Task DropUnlessActiveAsync(IndexGeneration collected, CancellationToken cancellationToken)
    {
        await ThrowIfActiveAsync(collected.Id, cancellationToken).ConfigureAwait(false);
        await _provisioner.DropAsync(collected, cancellationToken).ConfigureAwait(false);
    }

    private async Task ThrowIfActiveAsync(string generationId, CancellationToken cancellationToken)
    {
        var active = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (active is { } current && string.Equals(current.GenerationId, generationId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Generation '{generationId}' is the active generation; it cannot be collected.");
        }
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

        // 1. Erasures first: nothing below runs until the target holds no erased row. The
        //    size check runs again on what is left, so erasures cannot publish an empty index.
        var (watermark, erasedDocuments) = await ReapplyErasuresAsync(target, cancellationToken).ConfigureAwait(false);
        var (documentCount, chunkCount) = await CountPublishedAsync(generationId, cancellationToken).ConfigureAwait(false);
        if (chunkCount < _options.MinChunkCount)
        {
            throw new InvalidOperationException(
                $"Generation '{generationId}' holds {chunkCount} chunk(s) after re-applying erasures ({erasedDocuments} document(s) erased), below the minimum {_options.MinChunkCount}; it was not activated.");
        }
        reason = $"{reason}; erasures re-applied: {erasedDocuments} document(s); after erasure: {documentCount} document(s), {chunkCount} chunk(s)";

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

        // 4. The registry follows the pointer, which has already committed.
        return await CompleteActivationAsync(target, requiredState, previous, expectedActive, watermark, reason).ConfigureAwait(false);
    }

    private async Task<IndexGeneration> CompleteActivationAsync(
        IndexGeneration target,
        IndexGenerationState requiredState,
        IndexGeneration? previous,
        ActiveGeneration? expectedActive,
        long watermark,
        string reason)
    {
        var current = target;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _registry.TransitionAsync(
                    current.Id, IndexGenerationState.Published, current.Revision, reason,
                    erasureWatermark: Math.Max(watermark, current.ErasureWatermark),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
            catch (GenerationConcurrencyException) when (attempt < RegistryWriteAttempts)
            {
                current = await RequireAsync(target.Id, CancellationToken.None).ConfigureAwait(false);
                if (current.State == IndexGenerationState.Published)
                {
                    return current;   // another writer completed the same move
                }
                if (current.State != requiredState)
                {
                    var refused = new InvalidGenerationTransitionException(current.Id, current.State, IndexGenerationState.Published);
                    await RevertPointerAsync(current, previous, expectedActive, refused).ConfigureAwait(false);
                    throw refused;
                }
            }
            catch (InvalidGenerationTransitionException refused)
            {
                current = await RequireAsync(target.Id, CancellationToken.None).ConfigureAwait(false);
                await RevertPointerAsync(current, previous, expectedActive, refused).ConfigureAwait(false);
                throw;
            }
        }
    }

    // The target left its state while the pointer moved to it: put the pointer back on the
    // generation it named (restoring that one to Published when the lifecycle retired it).
    // A pointer seeded outside the lifecycle is swapped back to the index it named. A
    // pointer that was unset cannot be unset again: that is reported, never left silent.
    private async Task RevertPointerAsync(
        IndexGeneration target, IndexGeneration? previous, ActiveGeneration? expectedActive, InvalidGenerationTransitionException refused)
    {
        var now = await _pointer.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        if (now is not { } active || !string.Equals(active.GenerationId, target.Id, StringComparison.Ordinal))
        {
            return;   // someone else has already moved the pointer on
        }
        if (previous is not null)
        {
            if (await _pointer.TryCompareAndSwapAsync(now, previous, CancellationToken.None).ConfigureAwait(false))
            {
                await RestoreAsync(previous, "compensated: the activated generation left its state").ConfigureAwait(false);
            }
            return;
        }
        if (expectedActive is { } seeded)
        {
            var back = await _registry.GetAsync(seeded.GenerationId, CancellationToken.None).ConfigureAwait(false)
                ?? SeededGeneration(seeded, target);
            if (await _pointer.TryCompareAndSwapAsync(now, back, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }
        }
        var cause = expectedActive is { } lost
            ? $"the swap back to '{lost.GenerationId}' lost"
            : "the pointer was unset before the publish and cannot be unset again";
        throw new InvalidOperationException(
            $"The active pointer names '{target.Id}', which is now {target.State}, and it could not be moved back: {cause}. " +
            "Publish a Ready generation or roll back a retired one to restore service.",
            refused);
    }

    // A pointer seeded outside the lifecycle names an index the registry does not know.
    // The swap back needs only its id and physical name.
    private static IndexGeneration SeededGeneration(ActiveGeneration seeded, IndexGeneration template) =>
        new(seeded.GenerationId, IndexGenerationState.Published, seeded.PhysicalIndexName, template.Spec, 0, template.CreatedUtc, []);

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

    private async Task<(long Watermark, int ErasedDocuments)> ReapplyErasuresAsync(IndexGeneration generation, CancellationToken cancellationToken)
    {
        var watermark = generation.ErasureWatermark;
        var erased = 0;
        IVectorStore? store = null;
        await foreach (var tombstone in _erasures.ReadSinceAsync(generation.ErasureWatermark, cancellationToken).ConfigureAwait(false))
        {
            store ??= _provisioner.Open(generation);
            if (await ApplyAsync(generation.Id, store, tombstone, cancellationToken).ConfigureAwait(false))
            {
                erased++;
            }
            watermark = Math.Max(watermark, tombstone.Sequence);
        }
        return (watermark, erased);
    }

    // True when this generation held the document (whatever the tombstone covered was deleted).
    private async Task<bool> ApplyAsync(string generationId, IVectorStore store, ErasureTombstone tombstone, CancellationToken cancellationToken)
    {
        var key = new DocumentKey(generationId, tombstone.TenantId, tombstone.DocumentId);
        var wholeDocument = tombstone.ChunkIds.Count == 0;
        var chunkIds = tombstone.ChunkIds.ToHashSet(StringComparer.Ordinal);

        for (var attempt = 1; ; attempt++)
        {
            var record = await _documents.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return false;   // this generation never held the document
            }
            // Every revision that exists now, whatever its ObservedUtc: clocks are never compared.
            // Collected revisions too (fail closed): a collect that recorded the state but
            // crashed before its delete leaves rows behind, and deleting a gone key is a no-op.
            List<StorageKey> keys = [.. record.Revisions
                .SelectMany(r => r.Chunks)
                .Where(c => wholeDocument || chunkIds.Contains(c.ChunkId))
                .Select(c => c.StorageKey)
                .Distinct()];
            if (keys.Count > 0)
            {
                await store.DeleteByStorageKeyAsync(keys, cancellationToken).ConfigureAwait(false);
            }
            if (!wholeDocument || await MarkErasedAsync(record, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
            if (attempt >= RegistryWriteAttempts)
            {
                throw new InvalidOperationException(
                    $"Could not record the erasure of '{key.TenantId}/{key.DocumentId}' in generation '{generationId}': the document registry kept changing.");
            }
        }
    }

    // Tombstone the document, then mark every revision Collected (its rows are gone).
    // False when a concurrent writer won a CAS.
    private async Task<bool> MarkErasedAsync(DocumentRecord record, CancellationToken cancellationToken)
    {
        var revision = record.Revision;
        var erasedVersions = record.Revisions.Select(r => r.Revision.Version).ToHashSet(StringComparer.Ordinal);
        if (!record.Tombstoned || record.PublishedVersion is not null)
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
