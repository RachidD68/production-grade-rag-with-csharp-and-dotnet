using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Events;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>
/// Re-ingest over the publication lifecycle (Ch5, Ch22): prepare-then-publish ordering,
/// batched embedding, superseded-only deletes, per-document serialization, and the registry
/// as the record of what was indexed.
/// </summary>
public sealed class DocumentReingestServiceTests
{
    private static DocumentChunk Chunk(string docId, int index, string text)
    {
        var meta = new DocumentMetadata(docId, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk($"{docId}#{index}", docId, index, text, 0, text.Length, meta);
    }

    private static DocumentChunk Chunk(string docId, string chunkId, string text) =>
        Chunk(docId, 0, text) with { ChunkId = chunkId };

    private static async Task<Dictionary<string, string>> RowsAsync(InMemoryVectorStore store)
    {
        var hits = await store.SearchAsync(new ReadOnlyMemory<float>([1f, 1f]), topK: 100);
        return hits.ToDictionary(h => h.Chunk.ChunkId, h => h.Chunk.Text, StringComparer.Ordinal);
    }

    [Fact]
    public async Task An_embedding_failure_leaves_the_previous_version_searchable()
    {
        var store = new InMemoryVectorStore();
        var embedder = new ControllableEmbedder();
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", 0, "v1-a"), Chunk("doc-1", 1, "v1-b")];
        var service = new DocumentReingestService((_, _) => Task.FromResult(source), embedder, store);
        await service.ReingestAsync("doc-1");

        // v2 arrives, but the embedding provider fails mid-document.
        source = [Chunk("doc-1", 0, "v2-a"), Chunk("doc-1", 1, "v2-b"), Chunk("doc-1", 2, "v2-c")];
        embedder.FailWith = new HttpRequestException("embedding provider down");

        await Assert.ThrowsAsync<HttpRequestException>(() => service.ReingestAsync("doc-1"));

        var rows = await RowsAsync(store);
        Assert.Equal(new Dictionary<string, string> { ["doc-1#0"] = "v1-a", ["doc-1#1"] = "v1-b" }, rows);
    }

    [Fact]
    public async Task A_cancellation_before_publish_leaves_the_previous_version_searchable()
    {
        var store = new InMemoryVectorStore();
        var embedder = new ControllableEmbedder();
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", 0, "v1-a")];
        var service = new DocumentReingestService((_, _) => Task.FromResult(source), embedder, store);
        await service.ReingestAsync("doc-1");

        source = [Chunk("doc-1", 0, "v2-a")];
        using var cts = new CancellationTokenSource();
        embedder.OnEmbed = cts.Cancel; // the shutdown signal lands while embedding

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReingestAsync("doc-1", cts.Token));

        Assert.Equal(new Dictionary<string, string> { ["doc-1#0"] = "v1-a" }, await RowsAsync(store));
    }

