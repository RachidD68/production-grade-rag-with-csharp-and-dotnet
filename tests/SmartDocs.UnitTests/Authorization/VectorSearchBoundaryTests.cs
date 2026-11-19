using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Retrieval.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Authorization;

/// <summary>
/// Boundary <see cref="DisclosureBoundary.VectorSearch"/>: the store exit
/// (<see cref="AuthorizedVectorStore"/>) and the retriever exit (<see cref="AuthorizingRetriever"/>).
/// </summary>
public sealed class VectorSearchBoundaryTests
{
    [Fact]
    public async Task Search_without_a_context_is_refused()
    {
        var world = new AuthorizationWorld();
        var store = new AuthorizedVectorStore(world.Store, world.Accessor, world.Guard);

        var ex = await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => store.SearchAsync(Axis(0), 3));

        Assert.Equal(DisclosureBoundary.VectorSearch, ex.Boundary);
    }

    [Fact]
    public async Task Two_tenants_with_the_same_document_id_each_see_only_their_own_row()
    {
        var world = new AuthorizationWorld();
        var alice = world.Grant("tenant-a", "alice");
        var bob = world.Grant("tenant-b", "bob");
        await world.PublishAsync("tenant-a", "doc-1", "tenant a policy", Axis(0));
        await world.PublishAsync("tenant-b", "doc-1", "tenant b policy", Axis(0));
        var store = new AuthorizedVectorStore(world.Store, world.Accessor, world.Guard);

        IReadOnlyList<RetrievalResult> forAlice, forBob;
        using (AmbientRetrievalContextAccessor.Begin(alice))
        {
            forAlice = await store.SearchAsync(Axis(0), 5);
        }
        using (AmbientRetrievalContextAccessor.Begin(bob))
        {
            forBob = await store.SearchAsync(Axis(0), 5);
        }

        Assert.Equal("tenant a policy", Assert.Single(forAlice).Chunk.Text);
        Assert.Equal("tenant b policy", Assert.Single(forBob).Chunk.Text);
    }

    [Fact]
    public async Task The_context_filter_is_ANDed_with_the_callers_filter_as_a_pre_filter()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var paris = await world.PublishAsync("tenant-a", "doc-1", "paris", Axis(0));
        var scripted = new ScriptedVectorStore(Hit(paris));
        var store = new AuthorizedVectorStore(scripted, world.Accessor, world.Guard);
        var callerFilter = MetadataFilter.Where(m => m.Office == "Paris");

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            await store.SearchAsync(Axis(0), 1, callerFilter);
        }

        var filter = Assert.Single(scripted.Searches).Filter;
        Assert.NotNull(filter);
        Assert.False(filter.Matches(paris.Metadata with { TenantId = "tenant-b" }));
        Assert.False(filter.Matches(paris.Metadata with { Office = "Montreal" }));
        Assert.True(filter.Matches(paris.Metadata));
    }

    [Fact]
    public async Task Prepared_rows_are_hidden_and_the_over_fetch_refills_k()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        // The three closest rows are prepared (not published); the published ones rank lower.
        for (var i = 0; i < 3; i++)
        {
            await world.PrepareAsync("tenant-a", $"draft-{i}", $"draft {i}", [1f, 0f, 0f, 0f]);
        }
        await world.PublishAsync("tenant-a", "pub-1", "published 1", [0.9f, 0.1f, 0f, 0f]);
        await world.PublishAsync("tenant-a", "pub-2", "published 2", [0.8f, 0.2f, 0f, 0f]);
        var counting = new CountingStore(world.Store);
        var store = new AuthorizedVectorStore(counting, world.Accessor, world.Guard);

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            hits = await store.SearchAsync(Axis(0), 2);
        }

        Assert.Equal(["published 1", "published 2"], hits.Select(h => h.Chunk.Text));
        Assert.Equal([2, 4, 8], counting.Asks);
    }

    [Fact]
    public async Task The_over_fetch_stops_at_MaxCandidates()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        for (var i = 0; i < 6; i++)
        {
            await world.PrepareAsync("tenant-a", $"draft-{i}", $"draft {i}", Axis(0));
        }
        var counting = new CountingStore(world.Store);
        var store = new AuthorizedVectorStore(counting, world.Accessor, world.Guard,
            new AuthorizedSearchOptions { OverFetchFactor = 2, MaxCandidates = 5 });

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            hits = await store.SearchAsync(Axis(0), 2);
        }

        Assert.Empty(hits);
        Assert.Equal([2, 4, 5], counting.Asks);
    }

    [Fact]
    public async Task A_short_page_ends_the_loop_without_another_query()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        await world.PrepareAsync("tenant-a", "draft-0", "draft", Axis(0));
        await world.PublishAsync("tenant-a", "pub-0", "published", Axis(1));
        var counting = new CountingStore(world.Store);
        var store = new AuthorizedVectorStore(counting, world.Accessor, world.Guard);

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            var hits = await store.SearchAsync(Axis(0), 3);
            Assert.Equal("published", Assert.Single(hits).Chunk.Text);
        }

        Assert.Equal([3], counting.Asks);
    }

    [Fact]
    public async Task Writes_and_storage_key_deletes_pass_through()
    {
        var world = new AuthorizationWorld();
        var store = new AuthorizedVectorStore(world.Store, world.Accessor, world.Guard);
        var chunk = await world.PublishAsync("tenant-a", "doc-1", "text", Axis(0));

        await store.DeleteByStorageKeyAsync([chunk.StorageKey]);

        var ctx = world.Grant("tenant-a", "alice");
        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            Assert.Empty(await store.SearchAsync(Axis(0), 3));
        }
        Assert.Equal(world.Store.CollectionName, store.CollectionName);
    }

    [Fact]
    public async Task AuthorizingRetriever_guards_a_retriever_that_bypasses_the_store()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var mine = await world.PublishAsync("tenant-a", "doc-1", "mine", Axis(0));
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "theirs", Axis(0));
        var retriever = new AuthorizingRetriever(new FixedRetriever(Hit(theirs), Hit(mine)), world.Accessor, world.Guard);

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            var hits = await retriever.RetrieveAsync("policy", 5);
            Assert.Equal("mine", Assert.Single(hits).Chunk.Text);
        }

        Assert.Equal("hybrid+authorized", retriever.Strategy);
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => retriever.RetrieveAsync("policy", 5));
    }

    private sealed class CountingStore(IVectorStore inner) : IVectorStore
    {
        public List<int> Asks { get; } = [];

        public string CollectionName => inner.CollectionName;

        public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => inner.EnsureCollectionExistsAsync(cancellationToken);

        public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) => inner.UpsertAsync(chunks, cancellationToken);

        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
            ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default)
        {
            Asks.Add(topK);
            return inner.SearchAsync(queryVector, topK, filter, cancellationToken);
        }

        public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) => inner.DeleteAsync(chunkIds, cancellationToken);
    }

    private sealed class FixedRetriever(params RetrievalResult[] rows) : IRetriever
    {
        public string Strategy => "hybrid";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([.. rows.Take(topK)]);
    }
}
