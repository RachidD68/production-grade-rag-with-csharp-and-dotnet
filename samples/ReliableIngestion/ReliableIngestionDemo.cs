using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Persistence;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Retrieval.VectorStores;

namespace RagInDotNet.Samples.ReliableIngestion;

/// <summary>What the document-scope half observed (Chapter 5).</summary>
/// <param name="FirstVersion">The handbook's first published version.</param>
/// <param name="SecondVersion">The handbook's version after the edit.</param>
/// <param name="FirstVersionStateAfterCollect">The first revision's state once collect has run.</param>
/// <param name="RepeatWasNoOp">The same content under a newer sequence embedded and wrote nothing.</param>
/// <param name="StaleEventRefused">An event with an older sequence was refused.</param>
/// <param name="DeletedInsideGracePeriod">Rows collect deleted inside the grace period (none).</param>
/// <param name="DeletedAfterGracePeriod">Rows collect deleted once the grace period had passed.</param>
/// <param name="HandbookRowsAfterCollect">The handbook's rows left in the store.</param>
/// <param name="RecordAfterRestart">The handbook's record, read from a writer reopened on the same folder.</param>
/// <param name="PublishedVersionSeenByReader">What a lock-free reader read while the writer held the lock.</param>
/// <param name="SecondWriterRefused">A second writer on the folder failed fast.</param>
internal sealed record DocumentLifecycleFacts(
    string FirstVersion,
    string SecondVersion,
    PublicationState FirstVersionStateAfterCollect,
    bool RepeatWasNoOp,
    bool StaleEventRefused,
    int DeletedInsideGracePeriod,
    int DeletedAfterGracePeriod,
    int HandbookRowsAfterCollect,
    DocumentRecord RecordAfterRestart,
    string? PublishedVersionSeenByReader,
    bool SecondWriterRefused);

/// <summary>What the generation-scope half observed (Chapter 25).</summary>
/// <param name="FirstGeneration">The first generation's id.</param>
/// <param name="SecondGeneration">The rebuilt generation's id.</param>
/// <param name="StalePublishRefused">A publisher that expected an unset pointer lost the compare-and-swap.</param>
/// <param name="ActiveAfterStalePublish">The active generation after that refusal.</param>
/// <param name="ActiveAfterPublish">The active generation after the real publish.</param>
/// <param name="FirstStateAfterPublish">The first generation's state once the second is published.</param>
/// <param name="ErasedRowsInActiveAfterErasure">The erased document's rows left in the active generation.</param>
/// <param name="ErasedRowsInRetiredBeforeRollback">The erased document's rows still in the retired generation.</param>
/// <param name="ErasedRowsAfterRollback">The erased document's rows in the generation the rollback activated.</param>
/// <param name="ActiveAfterRollback">The active generation after the rollback.</param>
/// <param name="CollectOfActiveRefused">Collect refused the active generation.</param>
/// <param name="CollectInsideRetentionRefused">Collect refused a retired generation inside its retention period.</param>
/// <param name="SecondStateAfterCollect">The rebuilt generation's state after the collect.</param>
/// <param name="SecondIndexDropped">Its physical index no longer opens.</param>
internal sealed record GenerationLifecycleFacts(
    string FirstGeneration,
    string SecondGeneration,
    bool StalePublishRefused,
    string? ActiveAfterStalePublish,
    string? ActiveAfterPublish,
    IndexGenerationState FirstStateAfterPublish,
    int ErasedRowsInActiveAfterErasure,
    int ErasedRowsInRetiredBeforeRollback,
    int ErasedRowsAfterRollback,
    string? ActiveAfterRollback,
    bool CollectOfActiveRefused,
    bool CollectInsideRetentionRefused,
    IndexGenerationState SecondStateAfterCollect,
    bool SecondIndexDropped);

/// <summary>The printed narrative and the facts the tests check.</summary>
internal sealed record IngestionReport(IReadOnlyList<string> Lines, DocumentLifecycleFacts Documents, GenerationLifecycleFacts Generations);

