using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Generation;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Retrieval.VectorStores;
using static SmartDocs.UnitTests.Ingestion.DocumentReingestServiceTests;
using static SmartDocs.UnitTests.Ingestion.RegistryFixtures;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// §6: <see cref="CacheInvalidator"/> is an <see cref="IPublicationObserver"/>. Publishing
/// a new document version — including an ACL-only change, which is a new version —
/// evicts the cached answers and retrievals that cited the old version, by storage key
/// and by (tenant, document). Another tenant's entries for the same document id stay.
/// </summary>
public sealed class PublicationInvalidationTests
{
    private const string Generation = "gen-0";
    private static readonly ResponseCacheIdentity Identity = new("prompt-v1", "test-model");

    [Fact]
    public async Task Publishing_a_new_version_evicts_the_answers_that_cited_the_old_one()
    {
        var world = new PublicationWorld();
        var key = Key("tenant-a", "doc-1", Generation);
        await world.PublishAsync(Revision(key, 1, "v1"), "v1");

        var first = await world.Response.AskAsync("allowance");
        await world.Response.AskAsync("allowance");
        Assert.Equal(1, world.Pipeline.Calls);

        await world.PublishAsync(Revision(key, 2, "v2"), "v2");
        var after = await world.Response.AskAsync("allowance");

        Assert.Equal(2, world.Pipeline.Calls);
        Assert.NotEqual(first.Sources[0].Chunk.Metadata.DocumentVersion, after.Sources[0].Chunk.Metadata.DocumentVersion);
        Assert.Equal(Revision(key, 2, "v2").Version, after.Sources[0].Chunk.Metadata.DocumentVersion);
    }

    [Fact]
    public async Task An_acl_only_change_is_a_new_version_and_evicts_the_cached_retrieval()
    {
        var world = new PublicationWorld();
        var key = Key("tenant-a", "doc-1", Generation);
        await world.PublishAsync(Revision(key, 1, "same text", accessGroup: "finance"), "same text");
        await world.Retrieval.RetrieveAsync("allowance", 3);
        await world.Retrieval.RetrieveAsync("allowance", 3);
        Assert.Equal(1, world.Retriever.Calls);

        // Same bytes, same parser, another access group: RevisionFingerprint gives a new version.
        var relabelled = Revision(key, 2, "same text", accessGroup: "hr");
        Assert.NotEqual(Revision(key, 1, "same text", accessGroup: "finance").Version, relabelled.Version);
        await world.PublishAsync(relabelled, "same text");
        var after = Assert.Single(await world.Retrieval.RetrieveAsync("allowance", 3));

        Assert.Equal(2, world.Retriever.Calls);
        Assert.Equal("hr", after.Chunk.Metadata.AccessGroup);
    }

    [Fact]
    public async Task Unpublishing_a_document_evicts_its_cached_answers()
    {
        var world = new PublicationWorld();
        var key = Key("tenant-a", "doc-1", Generation);
        await world.PublishAsync(Revision(key, 1, "v1"), "v1");
        await world.Response.AskAsync("allowance");

        await world.Service.UnpublishAsync(key);
        var after = await world.Response.AskAsync("allowance");

        Assert.Equal(2, world.Pipeline.Calls);
        Assert.Empty(after.Sources);
    }

    [Fact]
    public async Task Publishing_or_unpublishing_evicts_a_query_cache_entry_the_tracker_tracks()
    {
        var world = new PublicationWorld();
        var key = Key("tenant-a", "doc-1", Generation);
        await world.PublishAsync(Revision(key, 1, "v1"), "v1");
        await world.Query.SetAsync("allowance", await world.Pipeline.AskAsync("allowance"));
        Assert.NotNull(await world.Query.TryGetAsync("allowance"));

        // Without a guard the hit would pass ICacheScope.Permits (same tenant, same ACL):
        // only the tracker can tell that v1 is no longer the published version.
        await world.PublishAsync(Revision(key, 2, "v2"), "v2");
        Assert.Null(await world.Query.TryGetAsync("allowance"));

        await world.Query.SetAsync("allowance", await world.Pipeline.AskAsync("allowance"));
        Assert.Equal(Revision(key, 2, "v2").Version,
            (await world.Query.TryGetAsync("allowance"))!.Sources[0].Chunk.Metadata.DocumentVersion);

        await world.Service.UnpublishAsync(key);
        Assert.Null(await world.Query.TryGetAsync("allowance"));
    }

