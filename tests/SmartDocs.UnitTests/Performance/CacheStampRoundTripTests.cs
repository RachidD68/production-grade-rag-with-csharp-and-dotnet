using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Generation;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// §2.4: the evidence stamps (tenant, access group, document version, index generation,
/// locator, provenance, and so the storage key) survive a round trip through each cache,
/// so a cached answer still pins the evidence it was built from.
/// </summary>
public sealed class CacheStampRoundTripTests
{
    private static readonly ResponseCacheIdentity Identity = new("prompt-v1", "test-model");

    private static readonly DocumentChunk Stamped = new(
        "doc-7#2", "doc-7", 2, "Travel allowance is 40 EUR per day.", 120, 156,
        new DocumentMetadata("doc-7", "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "author", new DateOnly(2026, 3, 1), "Travel policy")
        {
            TenantId = "tenant-a",
            AccessGroup = "finance",
            DocumentVersion = "sha-0123456789abcdef",
            IndexGeneration = "g-1",
        })
    {
        Provenance = "Travel policy > Allowances",
        Locator = new EvidenceLocator(120, 156, PageNumber: 3, new RegionBox(0.1, 0.2, 0.5, 0.05), "Allowances/Daily"),
    };

    private static ICacheScope Scope { get; } = new RetrievalContextCacheScope(
        new CacheScopeIsolationTests.FixedAccessor(CacheScopeIsolationTests.Ctx("Internal", groups: ["finance"])));

    private static MemoryDistributedCache NewCache() => new(Options.Create(new MemoryDistributedCacheOptions()));

    [Fact]
    public async Task RetrievalCache_hit_keeps_every_stamp()
    {
        var cache = new RetrievalCache(new FixedRetriever(), NewCache(), Scope);
        await cache.RetrieveAsync("travel", 3);

        var hit = Assert.Single(await cache.RetrieveAsync("travel", 3));

        AssertSameEvidence(Stamped, hit.Chunk);
    }

    [Fact]
    public async Task ResponseCache_hit_keeps_every_stamp_on_both_paths()
    {
        var pipeline = new FixedPipeline();
        var cache = new ResponseCache(pipeline, NewCache(), Scope, Identity);
        await cache.AskAsync("travel");

        var hit = await cache.AskAsync("travel");
        RagStreamEvent? sources = null;
        await foreach (var ev in cache.AskStreamingAsync("travel"))
        {
            sources ??= ev.Kind == RagStreamEventKind.Sources ? ev : null;
        }

        Assert.Equal(1, pipeline.Calls);
        AssertSameEvidence(Stamped, Assert.Single(hit.Sources).Chunk);
        AssertSameEvidence(Stamped, Assert.Single(sources!.Sources!).Chunk);
    }

    [Fact]
    public void QueryCache_hit_keeps_every_stamp()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new QueryCache(memory, Scope);
        cache.Set("travel", new RagResponse("40 EUR", [new RetrievalResult(Stamped, 0.9)], 1, "dense"));

        Assert.True(cache.TryGet("travel", out var hit));

        AssertSameEvidence(Stamped, Assert.Single(hit!.Sources).Chunk);
    }

    private static void AssertSameEvidence(DocumentChunk expected, DocumentChunk actual)
    {
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Metadata, actual.Metadata);
        Assert.Equal(expected.Locator, actual.Locator);
        Assert.Equal(expected.Provenance, actual.Provenance);
        Assert.Equal(expected.StorageKey, actual.StorageKey);
        Assert.Equal(expected.ToEvidence(), actual.ToEvidence());
    }

    private sealed class FixedRetriever : IRetriever
    {
        public string Strategy => "fixed";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([new RetrievalResult(Stamped, 0.9)]);
    }

    private sealed class FixedPipeline : IRagPipeline
    {
        public int Calls { get; private set; }

        public Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new RagResponse("40 EUR", [new RetrievalResult(Stamped, 0.9)], 1, "dense"));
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
