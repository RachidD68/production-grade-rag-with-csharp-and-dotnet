using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.FailureLabs.Broken;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.FailureLabs.Labs;

/// <summary>
/// Lab <c>orphans-after-restart</c> (Chapters 5 and 25). A three-paragraph handbook is
/// ingested, the ingestion process restarts, and then the source deletes the handbook.
/// The vector store outlives the process, as a real one does. Broken: the legacy
/// re-ingest over an in-memory chunk registry, re-created by the restart. Fixed: a
/// <see cref="FileDocumentRegistry"/> reopened from disk, then
/// <see cref="DocumentPublicationService.UnpublishAsync"/> and, after the grace period,
/// <see cref="DocumentPublicationService.CollectAsync"/>. Reference only.
/// </summary>
internal sealed class OrphansAfterRestartLab : IFailureLab
{
    public const string LabName = "orphans-after-restart";

    private const string Tenant = "contoso";
    private const string DocumentId = "handbook";
    private const string Generation = "g-20261119-001";
    private const string Handbook =
        "Working hours are 9 to 5.\n\nRemote work needs manager approval.\n\nBadges must be worn on site.";

    private static readonly PublicationOptions Publication = new() { CollectGracePeriod = TimeSpan.FromMinutes(5) };

    public string Name => LabName;

    public string Invariant => "After a restart, then a delete event, the document is not retrievable.";

    public Task<LabObservation> RunAsync(LabVariant variant, CancellationToken ct = default) =>
        variant == LabVariant.Broken ? RunBrokenAsync(ct) : RunFixedAsync(ct);

    private async Task<LabObservation> RunBrokenAsync(CancellationToken ct)
    {
        var embeddings = LabParts.Embeddings();
        var store = new InMemoryVectorStore("smartdocs");
        var source = new Dictionary<string, string>(StringComparer.Ordinal) { [DocumentId] = Handbook };
        Task<IReadOnlyList<DocumentChunk>> Rechunk(string id, CancellationToken _) =>
            Task.FromResult<IReadOnlyList<DocumentChunk>>(
                source.TryGetValue(id, out var text) ? LabParts.Paragraphs(id, Tenant, text) : []);

        // Process 1 ingests the handbook.
        var first = new LegacyReingestService(Rechunk, embeddings, store, new InMemoryIndexedChunkRegistry());
        await first.ReingestDocumentAsync(DocumentId, ct).ConfigureAwait(false);
        var before = await LabParts.RowsOfAsync(store, DocumentId, ct).ConfigureAwait(false);

        // Restart: process 2 starts with a new, empty registry. Then the source deletes the document.
        var second = new LegacyReingestService(Rechunk, embeddings, store, new InMemoryIndexedChunkRegistry());
        source.Remove(DocumentId);
        var outcome = await second.ReingestDocumentAsync(DocumentId, ct).ConfigureAwait(false);
        var after = await LabParts.RowsOfAsync(store, DocumentId, ct).ConfigureAwait(false);

        return Observe(LabVariant.Broken, RegistryDurability.Volatile, before, outcome.PriorVersionKnown, outcome.DeletedChunkIds.Count, after);
    }

    private async Task<LabObservation> RunFixedAsync(CancellationToken ct)
    {
        var clock = new LabClock(LabParts.Start);
        var embeddings = LabParts.Embeddings();
        var store = new InMemoryVectorStore("smartdocs__" + Generation);
        var folder = Path.Combine(Path.GetTempPath(), "smartdocs-failure-labs", Guid.NewGuid().ToString("N"));
        try
        {
            // Process 1 ingests the handbook through the durable registry.
            var registry = await FileDocumentRegistry.OpenWriterAsync(folder, clock, ct).ConfigureAwait(false);
            try
            {
                var publisher = new DocumentPublicationService(embeddings, store, registry, Generation, Publication, time: clock);
                await LabParts.PublishAsync(publisher, Tenant, DocumentId, 1, Handbook, ct).ConfigureAwait(false);
            }
            finally
            {
                await registry.DisposeAsync().ConfigureAwait(false);
            }
            var before = await LabParts.RowsOfAsync(store, DocumentId, ct).ConfigureAwait(false);

            // Restart: process 2 reopens the same folder. Then the source deletes the document.
            await using var reopened = await FileDocumentRegistry.OpenWriterAsync(folder, clock, ct).ConfigureAwait(false);
            var service = new DocumentPublicationService(embeddings, store, reopened, Generation, Publication, time: clock);
            var key = service.KeyOf(Tenant, DocumentId);
            var known = (await reopened.GetAsync(key, ct).ConfigureAwait(false))?.PublishedVersion is not null;

            await service.UnpublishAsync(key, ct).ConfigureAwait(false);
            clock.Advance(Publication.CollectGracePeriod + TimeSpan.FromMinutes(1));
            var collected = await service.CollectAsync(key, ct).ConfigureAwait(false);
            var after = await LabParts.RowsOfAsync(store, DocumentId, ct).ConfigureAwait(false);

            return Observe(LabVariant.Fixed, reopened.Durability, before, known, collected.DeletedStorageKeys.Count, after);
        }
        finally
        {
            TryDelete(folder);
        }
    }

    private LabObservation Observe(LabVariant variant, RegistryDurability durability, int before, bool priorKnown, int deleted, int after)
    {
        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["registryDurability"] = durability.ToString(),
            ["rowsBeforeRestart"] = LabParts.Count(before),
            ["priorVersionKnownAfterRestart"] = LabParts.Flag(priorKnown),
            ["deletedRows"] = LabParts.Count(deleted),
            ["rowsAfterDelete"] = LabParts.Count(after),
        };
        return new LabObservation(Name, variant, Invariant, InvariantHolds: before > 0 && after == 0, evidence);
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // A leftover temp folder is harmless; the next run uses a new one.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