    [Fact]
    public async Task A_query_cache_entry_is_not_stored_when_the_tracker_is_full()
    {
        var memory = new MemoryCache(new MemoryCacheOptions());
        var tracker = new CachedDependencyTracker(maxTrackedEntries: 1);
        Assert.True(tracker.RegisterEntry("other", [Row("tenant-a", "doc-2", "sha-x")]));
        var query = new QueryCache(memory, CacheTestScopes.Internal, dependencies: tracker);

        await query.SetAsync("q", new RagResponse("a", [new RetrievalResult(Row(CacheTestScopes.Tenant, "doc-1", "sha-1"), 0.9)], 1, "s"));

        // An untracked entry could never be evicted by a publication, so it is not cached.
        Assert.Null(await query.TryGetAsync("q"));
    }

    [Fact]
    public async Task A_publication_in_one_tenant_leaves_another_tenants_entries_for_the_same_document_id()
    {
        var distributed = new RecordingDistributedCache(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var tracker = new CachedDependencyTracker();
        var invalidator = new CacheInvalidator(distributed, tracker);
        var rowA = Row("tenant-a", "doc-1", "sha-a1");
        var rowB = Row("tenant-b", "doc-1", "sha-b1");
        await Seed(distributed, tracker, "entry-a", rowA);
        await Seed(distributed, tracker, "entry-b", rowB);

        await invalidator.OnPublishedAsync(new DocumentPublished(
            new DocumentKey(Generation, "tenant-b", "doc-1"), "sha-b2", "sha-b1", [rowB.StorageKey]));

        Assert.NotNull(await distributed.GetAsync("entry-a"));
        Assert.Null(await distributed.GetAsync("entry-b"));
        Assert.Equal(["entry-b"], distributed.RemovedKeys);
    }

    [Fact]
    public async Task A_superseded_storage_key_is_evicted_even_when_the_document_was_never_seen_by_id()
    {
        var distributed = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var tracker = new CachedDependencyTracker();
        var invalidator = new CacheInvalidator(distributed, tracker);
        var row = Row("tenant-a", "doc-1", "sha-a1");
        await Seed(distributed, tracker, "entry", row);

        // The change names another document key but lists the row as superseded.
        await invalidator.OnPublishedAsync(new DocumentPublished(
            new DocumentKey(Generation, "tenant-a", "other"), "sha-x", null, [row.StorageKey]));

        Assert.Null(await distributed.GetAsync("entry"));
    }

    [Fact]
    public async Task The_tenant_aware_invalidation_is_scoped_and_the_document_id_only_one_reaches_every_tenant()
    {
        var distributed = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var tracker = new CachedDependencyTracker();
        var invalidator = new CacheInvalidator(distributed, tracker);
        await Seed(distributed, tracker, "entry-a", Row("tenant-a", "doc-1", "sha-a1"));
        await Seed(distributed, tracker, "entry-b", Row("tenant-b", "doc-1", "sha-b1"));

        await invalidator.InvalidateForDocumentAsync("tenant-a", "doc-1");
        Assert.Null(await distributed.GetAsync("entry-a"));
        Assert.NotNull(await distributed.GetAsync("entry-b"));

        await Seed(distributed, tracker, "entry-a", Row("tenant-a", "doc-1", "sha-a1"));
        await invalidator.InvalidateForDocumentAsync("doc-1");   // no tenant: over-evicts, never under-evicts
        Assert.Null(await distributed.GetAsync("entry-a"));
        Assert.Null(await distributed.GetAsync("entry-b"));
    }

    [Fact]
    public void Publishing_without_a_dependency_tracker_throws()
    {
        var invalidator = new CacheInvalidator(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));

        Assert.Throws<InvalidOperationException>(() => invalidator.OnPublishedAsync(new DocumentPublished(
            new DocumentKey(Generation, "tenant-a", "doc-1"), "v2", "v1", [])).AsTask().GetAwaiter().GetResult());
    }

