using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Publication;

namespace SmartDocs.Operations;

/// <summary>
/// The three re-embedding schedules a backfill can run on (Ch 22 §6). The
/// scheduler's <em>mechanics</em> — batch size, retry/backoff, checkpoint/resume —
/// are identical across all three; only the pacing differs, so the mode is a
/// configuration choice rather than three separate code paths.
/// </summary>
public enum BackfillSchedule
{
    /// <summary>Re-embed everything in one off-peak window (the nightly batch job).</summary>
    OffPeakNightlyBatch,

    /// <summary>Re-embed continuously at a low rate so the live system is never starved.</summary>
    BackgroundTrickle,

    /// <summary>Build a shadow cohort beside the live index, then cut over atomically.</summary>
    ParallelShadowThenCutover,
}

/// <summary>Options controlling a <see cref="BackfillScheduler"/> run.</summary>
/// <param name="OldModel">The embedding-model name whose chunks must be re-embedded.</param>
/// <param name="Schedule">Which of the three schedules to run.</param>
/// <param name="BatchSize">How many chunks to embed and upsert per batch. Must be positive.</param>
/// <param name="MaxRetries">
/// How many times to retry a transient failure on a single batch before giving up.
/// </param>
public sealed record BackfillOptions(
    string OldModel,
    BackfillSchedule Schedule = BackfillSchedule.OffPeakNightlyBatch,
    int BatchSize = 100,
    int MaxRetries = 3);

/// <summary>Options of a <see cref="BackfillScheduler"/> run that builds an index generation.</summary>
/// <param name="Schedule">
/// The pacing. <see cref="BackfillSchedule.ParallelShadowThenCutover"/> prepares and
/// validates every document first and publishes them only once all have prepared, so a
/// failure leaves no document of the run published in the generation. The cutover itself
/// is the generation pointer swap (<c>IndexGenerationLifecycle.PublishAsync</c>).
/// </param>
/// <param name="BatchSize">How many documents to process between pacing pauses. Must be positive.</param>
/// <param name="MaxRetries">How many times a transient failure on one document is retried.</param>
public sealed record GenerationBackfillOptions(
    BackfillSchedule Schedule = BackfillSchedule.OffPeakNightlyBatch,
    int BatchSize = 100,
    int MaxRetries = 3);

/// <summary>One source document to build into a generation: its revision and its chunks.</summary>
/// <param name="Revision">The revision (tenant, id, source sequence, fingerprint, parser, ACL).</param>
/// <param name="Chunks">The chunks of that revision, unstamped; the publication service stamps them.</param>
public sealed record BackfillDocument(DocumentRevision Revision, IReadOnlyList<DocumentChunk> Chunks);

/// <summary>What a generation backfill did, per document.</summary>
/// <param name="IndexGeneration">The generation that was written.</param>
/// <param name="Total">Documents in the source.</param>
/// <param name="Published">Documents published (a new version is visible in the generation).</param>
/// <param name="Unchanged">Documents whose fingerprint was already published (nothing embedded).</param>
/// <param name="Rejected">Documents whose validation failed; their rows await collection.</param>
/// <param name="Stale">Documents refused because the generation already holds a newer source sequence.</param>
/// <param name="Skipped">Documents the progress cursor already held (a resumed run).</param>
/// <param name="Problems">One line per rejected or stale document.</param>
public sealed record GenerationBackfillReport(
    string IndexGeneration,
    int Total,
    int Published,
    int Unchanged,
    int Rejected,
    int Stale,
    int Skipped,
    IReadOnlyList<string> Problems);

/// <summary>
/// A resumable progress cursor for a backfill. Persisted (in production) so a
/// multi-day job restarts where it left off rather than from zero. <c>Done</c> is
/// a set of already-re-embedded chunk ids, which makes resume idempotent: a chunk
/// in <c>Done</c> is skipped even if the source re-lists it. A generation backfill keys
/// the cursor by document instead (<c>{tenantId}/{documentId}</c>).
/// </summary>
public sealed class BackfillProgress
{
    private readonly HashSet<string> _done;

    /// <summary>Create an empty checkpoint (a fresh run).</summary>
    public BackfillProgress()
        : this([])
    {
    }

    /// <summary>Create a checkpoint seeded with the chunk ids already completed (a resume).</summary>
    /// <param name="completedChunkIds">Chunk ids already re-embedded in a prior run.</param>
    public BackfillProgress(IEnumerable<string> completedChunkIds)
    {
        ArgumentNullException.ThrowIfNull(completedChunkIds);
        _done = new HashSet<string>(completedChunkIds, StringComparer.Ordinal);
    }

    /// <summary>Total chunks the run is expected to process (set when the run starts).</summary>
    public int Total { get; internal set; }

    /// <summary>The number of chunks re-embedded so far.</summary>
    public int Processed => _done.Count;

