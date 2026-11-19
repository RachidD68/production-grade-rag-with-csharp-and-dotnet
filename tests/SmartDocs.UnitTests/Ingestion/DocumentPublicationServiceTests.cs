using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Retrieval.VectorStores;
using static SmartDocs.UnitTests.Ingestion.DocumentReingestServiceTests;
using static SmartDocs.UnitTests.Ingestion.RegistryFixtures;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>
/// Prepare, validate, publish, collect over one generation (Ch5, Ch25), on the durable file
/// registry where a restart matters.
/// </summary>
public sealed class DocumentPublicationServiceTests
{
    private const string Generation = "gen-0";
    private static readonly DateTimeOffset Start = new(2026, 11, 19, 8, 0, 0, TimeSpan.Zero);
    private static readonly PublicationOptions Options = new() { CollectGracePeriod = TimeSpan.FromMinutes(5) };

    private static DocumentChunk Chunk(string docId, int index, string text)
    {
        var meta = new DocumentMetadata(docId, "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk($"{docId}#{index}", docId, index, text, index * 10, index * 10 + text.Length, meta);
    }

    private static IReadOnlyList<DocumentChunk> Chunks(string docId, string version, int count) =>
        [.. Enumerable.Range(0, count).Select(i => Chunk(docId, i, $"{version}-{i}"))];

    private static async Task<List<DocumentChunk>> RowsAsync(InMemoryVectorStore store) =>
        [.. (await store.SearchAsync(new ReadOnlyMemory<float>([1f, 1f]), topK: 100)).Select(h => h.Chunk)];

    private static async Task<PublishOutcome> PublishAsync(
        DocumentPublicationService service, DocumentRevision revision, IReadOnlyList<DocumentChunk> chunks)
    {
        var prepared = await service.PrepareAsync(revision, chunks);
        var report = await service.ValidateAsync(prepared);
        Assert.True(report.IsValid, string.Join("; ", report.Problems));
        return await service.PublishAsync(prepared);
    }

    [Fact]
    public async Task After_a_restart_unpublish_and_collect_leave_zero_rows()
    {
        using var dir = new TempDirectory();
        var clock = new MutableTimeProvider(Start);
        var store = new InMemoryVectorStore();
        var key = Key();
        await using (var registry = await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock))
        {
            var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock);
            await PublishAsync(service, Revision(key, 1, "v1"), Chunks("doc-1", "v1", 4));
        }

