using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Ingestion.Events;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>Ch 22 ingest event consumer: tenant scope, version-guarded ordering, idempotency.</summary>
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
            (docId, _) => { invalidated.Add(docId); return Task.CompletedTask; },
            NullLogger<IngestEventConsumer>.Instance);

        var handled = await consumer.ProcessAsync(new DocumentChanged("doc-1", "tenant-a", 1), default);

        Assert.True(handled);
        Assert.Equal(["doc-1"], reingest.Reingested);
        Assert.Equal(["doc-1"], invalidated);
    }

    [Fact]
    public async Task A_stale_version_event_is_skipped()
    {
        var reingest = new RecordingReingest();
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(), reingest, (_, _) => Task.CompletedTask,
            NullLogger<IngestEventConsumer>.Instance);

        await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 5), default);
        // An older version arrives out of order — must be skipped.
        var handled = await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 3), default);

        Assert.False(handled);
        Assert.Equal(["doc-1"], reingest.Reingested); // only the first ran
    }

    [Fact]
    public async Task A_duplicate_delivery_is_deduped()
    {
        var reingest = new RecordingReingest();
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(), reingest, (_, _) => Task.CompletedTask,
            NullLogger<IngestEventConsumer>.Instance);

        await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 7), default);
        // Exact same (document, version) redelivered — idempotent no-op.
        var handled = await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 7), default);

        Assert.False(handled);
        Assert.Single(reingest.Reingested);
    }

    [Fact]
    public async Task An_event_for_another_tenant_is_ignored()
    {
        var reingest = new RecordingReingest();
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(), reingest, (_, _) => Task.CompletedTask,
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
            feed, reingest, (_, _) => Task.CompletedTask, NullLogger<IngestEventConsumer>.Instance);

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
            feed, reingest, (_, _) => Task.CompletedTask, NullLogger<IngestEventConsumer>.Instance);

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
            feed, reingest, (_, _) => Task.CompletedTask, NullLogger<IngestEventConsumer>.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 4)));
        Assert.Empty(feed.Acked);

        reingest.FailFor = null; // the redelivery succeeds
        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 4)));
        Assert.Single(feed.Acked);
    }

    [Fact]
    public async Task The_version_guard_never_moves_backwards_under_concurrent_events()
    {
        // v2 starts first and stalls; v3 overtakes it and completes; then v2 completes.
        // The guard must stay at 3, so a redelivered v3 is still recognized as done.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reingest = new RecordingReingest { Gate = (_, call) => call == 1 ? release.Task : Task.CompletedTask };
        var consumer = new IngestEventConsumer(
            new ChannelChangeFeed(), reingest, (_, _) => Task.CompletedTask,
            NullLogger<IngestEventConsumer>.Instance);

        var v2 = consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 2));
        Assert.True(await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 3)));
        release.SetResult();
        await v2;

        var redelivered = await consumer.ProcessAsync(new DocumentChanged("doc-1", "t", 3));

        Assert.False(redelivered);
        Assert.Equal(2, reingest.Reingested.Count);
    }

    private sealed class RecordingReingest : IDocumentReingestService
    {
        private int _calls;

        public List<string> Reingested { get; } = [];
        public string? FailFor { get; set; }
        public Exception Failure { get; init; } = new HttpRequestException("embedding provider down");
        public Func<string, int, Task>? Gate { get; init; }

        public async Task ReingestAsync(string documentId, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            lock (Reingested)
            {
                Reingested.Add(documentId);
            }
            if (Gate is not null)
            {
                await Gate(documentId, call);
            }
            if (string.Equals(documentId, FailFor, StringComparison.Ordinal))
            {
                throw Failure;
            }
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
