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

    [Fact]
    public async Task Prepare_refuses_a_chunk_that_carries_another_tenant_before_anything_is_embedded()
    {
        var store = new InMemoryVectorStore();
        var registry = new InMemoryDocumentRegistry();
        var embedder = new ControllableEmbedder();
        var service = new DocumentPublicationService(embedder, store, registry, Generation, Options);
        var tenantB = Key(tenant: "tenant-b");
        var chunk = Chunk("doc-1", 0, "tenant A secret");
        DocumentChunk[] tenantAText = [chunk with { Metadata = chunk.Metadata with { TenantId = "tenant-a" } }];

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PrepareAsync(Revision(tenantB, 1, "v1"), tenantAText));

        Assert.Contains("tenant-a", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, embedder.BatchCalls);
        Assert.Empty(await RowsAsync(store));
        Assert.Null(await registry.GetAsync(tenantB));
    }

    [Theory]
    [InlineData(null, "finance")]
    [InlineData("hr-managers", "finance")]
    public async Task Prepare_refuses_a_chunk_that_carries_another_access_group(string? revisionGroup, string chunkGroup)
    {
        var store = new InMemoryVectorStore();
        var embedder = new ControllableEmbedder();
        var service = new DocumentPublicationService(embedder, store, new InMemoryDocumentRegistry(), Generation, Options);
        var chunk = Chunk("doc-1", 0, "text");
        DocumentChunk[] chunks = [chunk with { Metadata = chunk.Metadata with { AccessGroup = chunkGroup } }];

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PrepareAsync(Revision(Key(), 1, "v1", accessGroup: revisionGroup), chunks));

        Assert.Equal(0, embedder.BatchCalls);
        Assert.Empty(await RowsAsync(store));
    }

    [Fact]
    public async Task Prepare_accepts_a_chunk_already_stamped_with_the_revisions_tenant_and_group()
    {
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), new InMemoryDocumentRegistry(), Generation, Options);
        var chunk = Chunk("doc-1", 0, "text");
        DocumentChunk[] chunks = [chunk with { Metadata = chunk.Metadata with { TenantId = "tenant-a", AccessGroup = "finance" } }];

        var prepared = await service.PrepareAsync(Revision(Key(), 1, "v1", accessGroup: "finance"), chunks);

        Assert.True((await service.ValidateAsync(prepared)).IsValid);
    }

    [Fact]
    public async Task Publishing_an_older_validated_revision_after_a_newer_one_is_refused_as_stale()
    {
        var registry = new InMemoryDocumentRegistry();
        var observer = new RecordingObserver();
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), registry, Generation, Options, [observer]);
        var key = Key();
        var v5 = await service.PrepareAsync(Revision(key, 5, "v5"), Chunks("doc-1", "v5", 1));
        Assert.True((await service.ValidateAsync(v5)).IsValid);
        var v6Revision = Revision(key, 6, "v6", accessGroup: "finance");
        var v6 = await service.PrepareAsync(v6Revision, Chunks("doc-1", "v6", 1));
        Assert.True((await service.ValidateAsync(v6)).IsValid);
        await service.PublishAsync(v6);
        observer.Changes.Clear();

        var stale = await Assert.ThrowsAsync<StaleRevisionException>(() => service.PublishAsync(v5));

        Assert.Equal((5L, 6L), (stale.SourceSequence, stale.LastSourceSequence));
        var record = await registry.GetAsync(key);
        Assert.Equal(v6Revision.Version, record!.PublishedVersion);
        Assert.Equal(PublicationState.Published, record.Revisions.Single(r => r.Revision.Version == v6Revision.Version).State);
        Assert.Empty(observer.Changes);
    }

    [Fact]
    public async Task Publishing_a_revision_overtaken_by_an_unchanged_event_is_refused_as_stale()
    {
        var registry = new InMemoryDocumentRegistry();
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), registry, Generation, Options);
        var key = Key();
        var v4 = Revision(key, 4, "v4");
        await PublishAsync(service, v4, Chunks("doc-1", "v4", 1));
        var v5 = await service.PrepareAsync(Revision(key, 5, "v5"), Chunks("doc-1", "v5", 1));
        Assert.True((await service.ValidateAsync(v5)).IsValid);

        // Sequence 6 says the source is back to v4's content: an acknowledged no-op.
        Assert.True((await service.PrepareAsync(Revision(key, 6, "v4"), Chunks("doc-1", "v4", 1))).IsNoOp);

        await Assert.ThrowsAsync<StaleRevisionException>(() => service.PublishAsync(v5));
        Assert.Equal(v4.Version, (await registry.GetAsync(key))!.PublishedVersion);
    }

    [Fact]
    public async Task Two_concurrent_publishes_of_the_same_revision_have_exactly_one_winner()
    {
        var registry = new GatedRegistry(new InMemoryDocumentRegistry(), gatedPublishes: 2);
        var observer = new RecordingObserver();
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), registry, Generation, Options, [observer]);
        var key = Key();
        var v1 = Revision(key, 1, "v1");
        var prepared = await service.PrepareAsync(v1, Chunks("doc-1", "v1", 1));
        Assert.True((await service.ValidateAsync(prepared)).IsValid);

        // Both read the same registry revision before either writes.
        var outcomes = await Task.WhenAll(
            Task.Run(() => service.PublishAsync(prepared)),
            Task.Run(() => service.PublishAsync(prepared)));

        Assert.Equal(2, registry.PublishCalls);
        Assert.Equal(1, registry.PublishConflicts);
        Assert.Single(outcomes, o => !o.Unchanged);
        Assert.Single(outcomes, o => o.Unchanged);
        Assert.Single(observer.Changes);
        Assert.Equal(v1.Version, (await registry.GetAsync(key))!.PublishedVersion);
    }

    [Fact]
    public async Task Two_concurrent_publishes_of_different_revisions_leave_the_newest_published()
    {
        var registry = new InMemoryDocumentRegistry();
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), registry, Generation, Options);
        var key = Key();
        var v5 = await service.PrepareAsync(Revision(key, 5, "v5"), Chunks("doc-1", "v5", 1));
        Assert.True((await service.ValidateAsync(v5)).IsValid);
        var v6 = await service.PrepareAsync(Revision(key, 6, "v6"), Chunks("doc-1", "v6", 1));
        Assert.True((await service.ValidateAsync(v6)).IsValid);

        var older = Task.Run(() => service.PublishAsync(v5));
        var newer = Task.Run(() => service.PublishAsync(v6));

        await Assert.ThrowsAsync<StaleRevisionException>(() => older);
        Assert.False((await newer).Unchanged);
        Assert.Equal(v6.Revision.Version, (await registry.GetAsync(key))!.PublishedVersion);
    }

    [Fact]
    public async Task Collect_removes_a_prepared_revision_that_a_newer_sequence_overtook()
    {
        var clock = new MutableTimeProvider(Start);
        var store = new InMemoryVectorStore();
        var registry = new InMemoryDocumentRegistry(clock);
        var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock);
        var key = Key();
        var v4 = Revision(key, 4, "v4");
        await PublishAsync(service, v4, Chunks("doc-1", "v4", 1));
        var v5 = await service.PrepareAsync(Revision(key, 5, "v5"), Chunks("doc-1", "v5", 2));
        Assert.True((await service.ValidateAsync(v5)).IsValid);
        Assert.True((await service.PrepareAsync(Revision(key, 6, "v4"), Chunks("doc-1", "v4", 1))).IsNoOp);

        clock.Advance(TimeSpan.FromMinutes(5));
        var collected = await service.CollectAsync(key);

        Assert.Equal(2, collected.DeletedStorageKeys.Count);
        Assert.All(await RowsAsync(store), r => Assert.Equal(v4.Version, r.Metadata.DocumentVersion));
        Assert.Equal(PublicationState.Collected,
            (await registry.GetAsync(key))!.Revisions.Single(r => r.Revision.SourceSequence == 5).State);
    }

    [Fact]
    public async Task Collect_removes_a_prepared_revision_of_a_tombstoned_document()
    {
        var clock = new MutableTimeProvider(Start);
        var store = new InMemoryVectorStore();
        var registry = new InMemoryDocumentRegistry(clock);
        var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock);
        var key = Key();
        _ = await service.PrepareAsync(Revision(key, 1, "v1"), Chunks("doc-1", "v1", 2));   // never published
        await service.UnpublishAsync(key);

        clock.Advance(TimeSpan.FromMinutes(5));
        var collected = await service.CollectAsync(key);

        Assert.Equal(2, collected.DeletedStorageKeys.Count);
        Assert.Empty(await RowsAsync(store));
        Assert.Equal(PublicationState.Collected, Assert.Single((await registry.GetAsync(key))!.Revisions).State);
    }

    [Fact]
    public async Task A_revision_validated_before_an_unpublish_is_refused_at_publish()
    {
        foreach (var file in new[] { false, true })
        {
            using var dir = new TempDirectory();
            var clock = new MutableTimeProvider(Start);
            var store = new InMemoryVectorStore();
            await using var fileRegistry = file ? await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock) : null;
            IDocumentRegistry registry = fileRegistry ?? (IDocumentRegistry)new InMemoryDocumentRegistry(clock);
            var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock);
            var key = Key();
            var prepared = await service.PrepareAsync(Revision(key, 1, "v1"), Chunks("doc-1", "v1", 2));
            Assert.True((await service.ValidateAsync(prepared)).IsValid);

            await service.UnpublishAsync(key);   // a delete or an erasure overtakes the pending revision

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PublishAsync(prepared));
            var record = (await registry.GetAsync(key))!;
            Assert.True(record.Tombstoned);
            Assert.Null(record.PublishedVersion);
            Assert.Equal(PublicationState.Rejected, Assert.Single(record.Revisions).State);
        }
    }

    [Fact]
    public async Task A_document_recreated_after_an_unpublish_publishes_and_is_not_collected()
    {
        var clock = new MutableTimeProvider(Start);
        var store = new InMemoryVectorStore();
        var registry = new InMemoryDocumentRegistry(clock);
        var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock);
        var key = Key();
        await PublishAsync(service, Revision(key, 1, "v1"), Chunks("doc-1", "v1", 1));
        await service.UnpublishAsync(key);

        var recreated = await service.PrepareAsync(Revision(key, 2, "v2"), Chunks("doc-1", "v2", 1));
        clock.Advance(TimeSpan.FromMinutes(5));
        await service.CollectAsync(key);   // must not take the new, still pending revision
        Assert.True((await service.ValidateAsync(recreated)).IsValid);
        var outcome = await service.PublishAsync(recreated);

        Assert.Equal(Revision(key, 2, "v2").Version, outcome.PublishedVersion);
        Assert.All(await RowsAsync(store), r => Assert.Equal(Revision(key, 2, "v2").Version, r.Metadata.DocumentVersion));
        Assert.Single(await RowsAsync(store));
    }

    [Fact]
    public async Task Collect_never_marks_a_revision_prepared_again_meanwhile_as_collected()
    {
        var clock = new MutableTimeProvider(Start);
        var registry = new InMemoryDocumentRegistry(clock);
        DocumentPublicationService? service = null;
        var key = Key();
        PreparedDocument? reverted = null;
        var store = new HookedDeleteStore(new InMemoryVectorStore())
        {
            // Between Collect's read and its delete, the content reverts to A: the same
            // version, so the same storage keys, prepared again.
            BeforeDelete = async () => reverted ??= await service!.PrepareAsync(Revision(key, 3, "A"), Chunks("doc-1", "A", 1)),
        };
        service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock);
        var a = Revision(key, 1, "A");
        await PublishAsync(service, a, Chunks("doc-1", "A", 1));
        await PublishAsync(service, Revision(key, 2, "B"), Chunks("doc-1", "B", 1));
        clock.Advance(TimeSpan.FromMinutes(5));

        await service.CollectAsync(key);

        Assert.NotNull(reverted);
        var entry = (await registry.GetAsync(key))!.Revisions.Single(r => r.Revision.Version == a.Version);
        Assert.Equal(3, entry.Revision.SourceSequence);
        // Its rows were deleted under it: neither collected nor publishable as if complete.
        Assert.Equal(PublicationState.Rejected, entry.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PublishAsync(reverted!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_redelivered_event_rechunked_to_another_version_rejects_the_pending_revision_and_publishes_the_new_one(bool durable)
    {
        using var dir = new TempDirectory();
        var clock = new MutableTimeProvider(Start);
        await using var file = durable ? await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock) : null;
        IDocumentRegistry registry = file is null ? new InMemoryDocumentRegistry(clock) : file;
        var logger = new CapturingLogger();
        var store = new InMemoryVectorStore();
        var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock, logger: logger);
        var key = Key();
        await PublishAsync(service, Revision(key, 1, "v1"), Chunks("doc-1", "v1", 1));

        // Sequence 2 is prepared and validated, then the process dies before the publish.
        var pending = Revision(key, 2, "chunked-once");
        await service.ValidateAsync(await service.PrepareAsync(pending, Chunks("doc-1", "chunked-once", 1)));

        // The same event is redelivered after a chunker change: same sequence, another version.
        var rechunked = Revision(key, 2, "chunked-twice");
        var outcome = await PublishAsync(service, rechunked, Chunks("doc-1", "chunked-twice", 2));

        Assert.Equal(rechunked.Version, outcome.PublishedVersion);
        var record = (await registry.GetAsync(key))!;
        Assert.Equal(2, record.LastSourceSequence);
        var abandoned = record.Revisions.Single(r => r.Revision.Version == pending.Version);
        Assert.Equal(PublicationState.Rejected, abandoned.State);
        Assert.Equal(RejectionReasons.SupersededByRechunk, abandoned.RejectionReason);
        Assert.Equal("superseded-by-rechunk", RejectionReasons.SupersededByRechunk);
        Assert.Contains(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains(pending.Version, StringComparison.Ordinal)
            && e.Message.Contains(rechunked.Version, StringComparison.Ordinal));

        // The rejected rows are collected after the grace period; only the new version remains.
        clock.Advance(TimeSpan.FromMinutes(5));
        await service.CollectAsync(key);
        var rows = await RowsAsync(store);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(rechunked.Version, r.Metadata.DocumentVersion));
    }

    [Fact]
    public async Task A_rechunk_back_to_the_published_version_retires_the_pending_revision_as_a_no_op()
    {
        var registry = new InMemoryDocumentRegistry();
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), registry, Generation, Options);
        var key = Key();
        var v1 = Revision(key, 1, "v1");
        await PublishAsync(service, v1, Chunks("doc-1", "v1", 1));
        var pending = Revision(key, 2, "v2");
        await service.PrepareAsync(pending, Chunks("doc-1", "v2", 1));

        var prepared = await service.PrepareAsync(Revision(key, 2, "v1"), Chunks("doc-1", "v1", 1));
        var outcome = await service.PublishAsync(prepared);

        Assert.True(prepared.IsNoOp);
        Assert.True(outcome.Unchanged);
        var record = (await registry.GetAsync(key))!;
        Assert.Equal(v1.Version, record.PublishedVersion);
        Assert.Equal(PublicationState.Rejected, record.Revisions.Single(r => r.Revision.Version == pending.Version).State);
    }

    [Fact]
    public async Task Fifty_publish_and_collect_cycles_keep_the_record_and_the_journal_line_bounded()
    {
        using var dir = new TempDirectory();
        var clock = new MutableTimeProvider(Start);
        var store = new InMemoryVectorStore();
        var key = Key();
        var journal = Path.Combine(dir.Path, FileDocumentRegistry.JournalFileName);
        var lineAtCycle20 = 0;
        await using (var registry = await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock))
        {
            var service = new DocumentPublicationService(new ControllableEmbedder(), store, registry, Generation, Options, time: clock);
            for (var cycle = 1; cycle <= 50; cycle++)
            {
                await PublishAsync(service, Revision(key, cycle, $"v{cycle}"), Chunks("doc-1", $"v{cycle}", 2));
                clock.Advance(TimeSpan.FromMinutes(5));
                await service.CollectAsync(key);
                if (cycle == 20)
                {
                    lineAtCycle20 = LastLineLength(journal);
                }
            }

            var record = (await registry.GetAsync(key))!;
            Assert.InRange(record.Revisions.Count, 1, InMemoryDocumentRegistry.CollectedRevisionsKept + 1);
            Assert.Equal(InMemoryDocumentRegistry.CollectedRevisionsKept, record.Revisions.Count(r => r.State == PublicationState.Collected));
            Assert.Equal(Revision(key, 50, "v50").Version, record.PublishedVersion);
            Assert.InRange(LastLineLength(journal), 1, lineAtCycle20 + 64);
        }

        // The snapshot written on reopen carries the pruned record, not fifty revisions.
        await using var reopened = await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock);
        Assert.InRange((await reopened.GetAsync(key))!.Revisions.Count, 1, InMemoryDocumentRegistry.CollectedRevisionsKept + 1);
        Assert.Equal(2, (await RowsAsync(store)).Count);

        // The writer holds the journal open; read it with shared access.
        static int LastLineLength(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var last = 0;
            while (reader.ReadLine() is { } line)
            {
                last = line.Length > 0 ? line.Length : last;
            }
            return last;
        }
    }

    [Fact]
    public async Task The_in_memory_registry_prunes_collected_revisions_the_same_way()
    {
        var clock = new MutableTimeProvider(Start);
        var registry = new InMemoryDocumentRegistry(clock);
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), registry, Generation, Options, time: clock);
        var key = Key();
        for (var cycle = 1; cycle <= 50; cycle++)
        {
            await PublishAsync(service, Revision(key, cycle, $"v{cycle}"), Chunks("doc-1", $"v{cycle}", 1));
            clock.Advance(TimeSpan.FromMinutes(5));
            await service.CollectAsync(key);
        }

        var record = (await registry.GetAsync(key))!;
        Assert.Equal(InMemoryDocumentRegistry.CollectedRevisionsKept, record.Revisions.Count(r => r.State == PublicationState.Collected));
        // The kept ones are the newest: the oldest collected revision left is cycle 50 - kept.
        Assert.Equal(50 - InMemoryDocumentRegistry.CollectedRevisionsKept,
            record.Revisions.Where(r => r.State == PublicationState.Collected).Min(r => r.Revision.SourceSequence));
    }

    [Fact]
    public async Task The_same_sequence_as_a_published_revision_stays_stale_even_with_another_version()
    {
        var service = new DocumentPublicationService(new ControllableEmbedder(), new InMemoryVectorStore(), new InMemoryDocumentRegistry(), Generation, Options);
        var key = Key();
        await PublishAsync(service, Revision(key, 2, "v2"), Chunks("doc-1", "v2", 1));

        await Assert.ThrowsAsync<StaleRevisionException>(() => service.PrepareAsync(Revision(key, 2, "rechunked"), Chunks("doc-1", "rechunked", 1)));
    }

    /// <summary>Holds the first <c>gatedPublishes</c> publishes until all of them have arrived.</summary>
    private sealed class GatedRegistry(IDocumentRegistry inner, int gatedPublishes) : IDocumentRegistry
    {
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _publishCalls;
        private int _publishConflicts;

        public int PublishCalls => Volatile.Read(ref _publishCalls);
        public int PublishConflicts => Volatile.Read(ref _publishConflicts);
        public RegistryDurability Durability => inner.Durability;

        public Task<DocumentRecord?> GetAsync(DocumentKey key, CancellationToken cancellationToken = default) =>
            inner.GetAsync(key, cancellationToken);

        public Task<IReadOnlyDictionary<DocumentKey, string?>> GetPublishedVersionsAsync(IReadOnlyCollection<DocumentKey> keys, CancellationToken cancellationToken = default) =>
            inner.GetPublishedVersionsAsync(keys, cancellationToken);

        public Task<IReadOnlyDictionary<StorageKey, string?>> GetOwnersAsync(string indexGeneration, IReadOnlyCollection<StorageKey> keys, CancellationToken cancellationToken = default) =>
            inner.GetOwnersAsync(indexGeneration, keys, cancellationToken);

        public IAsyncEnumerable<DocumentRecord> ListAsync(string indexGeneration, string? tenantId = null, CancellationToken cancellationToken = default) =>
            inner.ListAsync(indexGeneration, tenantId, cancellationToken);

        public Task<RegistryWriteResult> RecordPreparedAsync(DocumentKey key, RevisionEntry prepared, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.RecordPreparedAsync(key, prepared, expectedRevision, cancellationToken);

        public Task<RegistryWriteResult> RecordRechunkedAsync(DocumentKey key, RevisionEntry prepared, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.RecordRechunkedAsync(key, prepared, expectedRevision, cancellationToken);

        public Task<RegistryWriteResult> AcknowledgeSequenceAsync(DocumentKey key, long sourceSequence, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.AcknowledgeSequenceAsync(key, sourceSequence, expectedRevision, cancellationToken);

        public Task<RegistryWriteResult> SetStateAsync(DocumentKey key, string version, PublicationState state, long expectedRevision, string? reason = null, CancellationToken cancellationToken = default) =>
            inner.SetStateAsync(key, version, state, expectedRevision, reason, cancellationToken);

        public async Task<RegistryWriteResult> PublishAsync(DocumentKey key, string version, long expectedRevision, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _publishCalls);
            if (call <= gatedPublishes)
            {
                if (call == gatedPublishes)
                {
                    _allArrived.TrySetResult();
                }
                await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            var result = await inner.PublishAsync(key, version, expectedRevision, cancellationToken);
            if (!result.Succeeded)
            {
                Interlocked.Increment(ref _publishConflicts);
            }
            return result;
        }

        public Task<RegistryWriteResult> TombstoneAsync(DocumentKey key, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.TombstoneAsync(key, expectedRevision, cancellationToken);
    }

    /// <summary>Store decorator that runs a hook before each storage-key delete.</summary>
    private sealed class HookedDeleteStore(InMemoryVectorStore inner) : SmartDocs.Core.Abstractions.IVectorStore
    {
        public Func<Task>? BeforeDelete { get; init; }
        public string CollectionName => inner.CollectionName;

        public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) =>
            inner.EnsureCollectionExistsAsync(cancellationToken);

        public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            inner.UpsertAsync(chunks, cancellationToken);

        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
            ReadOnlyMemory<float> queryVector, int topK,
            SmartDocs.Core.Filtering.MetadataFilter? filter = null,
            CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryVector, topK, filter, cancellationToken);

        public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(chunkIds, cancellationToken);

        public async Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
        {
            var list = keys.ToList();
            if (BeforeDelete is not null)
            {
                await BeforeDelete();
            }
            await inner.DeleteByStorageKeyAsync(list, cancellationToken);
        }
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