    private static DocumentChunk Row(string tenant, string documentId, string version) =>
        new($"{documentId}#0", documentId, 0, "text", 0, 4,
            new DocumentMetadata(documentId, "x", "x", "x", "Internal", "Policy", 2026, "x", new DateOnly(2026, 1, 1), "x")
            {
                TenantId = tenant,
                DocumentVersion = version,
            });

    private static async Task Seed(IDistributedCache cache, CachedDependencyTracker tracker, string key, DocumentChunk row)
    {
        Assert.True(tracker.RegisterEntry(key, [row]));
        await cache.SetStringAsync(key, "cached");
    }

    /// <summary>
    /// One generation: a publication service whose observer is the invalidator, and caches over a
    /// retriever that returns the published rows of the store.
    /// </summary>
    private sealed class PublicationWorld
    {
        public PublicationWorld()
        {
            var distributed = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
            var tracker = new CachedDependencyTracker();
            var invalidator = new CacheInvalidator(distributed, tracker, Memory);
            Service = new DocumentPublicationService(new ControllableEmbedder(), Store, Registry, Generation, observers: [invalidator]);
            Retriever = new PublishedRowsRetriever(Store, Registry);
            Pipeline = new QuotingPipeline(Retriever);
            var scope = new RetrievalContextCacheScope(new CacheScopeIsolationTests.FixedAccessor(
                CacheScopeIsolationTests.Ctx("Internal", tenant: "tenant-a", generation: Generation, groups: ["finance", "hr"])));
            Retrieval = new RetrievalCache(Retriever, distributed, scope, dependencies: tracker);
            Response = new ResponseCache(Pipeline, distributed, scope, Identity, dependencies: tracker);
            Query = new QueryCache(Memory, scope, dependencies: tracker);
        }

        public MemoryCache Memory { get; } = new(new MemoryCacheOptions());

        public QueryCache Query { get; }

        public InMemoryVectorStore Store { get; } = new();

        public InMemoryDocumentRegistry Registry { get; } = new();

        public DocumentPublicationService Service { get; }

        public PublishedRowsRetriever Retriever { get; }

        public QuotingPipeline Pipeline { get; }

        public RetrievalCache Retrieval { get; }

        public ResponseCache Response { get; }

        public async Task PublishAsync(DocumentRevision revision, string text)
        {
            var meta = new DocumentMetadata(revision.DocumentId, "hr-policies", "HR", "Paris", "Internal", "Policy",
                2026, "x", new DateOnly(2026, 1, 1), "x");
            DocumentChunk[] chunks = [new($"{revision.DocumentId}#0", revision.DocumentId, 0, text, 0, text.Length, meta)];
            var prepared = await Service.PrepareAsync(revision, chunks);
            var report = await Service.ValidateAsync(prepared);
            Assert.True(report.IsValid, string.Join("; ", report.Problems));
            await Service.PublishAsync(prepared);
        }
    }

    /// <summary>Returns the store rows whose version is the one the registry publishes.</summary>
    internal sealed class PublishedRowsRetriever(InMemoryVectorStore store, IDocumentRegistryReader registry) : IRetriever
    {
        public int Calls { get; private set; }
        public string Strategy => "published";

        public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken ct = default)
        {
            Calls++;
            var rows = await store.SearchAsync(new ReadOnlyMemory<float>([1f, 1f]), 100, cancellationToken: ct);
            var published = new List<RetrievalResult>();
            foreach (var row in rows)
            {
                var record = await registry.GetAsync(
                    new DocumentKey(Generation, row.Chunk.Metadata.TenantId!, row.Chunk.DocumentId), ct);
                if (record?.PublishedVersion is { } version && version == row.Chunk.Metadata.DocumentVersion)
                {
                    published.Add(row);
                }
            }
            return [.. published.Take(topK)];
        }
    }

    internal sealed class QuotingPipeline(IRetriever retriever) : IRagPipeline
    {
        public int Calls { get; private set; }

        public async Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
        {
            Calls++;
            var sources = await retriever.RetrieveAsync(question, 3, ct);
            return new RagResponse(string.Join(" | ", sources.Select(s => s.Chunk.Text)), sources, 1, "quoting");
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
