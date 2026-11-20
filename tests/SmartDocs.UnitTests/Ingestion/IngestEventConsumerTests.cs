using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Events;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Performance;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>
/// Ch 22 ingest event consumer: tenant scope, and the sequence guard per (generation, tenant,
/// document) that the registry holds, so it survives a restart.
/// </summary>
public sealed class IngestEventConsumerTests
{
    private static DocumentChunk Chunk(string docId, int index, string text)
    {
        var meta = new DocumentMetadata(docId, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk($"{docId}#{index}", docId, index, text, 0, text.Length, meta);
    }

    [Fact]
    public async Task Processing_an_event_reingests_and_invalidates()
    {
        var reingest = new RecordingReingest();
        var invalidated = new List<string>();
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(),
            reingest,
            (_, docId, _) => { invalidated.Add(docId); return Task.CompletedTask; },
            NullLogger<IngestEventConsumer>.Instance);

        var handled = await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 1), default);

        Assert.True(handled);
        Assert.Equal(["doc-1"], reingest.Reingested);
        Assert.Equal(["doc-1"], invalidated);
    }

    [Fact]
    public async Task A_change_for_tenant_a_does_not_evict_tenant_b_entries()
    {
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var tracker = new CachedDependencyTracker();
        await cache.SetAsync("answer-a", [1]);
        await cache.SetAsync("answer-b", [2]);
        tracker.RegisterEntry("answer-a", [Stamped(Chunk("doc-1", 0, "a"), "tenant-a")]);
        tracker.RegisterEntry("answer-b", [Stamped(Chunk("doc-1", 0, "b"), "tenant-b")]);
        var invalidator = new CacheInvalidator(cache, tracker);
        var seen = new List<(string? Tenant, string Document)>();
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(),
            new RecordingReingest(),
            (tenant, document, ct) =>
            {
                seen.Add((tenant, document));
                return invalidator.InvalidateForDocumentAsync(tenant, document, ct);
            },
            NullLogger<IngestEventConsumer>.Instance);

        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 1)));

        Assert.Equal([("tenant-a", "doc-1")], seen);
        Assert.Null(await cache.GetAsync("answer-a"));
        Assert.NotNull(await cache.GetAsync("answer-b"));
    }

    [Fact]
    public async Task The_obsolete_document_only_constructor_still_invalidates_by_document()
    {
        var invalidated = new List<string>();
#pragma warning disable CS0618 // The document-only overload stays for hosts that have not moved yet.
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(),
            new RecordingReingest(),
            (string docId, CancellationToken _) => { invalidated.Add(docId); return Task.CompletedTask; },
            NullLogger<IngestEventConsumer>.Instance);