    [Fact]
    public async Task A_document_is_embedded_through_the_batch_overload_not_one_call_per_chunk()
    {
        var store = new InMemoryVectorStore();
        var embedder = new ControllableEmbedder();
        IReadOnlyList<DocumentChunk> source =
            [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b"), Chunk("doc-1", 2, "c"), Chunk("doc-1", 3, "d")];
        var service = new DocumentReingestService((_, _) => Task.FromResult(source), embedder, store);

        await service.ReingestAsync("doc-1");

        Assert.Equal(0, embedder.SingleChunkCalls);
        Assert.Equal(1, embedder.BatchCalls);
        Assert.Equal(4, (await RowsAsync(store)).Count);
    }

    [Fact]
    public async Task Only_superseded_rows_are_deleted_and_the_new_rows_are_never_removed()
    {
        var inner = new InMemoryVectorStore();
        var store = new RecordingStore(inner);
        var embedder = new ControllableEmbedder();
        IReadOnlyList<DocumentChunk> source =
            [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b"), Chunk("doc-1", 2, "c")];
        var service = new DocumentReingestService((_, _) => Task.FromResult(source), embedder, store);
        var first = await service.ReingestDocumentAsync("doc-1");
        store.Calls.Clear();

        source = [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b2")];
        var second = await service.ReingestDocumentAsync("doc-1");

        // Upsert the new version beside the old one first, then delete exactly the old
        // version's rows (by storage key); the outcome names the id the new version dropped.
        Assert.Equal(["upsert:doc-1#0,doc-1#1", "delete:doc-1#0,doc-1#1,doc-1#2"], store.Calls);
        Assert.All(store.DeletedKeys, k => Assert.Equal(first.PublishedVersion, k.Version));
        Assert.Equal(["doc-1#2"], second.DeletedChunkIds);
        Assert.Equal(
            new Dictionary<string, string> { ["doc-1#0"] = "a", ["doc-1#1"] = "b2" },
            await RowsAsync(inner));
    }

    [Fact]
    public async Task A_delete_event_removes_every_previously_indexed_chunk()
    {
        var store = new InMemoryVectorStore();
        var embedder = new ControllableEmbedder();
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b")];
        var service = new DocumentReingestService((_, _) => Task.FromResult(source), embedder, store);
        await service.ReingestAsync("doc-1");

        source = []; // the document was deleted at the source
        await service.ReingestAsync("doc-1");

        Assert.Empty(await RowsAsync(store));
    }

    [Fact]
    public async Task Concurrent_reingests_of_one_document_are_serialized_and_end_at_the_newest_source()
    {
        var store = new InMemoryVectorStore();
        var embedder = new ControllableEmbedder();
        var sourceVersion = 0;
        var active = 0;
        var maxActive = 0;

        async Task<IReadOnlyList<DocumentChunk>> Rechunk(string docId, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref maxActive, now);
            // Read the source, then stall so an unserialized second call would overlap.
            var version = Interlocked.Increment(ref sourceVersion);
            await Task.Delay(50, ct);
            return [Chunk(docId, 0, $"v{version}")];
        }

        var gatedStore = new RecordingStore(store) { AfterUpsert = () => Interlocked.Decrement(ref active) };
        var service = new DocumentReingestService(Rechunk, embedder, gatedStore);

        await Task.WhenAll(
            service.ReingestAsync("doc-1"),
            service.ReingestAsync("doc-1"),
            service.ReingestAsync("doc-1"));

        Assert.Equal(1, maxActive);
        Assert.Equal(new Dictionary<string, string> { ["doc-1#0"] = "v3" }, await RowsAsync(store));
    }

    [Fact]
    public async Task Different_documents_are_not_serialized_behind_each_other()
    {
        var store = new InMemoryVectorStore();
        var embedder = new ControllableEmbedder();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        async Task<IReadOnlyList<DocumentChunk>> Rechunk(string docId, CancellationToken ct)
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                bothStarted.SetResult();
            }
            // Each call waits for the other: deadlocks (times out) if documents shared one lock.
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return [Chunk(docId, 0, docId)];
        }

        var service = new DocumentReingestService(Rechunk, embedder, store);

        await Task.WhenAll(service.ReingestAsync("doc-1"), service.ReingestAsync("doc-2"));

        Assert.Equal(2, (await RowsAsync(store)).Count);
    }