    /// <summary>True once every chunk in <see cref="Total"/> has been processed.</summary>
    public bool Done => Total > 0 && Processed >= Total;

    /// <summary>The set of chunk ids already completed — the resume key.</summary>
    public IReadOnlyCollection<string> CompletedChunkIds => _done;

    internal bool IsAlreadyDone(string chunkId) => _done.Contains(chunkId);

    internal void MarkDone(string chunkId) => _done.Add(chunkId);
}

/// <summary>
/// Re-embeds the chunks still stamped with an old embedding model
/// (<see cref="EmbeddedChunk.EmbeddingModel"/> — the migration linchpin from
/// Ch 22 §6) using the current <see cref="IEmbeddingService"/>, then upserts the
/// freshly embedded chunks back into the <see cref="IVectorStore"/>.
///
/// <para>
/// The source of "which chunks are on the old model" is supplied as an
/// <see cref="IAsyncEnumerable{T}"/> so this stays storage-agnostic and offline
/// testable: in production it is fed by a query such as
/// <c>WHERE EmbeddingModel == oldModel</c>; in tests it is fed by an in-memory
/// list. Mechanics (Ch 22 §6 #4): chunks are processed in batches of
/// <see cref="BackfillOptions.BatchSize"/>; a transient batch failure is retried
/// with exponential backoff up to <see cref="BackfillOptions.MaxRetries"/>; and a
/// <see cref="BackfillProgress"/> cursor records completed chunk ids so a resumed
/// run skips work already done (idempotent checkpoint/resume).
/// </para>
/// <para>
/// <b>On generations (second edition).</b> The in-place run above overwrites live rows
/// one batch at a time, so readers see a mix of models until it finishes. Built over a
/// <see cref="DocumentPublicationService"/> instead, the scheduler writes a NEW index
/// generation: every source document runs prepare, validate and publish inside that
/// generation, readers stay on the active generation throughout, and the cutover is the
/// generation pointer swap. The same batching, retry and resume mechanics apply.
/// </para>
/// </summary>
public sealed class BackfillScheduler
{
    private readonly IEmbeddingService? _embedder;
    private readonly IVectorStore? _store;
    private readonly DocumentPublicationService? _target;
    private readonly IDocumentRegistryReader? _registry;
    private readonly Func<int, TimeSpan> _backoff;

    /// <summary>
    /// Create a scheduler over the current embedding service and target vector store.
    /// </summary>
    /// <param name="embedder">The current-model embedding service used for re-embedding.</param>
    /// <param name="store">The vector store the re-embedded chunks are upserted into.</param>
    /// <param name="backoff">
    /// Optional retry/backoff hook mapping a zero-based attempt number to a delay.
    /// Defaults to an exponential schedule (200 ms · 2ⁿ). Supply a no-delay hook in
    /// tests to keep them fast.
    /// </param>
    public BackfillScheduler(
        IEmbeddingService embedder,
        IVectorStore store,
        Func<int, TimeSpan>? backoff = null)
    {
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(store);
        _embedder = embedder;
        _store = store;
        _backoff = backoff ?? DefaultBackoff;
    }

    /// <summary>
    /// Create a scheduler that builds the generation <paramref name="target"/> writes,
    /// through the document lifecycle (prepare, validate, publish).
    /// </summary>
    /// <param name="target">The publication service of the generation being built.</param>
    /// <param name="registry">
    /// The document registry of <paramref name="target"/>. When given, a document whose
    /// version is already published in the generation is counted unchanged without a
    /// prepare, so re-running the same build is a no-op instead of a stale refusal.
    /// </param>
    /// <param name="backoff">Optional retry/backoff hook; see the other constructor.</param>
    public BackfillScheduler(DocumentPublicationService target, IDocumentRegistryReader? registry = null, Func<int, TimeSpan>? backoff = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        _target = target;
        _registry = registry;
        _backoff = backoff ?? DefaultBackoff;
    }