        // The process restarts: only the file registry remembers which rows belong to doc-1.
        await using var reopened = await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock);
        var restarted = new DocumentPublicationService(new ControllableEmbedder(), store, reopened, Generation, Options, time: clock);
        var unpublished = await restarted.UnpublishAsync(key);
        clock.Advance(TimeSpan.FromMinutes(5));
        var collected = await restarted.CollectAsync(key);

        Assert.Null(unpublished.PublishedVersion);
        Assert.Equal(Revision(key, 1, "v1").Version, unpublished.PreviousVersion);
        Assert.Equal(4, collected.DeletedStorageKeys.Count);
        Assert.Empty(await RowsAsync(store));
        var record = await reopened.GetAsync(key);
        Assert.True(record!.Tombstoned);
        Assert.Equal(PublicationState.Collected, Assert.Single(record.Revisions).State);
    }

    [Fact]
    public async Task After_a_restart_a_shrink_from_four_to_two_chunks_leaves_no_orphan()
    {
        using var dir = new TempDirectory();
        var clock = new MutableTimeProvider(Start);
        var store = new InMemoryVectorStore();
        var key = Key();
        await using (var registry = await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock))
        {
            var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock);
            await PublishAsync(service, Revision(key, 1, "v1"), Chunks("doc-1", "v1", 4));
        }

        await using var reopened = await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock);
        var restarted = new DocumentPublicationService(new ControllableEmbedder(), store, reopened, Generation, Options, time: clock);
        var v2 = Revision(key, 2, "v2");
        var outcome = await PublishAsync(restarted, v2, Chunks("doc-1", "v2", 2));

        // Inside the grace period both versions are stored; only v2 is published.
        Assert.Equal(6, (await RowsAsync(store)).Count);
        Assert.Empty((await restarted.CollectAsync(key)).DeletedStorageKeys);

        clock.Advance(TimeSpan.FromMinutes(5));
        var collected = await restarted.CollectAsync(key);

        Assert.Equal(4, outcome.SupersededStorageKeys.Count);
        Assert.Equal(outcome.SupersededStorageKeys.OrderBy(k => k.ToString()), collected.DeletedStorageKeys.OrderBy(k => k.ToString()));
        var rows = await RowsAsync(store);
        Assert.Equal(["doc-1#0", "doc-1#1"], rows.Select(r => r.ChunkId).Order());
        Assert.All(rows, r => Assert.Equal(v2.Version, r.Metadata.DocumentVersion));
    }

    [Fact]
    public async Task An_embedding_failure_inside_prepare_leaves_the_published_version_untouched_and_searchable()
    {
        var store = new InMemoryVectorStore();
        var registry = new InMemoryDocumentRegistry();
        var embedder = new ControllableEmbedder();
        var service = new DocumentPublicationService(embedder, store, registry, Generation, Options);
        var key = Key();
        var v1 = Revision(key, 1, "v1");
        await PublishAsync(service, v1, Chunks("doc-1", "v1", 2));

        embedder.FailWith = new HttpRequestException("embedding provider down");
        await Assert.ThrowsAsync<HttpRequestException>(() => service.PrepareAsync(Revision(key, 2, "v2"), Chunks("doc-1", "v2", 3)));

        var record = await registry.GetAsync(key);
        Assert.Equal(v1.Version, record!.PublishedVersion);
        Assert.Equal(1, record.LastSourceSequence);
        var rows = await RowsAsync(store);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(v1.Version, r.Metadata.DocumentVersion));
    }

    [Fact]
    public async Task Prepared_rows_carry_every_stamp_and_sit_beside_the_published_rows()
    {
        var store = new InMemoryVectorStore();
        var service = new DocumentPublicationService(new ControllableEmbedder(), store, new InMemoryDocumentRegistry(), Generation, Options);
        var key = Key();
        await PublishAsync(service, Revision(key, 1, "v1"), Chunks("doc-1", "v1", 1));

        var v2 = Revision(key, 2, "v2", accessGroup: "hr-managers");
        var prepared = await service.PrepareAsync(v2, Chunks("doc-1", "v2", 1));

        var row = Assert.Single(prepared.Rows).Chunk;
        Assert.Equal(("tenant-a", "hr-managers", v2.Version, Generation),
            (row.Metadata.TenantId, row.Metadata.AccessGroup, row.Metadata.DocumentVersion, row.Metadata.IndexGeneration));
        Assert.Equal(new StorageKey("tenant-a", "doc-1#0", v2.Version), row.StorageKey);
        Assert.Equal(2, (await RowsAsync(store)).Count);
        Assert.False(prepared.IsNoOp);
    }

    [Fact]
    public async Task An_unchanged_fingerprint_is_a_no_op_with_no_embedding_and_no_observer_call()
    {
        var store = new InMemoryVectorStore();
        var registry = new InMemoryDocumentRegistry();
        var embedder = new ControllableEmbedder();
        var observer = new RecordingObserver();
        var service = new DocumentPublicationService(embedder, store, registry, Generation, Options, [observer]);
        var key = Key();
        await PublishAsync(service, Revision(key, 1, "same"), Chunks("doc-1", "same", 2));
        var embedCalls = embedder.BatchCalls;
        observer.Changes.Clear();

        // A new event (sequence 2) for the same content, parser and ACL stamps.
        var prepared = await service.PrepareAsync(Revision(key, 2, "same"), Chunks("doc-1", "same", 2));
        var outcome = await service.PublishAsync(prepared);

        Assert.True(prepared.IsNoOp);
        Assert.True(outcome.Unchanged);
        Assert.Equal(embedCalls, embedder.BatchCalls);
        Assert.Empty(observer.Changes);
        Assert.Equal(2, (await registry.GetAsync(key))!.LastSourceSequence);
        Assert.Equal(2, (await RowsAsync(store)).Count);
    }

    [Fact]
    public async Task An_acl_only_change_is_a_new_version_and_notifies_the_observers()
    {
        var registry = new InMemoryDocumentRegistry();
        var observer = new RecordingObserver();
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), registry, Generation, Options, [observer]);
        var key = Key();
        var open = Revision(key, 1, "text");
        await PublishAsync(service, open, Chunks("doc-1", "text", 1));
        observer.Changes.Clear();

        var restricted = Revision(key, 2, "text", accessGroup: "finance");
        var outcome = await PublishAsync(service, restricted, Chunks("doc-1", "text", 1));

        Assert.NotEqual(open.Version, restricted.Version);
        Assert.False(outcome.Unchanged);
        var change = Assert.Single(observer.Changes);
        Assert.Equal((restricted.Version, open.Version), (change.NewVersion, change.PreviousVersion));
        Assert.Equal([new StorageKey("tenant-a", "doc-1#0", open.Version)], change.SupersededStorageKeys);
    }

    [Fact]
    public async Task A_stale_or_duplicate_sequence_is_refused()
    {
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), new InMemoryDocumentRegistry(), Generation, Options);
        var key = Key();
        await PublishAsync(service, Revision(key, 5, "v5"), Chunks("doc-1", "v5", 1));

        var stale = await Assert.ThrowsAsync<StaleRevisionException>(() => service.PrepareAsync(Revision(key, 3, "v3"), Chunks("doc-1", "v3", 1)));
        await Assert.ThrowsAsync<StaleRevisionException>(() => service.PrepareAsync(Revision(key, 5, "other"), Chunks("doc-1", "other", 1)));

        Assert.Equal((3L, 5L), (stale.SourceSequence, stale.LastSourceSequence));
    }

    [Fact]
    public async Task A_retry_of_a_prepared_but_unpublished_revision_resumes_instead_of_being_stale()
    {
        var registry = new InMemoryDocumentRegistry();
        var store = new InMemoryVectorStore();
        var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options);
        var key = Key();
        var v1 = Revision(key, 1, "v1");
        _ = await service.PrepareAsync(v1, Chunks("doc-1", "v1", 2));   // the process dies before validate

        var outcome = await PublishAsync(service, v1, Chunks("doc-1", "v1", 2));

        Assert.Equal(v1.Version, outcome.PublishedVersion);
        Assert.Equal(2, (await RowsAsync(store)).Count);
    }

    [Fact]
    public async Task Validation_rejects_a_wrong_dimension_and_the_revision_cannot_be_published()
    {
        var registry = new InMemoryDocumentRegistry();
        var service = new DocumentPublicationService(new WrongDimensionEmbedder(), new InMemoryVectorStore(), registry, Generation, Options);
        var key = Key();
        var v1 = Revision(key, 1, "v1");

        var prepared = await service.PrepareAsync(v1, Chunks("doc-1", "v1", 1));
        var report = await service.ValidateAsync(prepared);

        Assert.False(report.IsValid);
        Assert.Contains(report.Problems, p => p.Contains("dimensions", StringComparison.Ordinal));
        Assert.Equal(PublicationState.Rejected, Assert.Single((await registry.GetAsync(key))!.Revisions).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PublishAsync(prepared));
    }

    private sealed class RecordingObserver : IPublicationObserver
    {
        public List<DocumentPublished> Changes { get; } = [];

        public ValueTask OnPublishedAsync(DocumentPublished change, CancellationToken cancellationToken = default)
        {
            Changes.Add(change);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Claims 3 dimensions but returns 2-dimensional vectors.</summary>
    private sealed class WrongDimensionEmbedder : SmartDocs.Core.Abstractions.IEmbeddingService
    {
        private readonly ControllableEmbedder _inner = new();

        public string EmbeddingModel => "stub";
        public int Dimensions => 3;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default) =>
            _inner.EmbedAsync(chunk, cancellationToken);

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            _inner.EmbedQueryAsync(query, cancellationToken);

        public IAsyncEnumerable<EmbeddedChunk> EmbedAsync(IAsyncEnumerable<DocumentChunk> chunks, CancellationToken cancellationToken = default) =>
            _inner.EmbedAsync(chunks, cancellationToken);
    }
}
