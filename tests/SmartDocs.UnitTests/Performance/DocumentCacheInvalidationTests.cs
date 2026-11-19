using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// Ch 22 document → chunks → cache-entries invalidation, layered on the Ch 21
/// response/retrieval caches via <see cref="CachedDependencyTracker"/>.
/// </summary>
public sealed class DocumentCacheInvalidationTests
{
    private static readonly float[] EmbeddingVector = [0.1f, 0.2f];

    private static readonly ICacheScope Scope = new SecurityContextCacheScope(new SecurityContext("Internal"));
    private static readonly ResponseCacheIdentity Identity = new("prompt-v1", "test-model");

    private static MemoryDistributedCache NewCache() =>
        new(Options.Create(new MemoryDistributedCacheOptions()));

    private static DocumentChunk Chunk(string docId, int index, string text)
    {
        var meta = new DocumentMetadata(docId, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk($"{docId}#{index}", docId, index, text, 0, text.Length, meta);
    }

    [Fact]
    public async Task InvalidateForDocument_evicts_cited_entries_and_leaves_others()
    {
        var distributed = NewCache();
        var tracker = new CachedDependencyTracker();

        // Retrieval cache citing doc-1's chunk; and a response cache citing doc-1.
        var doc1Retriever = new StubRetriever([new RetrievalResult(Chunk("doc-1", 0, "alpha"), 0.9)]);
        var retrieval = new RetrievalCache(doc1Retriever, distributed, Scope, ttl: null, dependencies: tracker);
        var doc1Pipeline = new StubPipeline(
            new RagResponse("answer", [new RetrievalResult(Chunk("doc-1", 0, "alpha"), 0.9)], 1, "stub"));
        var response = new ResponseCache(doc1Pipeline, distributed, Scope, Identity, ttl: null, dependencies: tracker);

        // An unrelated retrieval entry citing doc-2.
        var doc2Retriever = new StubRetriever([new RetrievalResult(Chunk("doc-2", 0, "zulu"), 0.8)]);
        var unrelated = new RetrievalCache(doc2Retriever, distributed, Scope, ttl: null, dependencies: tracker);

        // Populate all three (store registers cited chunks with the tracker).
        await retrieval.RetrieveAsync("q-doc1", topK: 5);
        await response.AskAsync("question about doc1");
        await unrelated.RetrieveAsync("q-doc2", topK: 5);

        // Sanity: a repeat is served from the cache.
        await retrieval.RetrieveAsync("q-doc1", topK: 5);
        Assert.Equal(1, doc1Retriever.Calls);

        var invalidator = new CacheInvalidator(distributed, tracker);
        await invalidator.InvalidateForDocumentAsync("doc-1");

        // doc-1's response + retrieval entries are gone: the next calls miss.
        await retrieval.RetrieveAsync("q-doc1", topK: 5);
        await response.AskAsync("question about doc1");
        Assert.Equal(2, doc1Retriever.Calls);
        Assert.Equal(2, doc1Pipeline.Calls);

        // The unrelated doc-2 entry survives.
        await unrelated.RetrieveAsync("q-doc2", topK: 5);
        Assert.Equal(1, doc2Retriever.Calls);
    }

    [Fact]
    public async Task InvalidateForDocument_does_not_touch_the_content_keyed_embedding_cache()
    {
        var distributed = NewCache();
        var tracker = new CachedDependencyTracker();

        // A content-addressable embedding cache entry (SHA-keyed) for the same text.
        using var memory = new MemoryCache(new MemoryCacheOptions());
        const string EmbeddingKey = "emb:deadbeef";
        memory.Set(EmbeddingKey, EmbeddingVector);

        var retriever = new StubRetriever([new RetrievalResult(Chunk("doc-1", 0, "alpha"), 0.9)]);
        var retrieval = new RetrievalCache(retriever, distributed, Scope, ttl: null, dependencies: tracker);
        await retrieval.RetrieveAsync("q", topK: 3);

        var invalidator = new CacheInvalidator(distributed, tracker);
        await invalidator.InvalidateForDocumentAsync("doc-1");

        // Retrieval entry evicted; the embedding cache is content-keyed and untouched.
        await retrieval.RetrieveAsync("q", topK: 3);
        Assert.Equal(2, retriever.Calls);
        Assert.True(memory.TryGetValue(EmbeddingKey, out _));
    }

    [Fact]
    public async Task InvalidateForDocument_without_tracker_throws()
    {
        var invalidator = new CacheInvalidator(NewCache());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => invalidator.InvalidateForDocumentAsync("doc-1"));
    }

    private sealed class StubRetriever : IRetriever
    {
        private readonly IReadOnlyList<RetrievalResult> _results;
        public StubRetriever(IReadOnlyList<RetrievalResult> results) => _results = results;
        public int Calls { get; private set; }
        public string Strategy => "stub";
        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string q, int topK, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(_results);
        }
    }

    private sealed class StubPipeline : IRagPipeline
    {
        private readonly RagResponse _response;
        public StubPipeline(RagResponse response) => _response = response;
        public int Calls { get; private set; }
        public Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(_response);
        }

        public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
            string question,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new RagStreamEvent(RagStreamEventKind.Done);
        }
    }
}