/// <summary>
/// One lifecycle, two scopes. The document scope runs prepare → validate → publish →
/// collect inside one generation, against a durable <see cref="FileDocumentRegistry"/>.
/// The generation scope builds whole indexes and moves an active pointer:
/// Discovered → Preparing → Validating → Ready → Published → Retired → Collected, with a
/// compare-and-swap publish, a rollback that re-applies erasures first, and a collect
/// that waits for the retention period.
/// </summary>
/// <remarks>
/// Every registry, the pointer and the erasure log are files under the work folder. The
/// vector stores are in memory (one per generation), so a "restart" here reopens the
/// registry only; the registry is the durable part of the design. The clock is a
/// <see cref="SampleClock"/>, so grace and retention periods pass without waiting.
/// </remarks>
internal static class ReliableIngestionDemo
{
    public const string Tenant = "contoso";

    private static readonly ParserIdentity Parser = new("markdown-frontmatter", "2.0.0");
    private static readonly DateTimeOffset Start = new(2026, 11, 19, 9, 0, 0, TimeSpan.Zero);
    private static readonly PublicationOptions Publication = new() { CollectGracePeriod = TimeSpan.FromMinutes(5) };
    private static readonly GenerationLifecycleOptions Lifecycle = new() { RetentionPeriod = TimeSpan.FromHours(24) };

    private static readonly IndexGenerationSpec FirstSpec = new(
        new EmbeddingProfile(HashingEmbeddingGenerator.ModelId, HashingEmbeddingGenerator.Dimensions, "cosine"),
        ChunkerId: "paragraph", Parsers: [Parser], IndexFormatVersion: "in-memory/flat/v1", Reason: "first build");

    private static readonly IndexGenerationSpec SecondSpec = FirstSpec with { Reason = "rebuild: same model, new format version", IndexFormatVersion = "in-memory/flat/v2" };

    // The handbook shrinks from four paragraphs to two: collect must leave no orphan row.
    private const string HandbookV1 =
        "Working hours are 9 to 5.\n\nRemote work needs manager approval.\n\nExpenses are filed monthly.\n\nBadges must be worn on site.";
    private const string HandbookV2 =
        "Working hours are flexible between 7 and 7.\n\nRemote work is allowed three days a week.";
    private const string LeavePolicy = "Employees accrue twenty paid vacation days per year.\n\nUnused days roll over up to ten.";
    private const string Review = "Performance review for employee E123: exceeds expectations.";

    /// <summary>The steps a test can fail the run at (see <c>RunAsync(string, Action{string}?, CancellationToken)</c>).</summary>
    internal static class Checkpoints
    {
        /// <summary>The three documents are published in the first generation.</summary>
        public const string DocumentsPublished = "documents-published";

        /// <summary>The document registry writer has been reopened after the restart.</summary>
        public const string WriterReopened = "writer-reopened";
    }

    public static Task<IngestionReport> RunAsync(string workDirectory, CancellationToken cancellationToken = default) =>
        RunAsync(workDirectory, checkpoint: null, cancellationToken);