    private static TimeSpan DefaultBackoff(int attempt) => TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt));

    /// <summary>
    /// Build (or resume building) the generation this scheduler was created for. Each
    /// document is prepared, validated and published inside that generation only.
    /// </summary>
    /// <param name="source">The source documents of the generation.</param>
    /// <param name="options">Schedule, batch and retry configuration.</param>
    /// <param name="progress">The cursor, keyed <c>{tenantId}/{documentId}</c>; mutated in place.</param>
    /// <param name="cancellationToken">Cancels the run; a resumed run picks up the cursor.</param>
    /// <exception cref="InvalidOperationException">The scheduler was created for an in-place run.</exception>
    public Task<GenerationBackfillReport> RunAsync(
        IAsyncEnumerable<BackfillDocument> source,
        GenerationBackfillOptions options,
        BackfillProgress? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BatchSize);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxRetries);
        if (_target is not { } target)
        {
            throw new InvalidOperationException(
                "This scheduler re-embeds in place; create it over a DocumentPublicationService to build a generation.");
        }
        return RunIntoGenerationAsync(target, source, options, progress ?? new BackfillProgress(), cancellationToken);
    }

    private async Task<GenerationBackfillReport> RunIntoGenerationAsync(
        DocumentPublicationService target,
        IAsyncEnumerable<BackfillDocument> source,
        GenerationBackfillOptions options,
        BackfillProgress progress,
        CancellationToken cancellationToken)
    {
        var documents = new List<BackfillDocument>();
        await foreach (var document in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            ArgumentNullException.ThrowIfNull(document);
            documents.Add(document);
        }
        progress.Total = documents.Count;

        var tally = new Tally();
        var pending = new List<BackfillDocument>(documents.Count);
        foreach (var document in documents)
        {
            if (progress.IsAlreadyDone(CursorKey(document)))
            {
                tally.Skipped++;
            }
            else
            {
                pending.Add(document);
            }
        }

        // Shadow mode holds every validated document back until all of them have prepared.
        var held = options.Schedule == BackfillSchedule.ParallelShadowThenCutover ? new List<PreparedDocument>() : null;
        for (var offset = 0; offset < pending.Count; offset += options.BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = pending.GetRange(offset, Math.Min(options.BatchSize, pending.Count - offset));
            foreach (var document in batch)
            {
                var prepared = await PrepareAndValidateAsync(target, document, options, tally, cancellationToken).ConfigureAwait(false);
                if (prepared is null)
                {
                    progress.MarkDone(CursorKey(document));   // stale, unchanged or rejected: settled
                }
                else if (held is not null)
                {
                    held.Add(prepared);
                }
                else
                {
                    await PublishAsync(target, prepared, tally, cancellationToken).ConfigureAwait(false);
                    progress.MarkDone(CursorKey(document));
                }
            }

            if (options.Schedule == BackfillSchedule.BackgroundTrickle && offset + options.BatchSize < pending.Count)
            {
                await Task.Delay(_backoff(0), cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var prepared in held ?? [])
        {
            await PublishAsync(target, prepared, tally, cancellationToken).ConfigureAwait(false);
            progress.MarkDone(prepared.Key.TenantId + "/" + prepared.Key.DocumentId);
        }

        return new GenerationBackfillReport(
            target.IndexGeneration, documents.Count, tally.Published, tally.Unchanged, tally.Rejected, tally.Stale, tally.Skipped, tally.Problems);
    }

    // Null when the document is settled without a publish (stale, no-op, rejected).
    private async Task<PreparedDocument?> PrepareAndValidateAsync(
        DocumentPublicationService target,
        BackfillDocument document,
        GenerationBackfillOptions options,
        Tally tally,
        CancellationToken cancellationToken)
    {
        if (_registry is not null)
        {
            var key = target.KeyOf(document.Revision.TenantId, document.Revision.DocumentId);
            var record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (record is { Tombstoned: false } && string.Equals(record.PublishedVersion, document.Revision.Version, StringComparison.Ordinal))
            {
                tally.Unchanged++;
                return null;
            }
        }

        PreparedDocument prepared;
        try
        {
            prepared = await WithRetryAsync(
                () => target.PrepareAsync(document.Revision, document.Chunks, cancellationToken), options.MaxRetries, cancellationToken).ConfigureAwait(false);
        }
        catch (StaleRevisionException ex)
        {
            tally.Stale++;
            tally.Problems.Add(ex.Message);
            return null;
        }
        if (prepared.IsNoOp)
        {
            tally.Unchanged++;
            return null;
        }
        var report = await target.ValidateAsync(prepared, cancellationToken).ConfigureAwait(false);
        if (!report.IsValid)
        {
            tally.Rejected++;
            tally.Problems.Add($"{prepared.Key.TenantId}/{prepared.Key.DocumentId} rejected: {string.Join("; ", report.Problems)}");
            return null;
        }
        return prepared;
    }

    private static async Task PublishAsync(DocumentPublicationService target, PreparedDocument prepared, Tally tally, CancellationToken cancellationToken)
    {
        var outcome = await target.PublishAsync(prepared, cancellationToken).ConfigureAwait(false);
        if (outcome.Unchanged)
        {
            tally.Unchanged++;
        }
        else
        {
            tally.Published++;
        }
    }

    // Transient failures (an embedding provider's 429 / 5xx, an I/O hiccup) are retried;
    // a stale or refused revision (InvalidOperationException) and bad input are not.
    private async Task<T> WithRetryAsync<T>(Func<Task<T>> action, int maxRetries, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or InvalidOperationException or ArgumentException)
                && attempt < maxRetries)
            {
                await Task.Delay(_backoff(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string CursorKey(BackfillDocument document) =>
        document.Revision.TenantId + "/" + document.Revision.DocumentId;

    private sealed class Tally
    {
        public int Published { get; set; }

        public int Unchanged { get; set; }

        public int Rejected { get; set; }

        public int Stale { get; set; }

        public int Skipped { get; set; }

        public List<string> Problems { get; } = [];
    }

    /// <summary>
    /// Run (or resume) a backfill. Only chunks whose
    /// <see cref="EmbeddedChunk.EmbeddingModel"/> equals
    /// <see cref="BackfillOptions.OldModel"/> are re-embedded; chunks already on a
    /// newer model, and chunks recorded in <paramref name="progress"/>, are skipped.
    /// </summary>
    /// <param name="source">
    /// The chunks that are candidates for re-embedding (typically the result of a
    /// "still on the old model" query). Each is re-embedded with the current model.
    /// </param>
    /// <param name="options">Schedule + batch + retry configuration.</param>
    /// <param name="progress">
    /// The progress cursor. Pass a fresh <see cref="BackfillProgress"/> to start, or
    /// one seeded with completed ids to resume. Mutated in place as work completes.
    /// </param>
    /// <param name="cancellationToken">Cancels the run; a resumed run picks up the cursor.</param>
    /// <returns>The same <paramref name="progress"/> instance, now reflecting the run.</returns>
    public async Task<BackfillProgress> RunAsync(
        IAsyncEnumerable<EmbeddedChunk> source,
        BackfillOptions options,
        BackfillProgress? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OldModel);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BatchSize);
        if (_embedder is not { } embedder || _store is not { } store)
        {
            throw new InvalidOperationException(
                "This scheduler builds an index generation; run it with BackfillDocument sources and GenerationBackfillOptions.");
        }

        progress ??= new BackfillProgress();

        // Materialize the candidate set so Total is known up front and the
        // shadow-then-cutover mode can stage a full cohort before swapping.
        var candidates = new List<DocumentChunk>();
        await foreach (var embedded in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            // Only chunks still on the old model are eligible. A chunk already on a
            // newer model is left untouched (adapt-vs-re-embed decided per chunk).
            if (string.Equals(embedded.EmbeddingModel, options.OldModel, StringComparison.Ordinal))
            {
                candidates.Add(embedded.Chunk);
            }
        }

        progress.Total = candidates.Count;

        // Skip work already recorded in the cursor (idempotent resume).
        var pending = candidates.Where(c => !progress.IsAlreadyDone(c.ChunkId)).ToList();

        var staged = options.Schedule == BackfillSchedule.ParallelShadowThenCutover
            ? new List<EmbeddedChunk>(pending.Count)
            : null;

        for (int offset = 0; offset < pending.Count; offset += options.BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = pending.GetRange(offset, Math.Min(options.BatchSize, pending.Count - offset));

            var reembedded = await EmbedBatchWithRetryAsync(embedder, batch, options, cancellationToken).ConfigureAwait(false);

            if (staged is not null)
            {
                // Shadow mode: collect every re-embedded chunk; the cutover upsert
                // happens once at the end so the live index flips atomically.
                staged.AddRange(reembedded);
            }
            else
            {
                // Nightly-batch and background-trickle write each batch straight
                // through; the stable {DocumentId}#{ChunkIndex} ids make the upsert
                // an in-place overwrite of the old-model vector.
                await store.UpsertAsync(reembedded, cancellationToken).ConfigureAwait(false);
            }

            foreach (var chunk in batch)
            {
                progress.MarkDone(chunk.ChunkId);
            }

            // Background-trickle paces itself between batches so the live system is
            // never starved; the batch and nightly modes run flat out.
            if (options.Schedule == BackfillSchedule.BackgroundTrickle && offset + options.BatchSize < pending.Count)
            {
                await Task.Delay(_backoff(0), cancellationToken).ConfigureAwait(false);
            }
        }

        if (staged is not null)
        {
            // Cutover: one upsert swaps the whole shadow cohort into the live index.
            await store.UpsertAsync(staged, cancellationToken).ConfigureAwait(false);
        }

        return progress;
    }

    private async Task<List<EmbeddedChunk>> EmbedBatchWithRetryAsync(
        IEmbeddingService embedder,
        List<DocumentChunk> batch,
        BackfillOptions options,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var reembedded = new List<EmbeddedChunk>(batch.Count);
                foreach (var chunk in batch)
                {
                    reembedded.Add(await embedder.EmbedAsync(chunk, cancellationToken).ConfigureAwait(false));
                }

                return reembedded;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < options.MaxRetries)
            {
                // Transient embedding-API failure (a 429 / 5xx in production): back
                // off and retry the whole batch. The retry is safe because
                // re-embedding is a pure function of the chunk text.
                await Task.Delay(_backoff(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
