using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Ingestion.Embeddings;

namespace SmartDocs.UnitTests.Embeddings;

public sealed class EmbeddingServiceTests
{
    private static DocumentMetadata Meta() => new(
        "hr-001", "hr-policies", "HR", "Montreal", "Internal", "Policy",
        2026, "Author", new DateOnly(2026, 1, 1), "Title");

    /// <summary>Stub that records every string handed to the generator.</summary>
    private sealed class RecordingStub : IEmbeddingGenerator<string, Embedding<float>>
    {
        private static readonly float[] Vec = [1f, 2f, 3f];

        public List<string> Received { get; } = [];

        public EmbeddingGeneratorMetadata Metadata { get; } = new("recording-stub");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = values.Select(v =>
            {
                Received.Add(v);
                return new Embedding<float>(Vec);
            }).ToList();
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list));
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    [Fact]
    public async Task Embed_single_chunk_records_model_name()
    {
        var stub = new StubEmbeddingGenerator(_ => [1f, 2f, 3f]);
        var svc = new EmbeddingService(stub, "stub-model", 3, NullLogger<EmbeddingService>.Instance);
        var chunk = new DocumentChunk("hr-001#0", "hr-001", 0, "text", 0, 4, Meta());

        var emb = await svc.EmbedAsync(chunk);

        Assert.Equal("stub-model", emb.EmbeddingModel);
        Assert.Equal(3, emb.Vector.Length);
        Assert.Same(chunk, emb.Chunk);
    }

    [Fact]
    public async Task Embed_stream_preserves_order()
    {
        var counter = 0;
        var stub = new StubEmbeddingGenerator(_ => [counter++]);
        var svc = new EmbeddingService(stub, "stub-model", 1, NullLogger<EmbeddingService>.Instance);

        var chunks = new[]
        {
            new DocumentChunk("a#0", "a", 0, "a", 0, 1, Meta()),
            new DocumentChunk("a#1", "a", 1, "b", 0, 1, Meta()),
            new DocumentChunk("a#2", "a", 2, "c", 0, 1, Meta()),
        };

        var collected = new List<EmbeddedChunk>();
        await foreach (var e in svc.EmbedAsync(ToAsync(chunks)))
        {
            collected.Add(e);
        }

        Assert.Equal(3, collected.Count);
        Assert.Equal("a#0", collected[0].Chunk.ChunkId);
        Assert.Equal("a#2", collected[2].Chunk.ChunkId);
    }

    [Fact]
    public void Constructor_validates_inputs()
    {
        var stub = new StubEmbeddingGenerator(_ => [1f]);
        var log = NullLogger<EmbeddingService>.Instance;

        Assert.Throws<ArgumentNullException>(() => new EmbeddingService(null!, "m", 1, log));
        Assert.Throws<ArgumentException>(() => new EmbeddingService(stub, "  ", 1, log));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EmbeddingService(stub, "m", 0, log));
        Assert.Throws<ArgumentNullException>(() => new EmbeddingService(stub, "m", 1, null!));
    }

    [Fact]
    public async Task Document_prefix_reaches_the_generator()
    {
        var stub = new RecordingStub();
        var svc = new EmbeddingService(
            stub, "stub-model", 3, NullLogger<EmbeddingService>.Instance, EmbeddingPrompt.Nomic);
        var chunk = new DocumentChunk("hr-001#0", "hr-001", 0, "vacation policy", 0, 14, Meta());

        await svc.EmbedAsync(chunk);

        Assert.Single(stub.Received);
        Assert.Equal("search_document: vacation policy", stub.Received[0]);
    }

    [Fact]
    public async Task Query_prefix_reaches_the_generator()
    {
        var stub = new RecordingStub();
        var svc = new EmbeddingService(
            stub, "stub-model", 3, NullLogger<EmbeddingService>.Instance, EmbeddingPrompt.Nomic);

        await svc.EmbedQueryAsync("how many vacation days?");

        Assert.Single(stub.Received);
        Assert.Equal("search_query: how many vacation days?", stub.Received[0]);
    }

    [Fact]
    public async Task None_prompt_passes_text_through_unchanged()
    {
        var stub = new RecordingStub();
        // No prompt argument -> EmbeddingPrompt.None default.
        var svc = new EmbeddingService(stub, "stub-model", 3, NullLogger<EmbeddingService>.Instance);
        var chunk = new DocumentChunk("hr-001#0", "hr-001", 0, "raw text", 0, 8, Meta());

        await svc.EmbedAsync(chunk);
        await svc.EmbedQueryAsync("raw query");

        Assert.Equal(["raw text", "raw query"], stub.Received);
    }

    [Fact]
    public async Task EmbedQueryAsync_returns_the_query_vector()
    {
        var stub = new StubEmbeddingGenerator(_ => [0.1f, 0.2f]);
        var svc = new EmbeddingService(stub, "stub-model", 2, NullLogger<EmbeddingService>.Instance);

        var vec = await svc.EmbedQueryAsync("anything");

        Assert.Equal(2, vec.Length);
        Assert.Equal(0.1f, vec.Span[0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task EmbedQueryAsync_rejects_empty_or_whitespace(string? query)
    {
        var stub = new StubEmbeddingGenerator(_ => [1f]);
        var svc = new EmbeddingService(stub, "stub-model", 1, NullLogger<EmbeddingService>.Instance);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => svc.EmbedQueryAsync(query!));
    }

    /// <summary>Counts provider calls and returns vector [i] for the i-th input it has ever seen.</summary>
    private sealed class CountingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private int _seen;

        public List<int> BatchSizes { get; } = [];

        public EmbeddingGeneratorMetadata Metadata { get; } = new("counting-stub");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var list = values.Select(_ => new Embedding<float>(new float[] { _seen++ })).ToList();
            BatchSizes.Add(list.Count);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list));
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    private static DocumentChunk[] Chunks(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new DocumentChunk($"d#{i}", "d", i, $"text {i}", 0, 6, Meta()))
            .ToArray();

    [Fact]
    public async Task Embed_stream_batches_provider_calls_with_the_default_batch_size_and_keeps_order()
    {
        var generator = new CountingGenerator();
        var svc = new EmbeddingService(generator, "stub-model", 1, NullLogger<EmbeddingService>.Instance);
        var chunks = Chunks(130);

        var collected = new List<EmbeddedChunk>();
        await foreach (var e in svc.EmbedAsync(ToAsync(chunks)))
        {
            collected.Add(e);
        }

        // 130 chunks at the default 64 per call: 64 + 64 + 2, not 130 round trips.
        Assert.Equal(EmbeddingService.DefaultBatchSize, 64);
        Assert.Equal([64, 64, 2], generator.BatchSizes);
        Assert.Equal(chunks.Select(c => c.ChunkId), collected.Select(c => c.Chunk.ChunkId));
        Assert.Equal(Enumerable.Range(0, 130).Select(i => (float)i), collected.Select(c => c.Vector.Span[0]));
        Assert.All(collected, c => Assert.Equal("stub-model", c.EmbeddingModel));
    }

    [Fact]
    public async Task Embed_stream_honors_a_configured_batch_size()
    {
        var generator = new CountingGenerator();
        var svc = new EmbeddingService(
            generator, "stub-model", 1, NullLogger<EmbeddingService>.Instance, batchSize: 4);

        var count = 0;
        await foreach (var _ in svc.EmbedAsync(ToAsync(Chunks(10))))
        {
            count++;
        }

        Assert.Equal(10, count);
        Assert.Equal([4, 4, 2], generator.BatchSizes);
    }

    [Fact]
    public async Task Embed_stream_applies_the_document_prefix_to_every_batched_chunk()
    {
        var stub = new RecordingStub();
        var svc = new EmbeddingService(
            stub, "stub-model", 3, NullLogger<EmbeddingService>.Instance, EmbeddingPrompt.Nomic, batchSize: 2);

        await foreach (var _ in svc.EmbedAsync(ToAsync(Chunks(3))))
        {
        }

        Assert.Equal(["search_document: text 0", "search_document: text 1", "search_document: text 2"], stub.Received);
    }

    [Fact]
    public async Task Embed_stream_observes_cancellation()
    {
        var generator = new CountingGenerator();
        var svc = new EmbeddingService(
            generator, "stub-model", 1, NullLogger<EmbeddingService>.Instance, batchSize: 2);
        using var cts = new CancellationTokenSource();

        var collected = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in svc.EmbedAsync(ToAsync(Chunks(10)), cts.Token))
            {
                if (++collected == 2)
                {
                    await cts.CancelAsync();
                }
            }
        });

        // The first batch was yielded; no further provider call ran after cancellation.
        Assert.Equal(2, collected);
        Assert.Equal([2], generator.BatchSizes);
    }

    [Fact]
    public void Constructor_rejects_a_non_positive_batch_size()
    {
        var stub = new StubEmbeddingGenerator(_ => [1f]);
        var log = NullLogger<EmbeddingService>.Instance;

        Assert.Throws<ArgumentOutOfRangeException>(() => new EmbeddingService(stub, "m", 1, log, batchSize: 0));
    }

    private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
    {
        foreach (var i in items) { await Task.Yield(); yield return i; }
    }
}