    /// <summary>
    /// The demo, with <paramref name="checkpoint"/> called at each <see cref="Checkpoints"/>
    /// step: a test throws from it to check that a failed run releases every file it holds.
    /// </summary>
    internal static async Task<IngestionReport> RunAsync(
        string workDirectory, Action<string>? checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workDirectory);
        if (Directory.Exists(workDirectory) && Directory.EnumerateFileSystemEntries(workDirectory).Any())
        {
            throw new InvalidOperationException(
                $"'{Path.GetFullPath(workDirectory)}' already holds files; the sample needs an empty folder so every registry starts empty.");
        }
        var lines = new List<string>();
        var clock = new SampleClock(Start);
        var embeddings = new EmbeddingService(
            new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId, HashingEmbeddingGenerator.Dimensions,
            NullLogger<EmbeddingService>.Instance, EmbeddingPrompt.None);
        var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));

        var documentsDir = Path.Combine(workDirectory, "documents");
        // The writer is reopened after the "restart" below, so it is disposed in a finally
        // rather than by await using: a failure anywhere releases registry.lock.
        var documents = await FileDocumentRegistry.OpenWriterAsync(documentsDir, clock, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var generations = await FileIndexGenerationRegistry
                .OpenWriterAsync(Path.Combine(workDirectory, "generations"), "smartdocs", clock, cancellationToken: cancellationToken).ConfigureAwait(false);
            var pointer = new FileActiveGenerationPointer(Path.Combine(workDirectory, "pointer"));
            await using var erasures = await FileErasureTombstoneLog
                .OpenAsync(Path.Combine(workDirectory, "erasures"), cancellationToken: cancellationToken).ConfigureAwait(false);

            IndexGenerationLifecycle NewLifecycle(IDocumentRegistry registry) =>
                new(generations, pointer, provisioner, erasures, registry, options: Lifecycle, time: clock);

            // ---------------- Part 1: the document scope (Chapter 5) ----------------
            lines.Add("== Part 1: one document, prepare -> validate -> publish -> collect ==");
            var lifecycle = NewLifecycle(documents);
            var g1 = await lifecycle.DiscoverAsync(FirstSpec, cancellationToken).ConfigureAwait(false);
            (g1, var g1Store) = await lifecycle.BeginPreparingAsync(g1.Id, cancellationToken).ConfigureAwait(false);
            lines.Add($"generation {g1.Id} is {g1.State}; its physical index is {g1.PhysicalIndexName}");
            var g1Docs = new DocumentPublicationService(embeddings, g1Store, documents, g1.Id, Publication, time: clock);

            var v1 = await IngestAsync(g1Docs, "handbook", 1, HandbookV1, lines, cancellationToken).ConfigureAwait(false);
            await IngestAsync(g1Docs, "leave-policy", 1, LeavePolicy, lines, cancellationToken).ConfigureAwait(false);
            await IngestAsync(g1Docs, "review-e123", 1, Review, lines, cancellationToken).ConfigureAwait(false);
            checkpoint?.Invoke(Checkpoints.DocumentsPublished);

            var repeat = await g1Docs.PrepareAsync(Revision("handbook", 2, HandbookV1), Chunks("handbook", HandbookV1), cancellationToken).ConfigureAwait(false);
            lines.Add($"handbook seq 2 (same bytes): prepare -> IsNoOp={repeat.IsNoOp} (fingerprint {repeat.Revision.Version} is already published; nothing embedded)");

            var v2 = await IngestAsync(g1Docs, "handbook", 3, HandbookV2, lines, cancellationToken).ConfigureAwait(false);
            var handbookKey = g1Docs.KeyOf(Tenant, "handbook");
            var early = await g1Docs.CollectAsync(handbookKey, cancellationToken).ConfigureAwait(false);
            lines.Add($"collect at once: {early.DeletedStorageKeys.Count} row(s) deleted (the grace period of {Publication.CollectGracePeriod.TotalMinutes:0} min protects in-flight requests)");
            clock.Advance(TimeSpan.FromMinutes(6));
            var late = await g1Docs.CollectAsync(handbookKey, cancellationToken).ConfigureAwait(false);
            lines.Add($"collect 6 min later: {late.DeletedStorageKeys.Count} row(s) deleted: {string.Join(", ", late.DeletedStorageKeys)}");
            var handbookRows = await RowsOfAsync(g1Store, "handbook", cancellationToken).ConfigureAwait(false);
            lines.Add($"handbook rows left in {g1.Id}: {handbookRows}");

            bool stale;
            try
            {
                await g1Docs.PrepareAsync(Revision("handbook", 2, HandbookV1 + "\n\nLate edit."), Chunks("handbook", HandbookV1 + "\n\nLate edit."), cancellationToken)
                    .ConfigureAwait(false);
                stale = false;
            }
            catch (StaleRevisionException ex)
            {
                stale = true;
                lines.Add($"a late event, seq 2 after seq 3: refused ({ex.Message})");
            }

            // Restart: the writer goes away and comes back; the registry is on disk.
            bool secondWriterRefused;
            try
            {
                await using var second = await FileDocumentRegistry.OpenWriterAsync(documentsDir, clock, cancellationToken).ConfigureAwait(false);
                secondWriterRefused = false;
            }
            catch (IOException)
            {
                secondWriterRefused = true;
                lines.Add("a second writer on the same folder: refused (one writer holds registry.lock)");
            }
            string? seenByReader;
            await using (var reader = await FileDocumentRegistryReader.OpenAsync(documentsDir, TimeSpan.Zero, clock, cancellationToken).ConfigureAwait(false))
            {
                seenByReader = (await reader.GetAsync(handbookKey, cancellationToken).ConfigureAwait(false))?.PublishedVersion;
                lines.Add($"a lock-free reader, while the writer holds the lock, reads handbook -> {seenByReader}");
            }
            await documents.DisposeAsync().ConfigureAwait(false);
            documents = await FileDocumentRegistry.OpenWriterAsync(documentsDir, clock, cancellationToken).ConfigureAwait(false);
            checkpoint?.Invoke(Checkpoints.WriterReopened);
            var afterRestart = await documents.GetAsync(handbookKey, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The handbook record did not survive the restart.");
            lines.Add($"after a restart: handbook published={afterRestart.PublishedVersion}, last sequence={afterRestart.LastSourceSequence}, "
                + $"revisions=[{string.Join(", ", afterRestart.Revisions.Select(r => $"{r.Revision.Version}:{r.State}"))}]");
            var firstState = afterRestart.Revisions.Single(r => r.Revision.Version == v1).State;

            var documentFacts = new DocumentLifecycleFacts(
                v1, v2, firstState, repeat.IsNoOp, stale, early.DeletedStorageKeys.Count, late.DeletedStorageKeys.Count, handbookRows,
                afterRestart, seenByReader, secondWriterRefused);

            // ---------------- Part 2: the generation scope (Chapter 25) ----------------
            lines.Add(string.Empty);
            lines.Add("== Part 2: whole generations, publish (CAS) -> rebuild -> erasure -> rollback -> collect ==");
            lifecycle = NewLifecycle(documents);
            g1 = await lifecycle.ValidateAsync(g1.Id, cancellationToken).ConfigureAwait(false);
            lines.Add($"validate {g1.Id}: {g1.State} ({g1.Validation!.DocumentCount} documents, {g1.Validation.ChunkCount} chunks)");
            g1 = await lifecycle.PublishAsync(g1.Id, expectedActive: null, cancellationToken).ConfigureAwait(false);
            var activeG1 = await pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
            lines.Add($"publish {g1.Id} (expected pointer: unset): {g1.State}; pointer -> {activeG1?.GenerationId}");

            var g2 = await lifecycle.DiscoverAsync(SecondSpec, cancellationToken).ConfigureAwait(false);
            (g2, var g2Store) = await lifecycle.BeginPreparingAsync(g2.Id, cancellationToken).ConfigureAwait(false);
            var g2Docs = new DocumentPublicationService(embeddings, g2Store, documents, g2.Id, Publication, time: clock);
            foreach (var (id, text, seq) in new[] { ("handbook", HandbookV2, 3L), ("leave-policy", LeavePolicy, 1L), ("review-e123", Review, 1L) })
            {
                await IngestAsync(g2Docs, id, seq, text, lines: null, cancellationToken).ConfigureAwait(false);
            }
            g2 = await lifecycle.ValidateAsync(g2.Id, cancellationToken).ConfigureAwait(false);
            lines.Add($"rebuild {g2.Id} ({SecondSpec.Reason}): prepare + validate -> {g2.State}");

            bool stalePublish;
            try
            {
                await lifecycle.PublishAsync(g2.Id, expectedActive: null, cancellationToken).ConfigureAwait(false);
                stalePublish = false;
            }
            catch (PublishConflictException ex)
            {
                stalePublish = true;
                lines.Add($"a publisher that still expects an unset pointer: refused ({ex.Message})");
            }
            var afterStale = (await pointer.ReadAsync(cancellationToken).ConfigureAwait(false))?.GenerationId;
            lines.Add($"pointer after the refused publish -> {afterStale}");

            g2 = await lifecycle.PublishAsync(g2.Id, activeG1, cancellationToken).ConfigureAwait(false);
            var activeG2 = await pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
            g1 = await generations.GetAsync(g1.Id, cancellationToken).ConfigureAwait(false) ?? g1;
            var firstStateAfterPublish = g1.State;
            lines.Add($"publish {g2.Id} (expected pointer: {activeG1?.GenerationId}): pointer -> {activeG2?.GenerationId}; {g1.Id} is {g1.State}");

            // GDPR erasure of review-e123, applied to the active generation only. The retired
            // generation still holds the text; the tombstone log is what protects it.
            var sequence = await erasures.AppendAsync(
                new ErasureTombstone(0, "receipt-e123-001", Tenant, "review-e123", [], clock.GetUtcNow()), cancellationToken).ConfigureAwait(false);
            await EraseFromAsync(g2Docs, documents, g2Store, "review-e123", cancellationToken).ConfigureAwait(false);
            var activeRows = await RowsOfAsync(g2Store, "review-e123", cancellationToken).ConfigureAwait(false);
            g1Store = provisioner.Open(g1);
            var retiredRows = await RowsOfAsync(g1Store, "review-e123", cancellationToken).ConfigureAwait(false);
            lines.Add($"erasure of review-e123 (tombstone #{sequence}): {activeRows} row(s) left in {g2.Id}, but {retiredRows} row(s) still in retired {g1.Id}");

            g1 = await lifecycle.RollbackAsync(g1.Id, activeG2!.Value, cancellationToken).ConfigureAwait(false);
            var activeAfterRollback = await pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
            var rowsAfterRollback = await RowsOfAsync(g1Store, "review-e123", cancellationToken).ConfigureAwait(false);
            lines.Add($"rollback to {g1.Id}: erasures re-applied first (watermark {g1.ErasureWatermark}); pointer -> {activeAfterRollback?.GenerationId}; "
                + $"review-e123 rows in {g1.Id}: {rowsAfterRollback}");

            var collectActive = await RefusedAsync(() => lifecycle.CollectAsync(g1.Id, cancellationToken)).ConfigureAwait(false);
            lines.Add($"collect {g1.Id}: {(collectActive is null ? "allowed" : "refused (" + collectActive + ")")}");
            var collectEarly = await RefusedAsync(() => lifecycle.CollectAsync(g2.Id, cancellationToken)).ConfigureAwait(false);
            lines.Add($"collect {g2.Id} at once: {(collectEarly is null ? "allowed" : "refused (" + collectEarly + ")")}");
            clock.Advance(Lifecycle.RetentionPeriod + TimeSpan.FromHours(1));
            g2 = await lifecycle.CollectAsync(g2.Id, cancellationToken).ConfigureAwait(false);
            var dropped = await RefusedAsync(() => Task.FromResult(provisioner.Open(g2))).ConfigureAwait(false) is not null;
            lines.Add($"collect {g2.Id} after {(Lifecycle.RetentionPeriod + TimeSpan.FromHours(1)).TotalHours:0} h: {g2.State}; physical index dropped: {dropped}");
            lines.Add($"history of {g2.Id}: {string.Join(" -> ", g2.History.Take(1).Select(h => h.From).Concat(g2.History.Select(h => h.To)))}");

            var generationFacts = new GenerationLifecycleFacts(
                g1.Id, g2.Id, stalePublish, afterStale, activeG2?.GenerationId,
                firstStateAfterPublish,
                activeRows, retiredRows, rowsAfterRollback, activeAfterRollback?.GenerationId,
                collectActive is not null, collectEarly is not null, g2.State, dropped);
            return new IngestionReport(lines, documentFacts, generationFacts);
        }
        finally
        {
            await documents.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<string> IngestAsync(
        DocumentPublicationService service, string documentId, long sequence, string text, List<string>? lines, CancellationToken cancellationToken)
    {
        var prepared = await service.PrepareAsync(Revision(documentId, sequence, text), Chunks(documentId, text), cancellationToken).ConfigureAwait(false);
        var report = await service.ValidateAsync(prepared, cancellationToken).ConfigureAwait(false);
        if (!report.IsValid)
        {
            throw new InvalidOperationException($"'{documentId}' failed validation: {string.Join("; ", report.Problems)}");
        }
        var outcome = await service.PublishAsync(prepared, cancellationToken).ConfigureAwait(false);
        var superseded = outcome.PreviousVersion is { } previous
            ? string.Create(CultureInfo.InvariantCulture, $" (supersedes {previous}, {outcome.SupersededStorageKeys.Count} rows to collect)")
            : string.Empty;
        lines?.Add(string.Create(CultureInfo.InvariantCulture,
            $"{documentId} seq {sequence}: prepare ({prepared.Rows.Count} chunk(s)) -> validate -> publish {outcome.PublishedVersion}{superseded}"));
        return prepared.Revision.Version;
    }

    // Erasure of one document in ONE generation: delete every row of every revision, then tombstone it.
    private static async Task EraseFromAsync(
        DocumentPublicationService service, FileDocumentRegistry registry, IVectorStore store, string documentId, CancellationToken cancellationToken)
    {
        var key = service.KeyOf(Tenant, documentId);
        await service.UnpublishAsync(key, cancellationToken).ConfigureAwait(false);
        var record = await registry.GetAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"'{documentId}' is not registered in '{key.IndexGeneration}'.");
        await store.DeleteByStorageKeyAsync([.. record.Revisions.SelectMany(r => r.Chunks).Select(c => c.StorageKey)], cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string?> RefusedAsync<T>(Func<Task<T>> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    private static async Task<int> RowsOfAsync(IVectorStore store, string documentId, CancellationToken cancellationToken)
    {
        var probe = new float[HashingEmbeddingGenerator.Dimensions];
        Array.Fill(probe, 1f);
        var rows = await store.SearchAsync(probe, 1000, MetadataFilter.Where(m => m.Id == documentId), cancellationToken).ConfigureAwait(false);
        return rows.Count;
    }

    private static DocumentRevision Revision(string documentId, long sequence, string text)
    {
        var sha = ContentHash.Sha256Hex(text);
        return new DocumentRevision(
            Tenant, documentId, sequence,
            RevisionFingerprint.VersionOf(sha, Parser, Tenant, accessGroup: null, "Internal"),
            sha, $"docs/{documentId}.md", Parser, AccessGroup: null, ConfidentialityLevel: "Internal", ObservedUtc: Start);
    }

    private static List<DocumentChunk> Chunks(string documentId, string text)
    {
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "SmartDocs",
            new DateOnly(2026, 11, 1), documentId);
        var chunks = new List<DocumentChunk>();
        var offset = 0;
        foreach (var paragraph in text.Split("\n\n"))
        {
            var start = text.IndexOf(paragraph, offset, StringComparison.Ordinal);
            chunks.Add(new DocumentChunk($"{documentId}#{chunks.Count}", documentId, chunks.Count, paragraph, start, start + paragraph.Length, metadata));
            offset = start + paragraph.Length;
        }
        return chunks;
    }
}