#pragma warning restore CS0618

        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 1)));
        Assert.Equal(["doc-1"], invalidated);
    }

    private static DocumentChunk Stamped(DocumentChunk chunk, string tenant) =>
        chunk with { Metadata = chunk.Metadata with { TenantId = tenant, DocumentVersion = "v1" } };

    private static (IngestEventConsumer Consumer, List<string> Rechunked) RealConsumer(IDocumentRegistry registry)
    {
        var rechunked = new List<string>();
        Task<IReadOnlyList<DocumentChunk>> Rechunk(string tenantId, string docId)
        {
            lock (rechunked)
            {
                rechunked.Add(docId);
            }
            return Task.FromResult<IReadOnlyList<DocumentChunk>>([Chunk(docId, 0, $"{tenantId} {docId} text {rechunked.Count}")]);
        }
        var service = new DocumentReingestService(
            (docId, _) => Rechunk("default", docId),
            new StubEmbeddingService(), new InMemoryVectorStore(), registry,
            new DocumentReingestOptions { RechunkForTenant = (tenantId, docId, _) => Rechunk(tenantId, docId) });
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(), service, (_, _, _) => Task.CompletedTask, NullLogger<IngestEventConsumer>.Instance);
        return (consumer, rechunked);
    }

    [Fact]
    public async Task A_stale_version_event_is_skipped()
    {
        var (consumer, rechunked) = RealConsumer(new InMemoryDocumentRegistry());

        await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 5), default);
        // An older version arrives out of order — must be skipped.
        var handled = await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 3), default);

        Assert.False(handled);
        Assert.Equal(["doc-1"], rechunked); // only the first ran
    }

    [Fact]
    public async Task A_duplicate_delivery_is_deduped()
    {
        var (consumer, rechunked) = RealConsumer(new InMemoryDocumentRegistry());

        await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 7), default);
        // Exact same (document, version) redelivered — idempotent no-op.
        var handled = await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 7), default);

        Assert.False(handled);
        Assert.Single(rechunked);
    }

    [Fact]
    public async Task The_sequence_guard_survives_a_restart()
    {
        using var dir = new TempDirectory();
        await using (var registry = await FileDocumentRegistry.OpenWriterAsync(dir.Path))
        {
            var (first, _) = RealConsumer(registry);
            Assert.True(await first.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 5)));
        }

        // A new process, a new consumer: the guard lives in the registry, not in the consumer.
        await using var reopened = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        var (consumer, rechunked) = RealConsumer(reopened);

        Assert.False(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 5)));
        Assert.False(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 4)));
        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 6)));
        Assert.Equal(["doc-1"], rechunked);
    }

    [Fact]
    public async Task Two_tenants_with_the_same_document_id_keep_independent_sequences()
    {
        var registry = new InMemoryDocumentRegistry();
        var (consumer, _) = RealConsumer(registry);

        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 5)));
        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-b", 1)));
        Assert.False(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-b", 1)));
        Assert.False(await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 4)));

        Assert.Equal(5, (await registry.GetAsync(new DocumentKey("gen-0", "tenant-a", "doc-1")))!.LastSourceSequence);
        Assert.Equal(1, (await registry.GetAsync(new DocumentKey("gen-0", "tenant-b", "doc-1")))!.LastSourceSequence);
    }

    [Fact]
    public async Task An_event_for_another_tenant_is_ignored()
    {
        var reingest = new RecordingReingest();
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(), reingest, (_, _, _) => Task.CompletedTask,
            NullLogger<IngestEventConsumer>.Instance, tenantId: "tenant-a");

        var handled = await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-b", 1), default);

        Assert.False(handled);
        Assert.Empty(reingest.Reingested);
    }

    [Fact]
    public async Task Reingest_removes_orphan_chunks_when_the_new_version_has_fewer()
    {
        // Index doc-1 with three chunks, then re-ingest a version that produces only
        // two — chunk #2 is an orphan and must be deleted, not left behind.
        var store = new InMemoryVectorStore();
        var embedder = new StubEmbeddingService();

        var initial = new[] { Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b"), Chunk("doc-1", 2, "c") };
        foreach (var c in initial)
        {
            await store.UpsertAsync([await embedder.EmbedAsync(c)]);
        }

        IReadOnlyList<DocumentChunk> newVersion = [Chunk("doc-1", 0, "a"), Chunk("doc-1", 1, "b2")];
        var reingest = new DocumentReingestService(
            (_, _) => Task.FromResult(newVersion),
            embedder, store);
        await reingest.RegisterExistingAsync("doc-1", initial.Select(c => c.ChunkId));

        await reingest.ReingestAsync("doc-1");

        // Search returns at most the two surviving chunks; the orphan #2 is gone.
        var hits = await store.SearchAsync(new ReadOnlyMemory<float>([1f, 1f]), topK: 10);
        var ids = hits.Select(h => h.Chunk.ChunkId).OrderBy(x => x).ToArray();
        Assert.Equal(["doc-1#0", "doc-1#1"], ids);
        Assert.DoesNotContain("doc-1#2", ids);
    }

    [Fact]
    public async Task A_failed_event_does_not_stop_the_background_loop()
    {
        var feed = new RecordingFeed();
        var reingest = new RecordingReingest { FailFor = "doc-bad" };
        using var consumer = new IngestEventConsumer(
            feed, reingest, (_, _, _) => Task.CompletedTask, NullLogger<IngestEventConsumer>.Instance);

        await feed.PublishAsync(new DocumentChanged("doc-bad", "t", 1));
        await feed.PublishAsync(new DocumentChanged("doc-good", "t", 1));
        feed.Complete();

        await consumer.StartAsync(default);
        await consumer.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(consumer.ExecuteTask.IsCompletedSuccessfully);
        Assert.Equal(["doc-bad", "doc-good"], reingest.Reingested);
        Assert.Equal(["doc-good"], feed.Acked.Select(e => e.DocumentId));
    }

    [Fact]
    public async Task A_timeout_inside_reingest_is_a_failed_event_not_a_shutdown()
    {
        // HttpClient timeouts surface as TaskCanceledException even though the host
        // is not stopping; that must not end the loop either.
        var feed = new RecordingFeed();
        var reingest = new RecordingReingest { FailFor = "doc-slow", Failure = new TaskCanceledException("timeout") };
        using var consumer = new IngestEventConsumer(
            feed, reingest, (_, _, _) => Task.CompletedTask, NullLogger<IngestEventConsumer>.Instance);

        await feed.PublishAsync(new DocumentChanged("doc-slow", "t", 1));
        await feed.PublishAsync(new DocumentChanged("doc-next", "t", 1));
        feed.Complete();

        await consumer.StartAsync(default);
        await consumer.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(consumer.ExecuteTask.IsCompletedSuccessfully);
        Assert.Equal(["doc-next"], feed.Acked.Select(e => e.DocumentId));
    }

    [Fact]
    public async Task A_failed_event_is_not_acked_and_can_be_retried()
    {
        var feed = new RecordingFeed();
        var reingest = new RecordingReingest { FailFor = "doc-1" };
        var consumer = new IngestEventConsumer(
            feed, reingest, (_, _, _) => Task.CompletedTask, NullLogger<IngestEventConsumer>.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 4)));
        Assert.Empty(feed.Acked);

        reingest.FailFor = null; // the redelivery succeeds
        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 4)));
        Assert.Single(feed.Acked);
    }

    [Fact]
    public async Task The_version_guard_never_moves_backwards()
    {
        // v3 completes first; a late v2 must not move the guard back, so a redelivered v3
        // is still recognized as done.
        var registry = new InMemoryDocumentRegistry();
        var (consumer, rechunked) = RealConsumer(registry);

        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 3)));
        Assert.False(await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 2)));
        var redelivered = await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 3));

        Assert.False(redelivered);
        Assert.Single(rechunked);
        Assert.Equal(3, (await registry.GetAsync(new DocumentKey("gen-0", "t", "doc-1")))!.LastSourceSequence);
    }

    private sealed class RecordingReingest : IDocumentReingestService
    {
        public List<string> Reingested { get; } = [];
        public string? FailFor { get; set; }
        public Exception Failure { get; init; } = new HttpRequestException("embedding provider down");

        public Task ReingestAsync(string documentId, CancellationToken cancellationToken = default) =>
            ReingestAsync(new DocumentChanged(documentId, "default", 1), cancellationToken);

        public Task<bool> ReingestAsync(DocumentChanged change, CancellationToken cancellationToken = default)
        {
            var documentId = change.DocumentId;
            lock (Reingested)
            {
                Reingested.Add(documentId);
            }
            if (string.Equals(documentId, FailFor, StringComparison.Ordinal))
            {
                throw Failure;
            }
            return Task.FromResult(true);
        }
    }

    /// <summary>A channel-backed feed that records which events were acked.</summary>
    private sealed class RecordingFeed : IChangeFeed
    {
        private readonly ChannelChangeFeed _inner = new();

        public List<DocumentChanged> Acked { get; } = [];

        public ValueTask PublishAsync(DocumentChanged changed) => _inner.PublishAsync(changed);

        public void Complete() => _inner.Complete();

        public IAsyncEnumerable<DocumentChanged> SubscribeAsync(CancellationToken cancellationToken = default) =>
            _inner.SubscribeAsync(cancellationToken);

        public Task AckAsync(DocumentChanged changed, CancellationToken cancellationToken = default)
        {
            lock (Acked)
            {
                Acked.Add(changed);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class StubEmbeddingService : IEmbeddingService
    {
        public string EmbeddingModel => "stub";
        public int Dimensions => 2;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EmbeddedChunk(chunk, new ReadOnlyMemory<float>([1f, 1f]), EmbeddingModel));

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReadOnlyMemory<float>([1f, 1f]));

        public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
            IAsyncEnumerable<DocumentChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in chunks.WithCancellation(cancellationToken))
            {
                yield return await EmbedAsync(chunk, cancellationToken);
            }
        }
    }
}