    [Fact]
    public async Task The_outcome_reports_surviving_ids_whose_text_changed()
    {
        var registry = new InMemoryDocumentRegistry();
        var store = new InMemoryVectorStore();
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b"), Chunk("doc-1", 2, "c")];
        var service = new DocumentReingestService(
            (_, _) => Task.FromResult(source), new ControllableEmbedder(), store, registry);
        var first = await service.ReingestDocumentAsync("doc-1");

        // #1 keeps its positional id but its text changes; #2 disappears.
        source = [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b2")];
        var second = await service.ReingestDocumentAsync("doc-1");

        Assert.False(first.PriorVersionKnown);
        Assert.True(second.PriorVersionKnown);
        Assert.Equal(["doc-1#0", "doc-1#1"], second.UpsertedChunkIds);
        Assert.Equal(["doc-1#2"], second.DeletedChunkIds);
        Assert.Equal(["doc-1#1"], second.ChangedTextChunkIds);

        // The registry manifest is the record of what is indexed: ids, storage keys, hashes.
        var record = await registry.GetAsync(new DocumentKey("gen-0", "default", "doc-1"));
        var published = Assert.Single(record!.Revisions, r => r.State == PublicationState.Published);
        Assert.Equal(second.PublishedVersion, record.PublishedVersion);
        Assert.Equal(
            [("doc-1#0", ContentHash.Sha256Hex("a")), ("doc-1#1", ContentHash.Sha256Hex("b2"))],
            published.Chunks.Select(c => (c.ChunkId, c.ContentSha256)));
        Assert.All(published.Chunks, c => Assert.Equal(new StorageKey("default", c.ChunkId, second.PublishedVersion), c.StorageKey));
    }

    [Fact]
    public async Task A_durable_registry_knows_the_prior_version_after_a_restart_and_removes_the_orphans()
    {
        using var dir = new TempDirectory();
        var store = new InMemoryVectorStore();
        IReadOnlyList<DocumentChunk> source =
            [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b"), Chunk("doc-1", 2, "c"), Chunk("doc-1", 3, "d")];
        await using (var registry = await FileDocumentRegistry.OpenWriterAsync(dir.Path))
        {
            var service = new DocumentReingestService((_, _) => Task.FromResult(source), new ControllableEmbedder(), store, registry, TenantAware(() => source));
            await service.ReingestAsync(new DocumentChanged("doc-1", "tenant-a", 10));
        }

        await using var reopened = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        source = [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b")];
        var restarted = new DocumentReingestService((_, _) => Task.FromResult(source), new ControllableEmbedder(), store, reopened, TenantAware(() => source));
        var outcome = await restarted.ReingestDocumentAsync(new DocumentChanged("doc-1", "tenant-a", 11));

        Assert.True(outcome.PriorVersionKnown);
        Assert.Equal(["doc-1#2", "doc-1#3"], outcome.DeletedChunkIds);
        var rows = await store.SearchAsync(new ReadOnlyMemory<float>([1f, 1f]), topK: 100);
        Assert.Equal(["doc-1#0", "doc-1#1"], rows.Select(r => r.Chunk.ChunkId).Order());
        Assert.All(rows, r => Assert.Equal("tenant-a", r.Chunk.Metadata.TenantId));
    }

    [Fact]
    public async Task An_event_takes_its_tenant_and_sequence_from_the_event_and_a_stale_one_is_refused()
    {
        var registry = new InMemoryDocumentRegistry();
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", 0, "a")];
        var service = new DocumentReingestService(
            (_, _) => Task.FromResult(source), new ControllableEmbedder(), new InMemoryVectorStore(), registry,
            TenantAware(() => source) with { IndexGeneration = "g-20261119-001" });

        Assert.True(await service.ReingestAsync(new DocumentChanged("doc-1", "tenant-b", 7)));
        Assert.False(await service.ReingestAsync(new DocumentChanged("doc-1", "tenant-b", 7)));
        Assert.False(await service.ReingestAsync(new DocumentChanged("doc-1", "tenant-b", 6)));

        var record = await registry.GetAsync(new DocumentKey("g-20261119-001", "tenant-b", "doc-1"));
        Assert.Equal(7, record!.LastSourceSequence);
        Assert.NotNull(record.PublishedVersion);
    }

    [Fact]
    public async Task The_same_content_again_is_unchanged_and_writes_nothing()
    {
        var inner = new InMemoryVectorStore();
        var store = new RecordingStore(inner);
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", 0, "a")];
        var service = new DocumentReingestService((_, _) => Task.FromResult(source), new ControllableEmbedder(), store);
        await service.ReingestAsync("doc-1");
        store.Calls.Clear();

        var outcome = await service.ReingestDocumentAsync("doc-1");

        Assert.True(outcome.Unchanged);
        Assert.Empty(store.Calls);
        Assert.Empty(outcome.ChangedTextChunkIds);
    }

    [Fact]
    public async Task Seeded_ids_without_a_hash_are_reported_as_unverified_text()
    {
        var store = new InMemoryVectorStore();
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", 0, "a")];
        var service = new DocumentReingestService(
            (_, _) => Task.FromResult(source), new ControllableEmbedder(), store);
        await service.RegisterExistingAsync("doc-1", ["doc-1#0", "doc-1#1"]);

        var outcome = await service.ReingestDocumentAsync("doc-1");

        Assert.Equal(["doc-1#1"], outcome.DeletedChunkIds);
        Assert.Equal(["doc-1#0"], outcome.ChangedTextChunkIds);
    }

    [Fact]
    public async Task A_failure_after_publish_keeps_every_written_id_tracked_for_the_next_run()
    {
        // Ids that are not positional (e.g. content-addressed) can appear and disappear
        // in one re-ingest. If the leftover delete fails after the upsert, the newly
        // written ids must still be tracked, or a later shrink would orphan them.
        var inner = new InMemoryVectorStore();
        var store = new FlakyDeleteStore(inner);
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", "doc-1#x", "x"), Chunk("doc-1", "doc-1#y", "y")];
        var service = new DocumentReingestService(
            (_, _) => Task.FromResult(source), new ControllableEmbedder(), store);
        await service.ReingestAsync("doc-1");

        source = [Chunk("doc-1", "doc-1#x", "x"), Chunk("doc-1", "doc-1#z", "z")];
        store.FailNextDelete = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => service.ReingestAsync("doc-1"));

        source = [Chunk("doc-1", "doc-1#x", "x")];
        await service.ReingestAsync("doc-1");

        Assert.Equal(new Dictionary<string, string> { ["doc-1#x"] = "x" }, await RowsAsync(inner));
    }

    [Fact]
    public async Task A_rechunked_redelivery_logs_the_superseded_warning_through_the_options_logger()
    {
        var logger = new CapturingLogger();
        IReadOnlyList<DocumentChunk> source = [Chunk("doc-1", 0, "v1")];
        var service = new DocumentReingestService(
            (_, _) => Task.FromResult(source), new ControllableEmbedder(), new InMemoryVectorStore(),
            options: new DocumentReingestOptions { Logger = logger });
        await service.ReingestAsync(new DocumentChanged("doc-1", "default", 1));

        // Sequence 2 is prepared, then the process dies before the publish.
        var sha = ContentHash.Sha256Hex("chunked-once");
        var parser = new ParserIdentity("rechunk", "1.0.0");
        var pending = new DocumentRevision("default", "doc-1", 2,
            RevisionFingerprint.VersionOf(sha, parser, "default", null, "Internal"),
            sha, "rechunk:doc-1", parser, null, "Internal", DateTimeOffset.UnixEpoch);
        await service.Publication.PrepareAsync(pending, [Chunk("doc-1", 0, "chunked-once")]);

        // The same event is redelivered after a chunker change: same sequence, another version.
        source = [Chunk("doc-1", 0, "chunked"), Chunk("doc-1", 1, "twice")];
        Assert.True(await service.ReingestAsync(new DocumentChanged("doc-1", "default", 2)));

        Assert.Contains(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("superseded-by-rechunk", StringComparison.Ordinal));
    }

    /// <summary>Options with a tenant-aware re-chunk that returns <paramref name="source"/> for every tenant.</summary>
    private static DocumentReingestOptions TenantAware(Func<IReadOnlyList<DocumentChunk>> source) =>
        new() { RechunkForTenant = (_, _, _) => Task.FromResult(source()) };

    [Fact]
    public async Task An_event_for_another_tenant_is_refused_when_only_the_tenant_unaware_rechunk_is_configured()
    {
        var store = new InMemoryVectorStore();
        var registry = new InMemoryDocumentRegistry();
        var rechunked = 0;
        var service = new DocumentReingestService(
            (_, _) =>
            {
                rechunked++;
                return Task.FromResult<IReadOnlyList<DocumentChunk>>([Chunk("doc-1", 0, "tenant A text")]);
            },
            new ControllableEmbedder(), store, registry);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReingestAsync(new DocumentChanged("doc-1", "tenant-b", 1)));

        Assert.Equal(0, rechunked);
        Assert.Empty(await RowsAsync(store));
        Assert.Null(await registry.GetAsync(new DocumentKey("gen-0", "tenant-b", "doc-1")));

        // The default tenant still works through the tenant-unaware re-chunk.
        Assert.True(await service.ReingestAsync(new DocumentChanged("doc-1", "default", 1)));
        Assert.Equal(1, rechunked);
    }

    [Fact]
    public async Task The_tenant_aware_rechunk_receives_the_events_tenant()
    {
        var store = new InMemoryVectorStore();
        var asked = new List<(string Tenant, string Document)>();
        var service = new DocumentReingestService(
            (_, _) => throw new InvalidOperationException("the tenant-unaware re-chunk must not run"),
            new ControllableEmbedder(), store, options: new DocumentReingestOptions
            {
                RechunkForTenant = (tenant, docId, _) =>
                {
                    asked.Add((tenant, docId));
                    return Task.FromResult<IReadOnlyList<DocumentChunk>>([Chunk(docId, 0, $"{tenant} text")]);
                },
            });

        Assert.True(await service.ReingestAsync(new DocumentChanged("doc-1", "tenant-a", 1)));
        Assert.True(await service.ReingestAsync(new DocumentChanged("doc-1", "tenant-b", 1)));
        await service.ReingestAsync("doc-1");

        Assert.Equal([("tenant-a", "doc-1"), ("tenant-b", "doc-1"), ("default", "doc-1")], asked);
        var rows = await store.SearchAsync(new ReadOnlyMemory<float>([1f, 1f]), topK: 100);
        Assert.Equal(["default text", "tenant-a text", "tenant-b text"], rows.Select(r => r.Chunk.Text).Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.Equal(r.Chunk.Text.Split(' ')[0], r.Chunk.Metadata.TenantId));
    }

    [Fact]
    public async Task A_rechunk_that_returns_another_tenants_chunks_is_refused_and_nothing_is_relabelled()
    {
        var store = new InMemoryVectorStore();
        var registry = new InMemoryDocumentRegistry();
        var tenantAChunk = Chunk("doc-1", 0, "tenant A secret");
        tenantAChunk = tenantAChunk with { Metadata = tenantAChunk.Metadata with { TenantId = "tenant-a" } };
        var service = new DocumentReingestService(
            (_, _) => Task.FromResult<IReadOnlyList<DocumentChunk>>([tenantAChunk]),
            new ControllableEmbedder(), store, registry,
            new DocumentReingestOptions { RechunkForTenant = (_, _, _) => Task.FromResult<IReadOnlyList<DocumentChunk>>([tenantAChunk]) });

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReingestAsync(new DocumentChanged("doc-1", "tenant-b", 1)));

        Assert.Empty(await RowsAsync(store));
        var record = await registry.GetAsync(new DocumentKey("gen-0", "tenant-b", "doc-1"));
        Assert.True(record is null || record.PublishedVersion is null);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>Embedder that counts calls per overload and can fail or signal mid-embed.</summary>
    internal sealed class ControllableEmbedder : IEmbeddingService
    {
        private int _singleChunkCalls;
        private int _batchCalls;

        public Exception? FailWith { get; set; }
        public Action? OnEmbed { get; set; }
        public int SingleChunkCalls => _singleChunkCalls;
        public int BatchCalls => _batchCalls;
        public string EmbeddingModel => "stub";
        public int Dimensions => 2;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _singleChunkCalls);
            return Task.FromResult(Embed(chunk, cancellationToken));
        }

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReadOnlyMemory<float>([1f, 1f]));

        public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
            IAsyncEnumerable<DocumentChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _batchCalls);
            await foreach (var chunk in chunks.WithCancellation(cancellationToken))
            {
                yield return Embed(chunk, cancellationToken);
            }
        }

        private EmbeddedChunk Embed(DocumentChunk chunk, CancellationToken cancellationToken)
        {
            OnEmbed?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (FailWith is not null)
            {
                throw FailWith;
            }
            return new EmbeddedChunk(chunk, new ReadOnlyMemory<float>([1f, 1f]), EmbeddingModel);
        }
    }

    /// <summary>Store decorator whose next delete can be made to fail once.</summary>
    internal sealed class FlakyDeleteStore(IVectorStore inner) : IVectorStore
    {
        public bool FailNextDelete { get; set; }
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

        public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
        {
            if (FailNextDelete)
            {
                FailNextDelete = false;
                throw new HttpRequestException("vector store unavailable");
            }
            return inner.DeleteAsync(chunkIds, cancellationToken);
        }

        public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
        {
            if (FailNextDelete)
            {
                FailNextDelete = false;
                throw new HttpRequestException("vector store unavailable");
            }
            return inner.DeleteByStorageKeyAsync(keys, cancellationToken);
        }
    }

    /// <summary>Store decorator that records the order of writes.</summary>
    internal sealed class RecordingStore(IVectorStore inner) : IVectorStore
    {
        public List<string> Calls { get; } = [];
        public List<StorageKey> DeletedKeys { get; } = [];
        public Action? AfterUpsert { get; init; }
        public string CollectionName => inner.CollectionName;

        public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) =>
            inner.EnsureCollectionExistsAsync(cancellationToken);

        public async Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            var list = chunks.ToList();
            lock (Calls)
            {
                Calls.Add("upsert:" + string.Join(',', list.Select(c => c.Chunk.ChunkId).Order(StringComparer.Ordinal)));
            }
            await inner.UpsertAsync(list, cancellationToken);
            AfterUpsert?.Invoke();
        }

        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
            ReadOnlyMemory<float> queryVector, int topK,
            SmartDocs.Core.Filtering.MetadataFilter? filter = null,
            CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryVector, topK, filter, cancellationToken);

        public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
        {
            var list = chunkIds.ToList();
            lock (Calls)
            {
                Calls.Add("delete:" + string.Join(',', list.Order(StringComparer.Ordinal)));
            }
            return inner.DeleteAsync(list, cancellationToken);
        }

        public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
        {
            var list = keys.ToList();
            lock (Calls)
            {
                Calls.Add("delete:" + string.Join(',', list.Select(k => k.ChunkId).Order(StringComparer.Ordinal)));
                DeletedKeys.AddRange(list);
            }
            return inner.DeleteByStorageKeyAsync(list, cancellationToken);
        }
    }
}
