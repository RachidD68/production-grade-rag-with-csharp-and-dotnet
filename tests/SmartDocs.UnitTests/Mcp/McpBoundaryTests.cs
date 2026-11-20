using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Mcp;
using SmartDocs.Reranking;
using SmartDocs.UnitTests.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Mcp;

/// <summary>
/// The <see cref="DisclosureBoundary.McpTool"/> boundary (Ch13, Ch21): every MCP tool reads
/// the request's ambient <see cref="RetrievalContext"/>, denies a call that has none, and
/// passes its output through the full <c>DisclosureGuard</c> (entitlements, tenant,
/// ownership index, published version) before anything leaves the server.
/// </summary>
[Collection(AuthorizationMeterGroup.Name)]
public sealed class McpBoundaryTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Search_returns_only_the_callers_tenant_when_two_tenants_own_the_same_document_id()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "doc-1", "A's vacation policy", Axis(0));
        await world.PublishAsync("tenant-b", "doc-1", "B's vacation policy", Axis(0));
        var alice = world.Grant("tenant-a", "alice");
        var bob = world.Grant("tenant-b", "bob");
        var tool = SearchTool(world);

        IReadOnlyList<RetrievalResult> forAlice, forBob;
        using (AmbientRetrievalContextAccessor.Begin(alice))
        {
            forAlice = await tool.SearchAsync("vacation", k: 5);
        }
        using (AmbientRetrievalContextAccessor.Begin(bob))
        {
            forBob = await tool.SearchAsync("vacation", k: 5);
        }

        Assert.Equal("A's vacation policy", Assert.Single(forAlice).Chunk.Text);
        Assert.Equal("B's vacation policy", Assert.Single(forBob).Chunk.Text);
    }

    [Fact]
    public async Task SearchAndRerank_never_hands_a_prepared_or_foreign_row_to_the_reranker()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "doc-ok", "published", Axis(0));
        await world.PrepareAsync("tenant-a", "doc-draft", "prepared, not published", Axis(0));
        await world.PublishAsync("tenant-b", "doc-ok", "other tenant", Axis(0));
        var reranker = new RecordingReranker();
        var tool = SearchTool(world, reranker);

        IReadOnlyList<RetrievalResult> results;
        using (AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice")))
        {
            results = await tool.SearchAndRerankAsync("anything", k: 5, candidateCount: 10);
        }

        Assert.Equal("published", Assert.Single(results).Chunk.Text);
        Assert.Equal(["published"], reranker.Seen.Select(h => h.Chunk.Text));
    }

    [Fact]
    public async Task Search_over_fetches_until_k_rows_survive_the_ownership_and_version_checks()
    {
        var world = new AuthorizationWorld();
        for (var i = 0; i < 4; i++)
        {
            await world.PrepareAsync("tenant-a", $"draft-{i}", $"draft {i}", [1f, 0.01f * i, 0f, 0f]);
        }
        for (var i = 0; i < 3; i++)
        {
            await world.PublishAsync("tenant-a", $"doc-{i}", $"published {i}", [1f, 0.5f + (0.1f * i), 0f, 0f]);
        }
        var tool = SearchTool(world);

        IReadOnlyList<RetrievalResult> results;
        using (AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice")))
        {
            results = await tool.SearchAsync("anything", k: 3);
        }

        Assert.Equal(["published 0", "published 1", "published 2"], results.Select(r => r.Chunk.Text));
    }

    [Fact]
    public async Task Every_tool_denies_a_call_that_has_no_retrieval_context()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "doc-1", "text", Axis(0));

        var search = await Assert.ThrowsAsync<RetrievalContextRequiredException>(
            () => SearchTool(world).SearchAsync("q"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(
            () => SearchTool(world).SearchAndRerankAsync("q"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(
            () => GetChunkTool(world, Lookup(world)).GetChunkAsync("doc-1#0"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(
            () => ChunkResource(world, Lookup(world)).ReadChunkAsync("doc-1#0"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(
            () => new IngestTool(new InMemoryIngestSink(), world.Accessor).IngestAsync("content", "hr-policies"));

        Assert.Equal(DisclosureBoundary.McpTool, search.Boundary);
    }

    [Fact]
    public async Task GetChunk_resolves_the_tenant_qualified_key_so_an_id_is_never_ambiguous_across_tenants()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "doc-1", "A's text", Axis(0));
        await world.PublishAsync("tenant-b", "doc-1", "B's text", Axis(0));
        var tool = GetChunkTool(world, Lookup(world));

        ChunkLookupResult forAlice, forBob;
        using (AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice")))
        {
            forAlice = await tool.GetChunkAsync("doc-1#0");
        }
        using (AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-b", "bob")))
        {
            forBob = await tool.GetChunkAsync("doc-1#0");
        }

        Assert.Equal("A's text", forAlice.Chunk?.Text);
        Assert.Equal("tenant-a", forAlice.Chunk?.Metadata.TenantId);
        Assert.Equal("B's text", forBob.Chunk?.Text);
        Assert.Empty(world.Alerts.Incidents);
    }

    [Fact]
    public async Task GetChunk_returns_the_published_version_and_never_a_prepared_one()
    {
        var world = new AuthorizationWorld();
        var published = await world.PublishAsync("tenant-a", "doc-1", "published text", Axis(0));
        var prepared = await world.PrepareAsync("tenant-a", "doc-1", "prepared text", Axis(0));
        var lookup = Lookup(world);
        var tool = GetChunkTool(world, lookup);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice"));
        var before = await tool.GetChunkAsync("doc-1#0");
        await world.PublishPreparedAsync(prepared);
        var after = await tool.GetChunkAsync("doc-1#0");

        Assert.Equal(2, (await lookup.GetVersionsAsync("tenant-a", "doc-1#0")).Count);
        Assert.Equal(published.Metadata.DocumentVersion, before.Chunk?.Metadata.DocumentVersion);
        Assert.Equal("published text", before.Chunk?.Text);
        Assert.Equal("prepared text", after.Chunk?.Text);
    }

    [Fact]
    public async Task GetChunk_withholds_a_foreign_row_a_broken_lookup_returns_and_raises_an_incident()
    {
        var world = new AuthorizationWorld();
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "B's secret", Axis(0));
        var tool = GetChunkTool(world, new TenantIgnoringLookup([theirs]));

        ChunkLookupResult result;
        using (AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice")))
        {
            result = await tool.GetChunkAsync("doc-1#0");
        }

        Assert.Same(ChunkLookupResult.NotFoundOrDenied, result);
        Assert.Equal("tenant-leak-prevented", Assert.Single(world.Alerts.Incidents).Kind);
    }

    [Fact]
    public async Task GetChunk_and_the_resource_conflate_a_denied_chunk_with_a_missing_one()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "doc-secret", "salary bands", Axis(0), level: "Confidential");
        var lookup = Lookup(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice", "Internal"));
        var denied = await GetChunkTool(world, lookup).GetChunkAsync("doc-secret#0");
        var missing = await GetChunkTool(world, lookup).GetChunkAsync("doc-missing#0");
        var deniedBody = await ChunkResource(world, lookup).ReadChunkAsync("doc-secret#0");
        var missingBody = await ChunkResource(world, lookup).ReadChunkAsync("doc-missing#0");

        Assert.Equal(missing, denied);
        Assert.DoesNotContain("salary", deniedBody.Text, StringComparison.Ordinal);
        Assert.Equal(missingBody.Text.Replace("doc-missing", "x", StringComparison.Ordinal),
            deniedBody.Text.Replace("doc-secret", "x", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChunkResource_reads_the_callers_own_row_of_a_shared_chunk_id()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "doc-1", "A's text", Axis(0));
        await world.PublishAsync("tenant-b", "doc-1", "B's text", Axis(0));

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-b", "bob"));
        var contents = await ChunkResource(world, Lookup(world)).ReadChunkAsync("doc-1#0");

        Assert.Equal("smartdocs://chunk/doc-1#0", contents.Uri);
        Assert.Equal("B's text", contents.Text);
    }

    [Fact]
    public async Task After_a_revocation_the_same_context_is_served_inside_the_TTL_and_denied_after_it()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var world = new AuthorizationWorld(Ttl, time);
        await world.PublishAsync("tenant-a", "doc-fin", "budget 2026", Axis(0), group: "finance");
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var search = SearchTool(world);
        var getChunk = GetChunkTool(world, Lookup(world));

        using var scope = AmbientRetrievalContextAccessor.Begin(ctx);
        Assert.Single(await search.SearchAsync("budget"));

        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        time.Advance(Ttl - TimeSpan.FromSeconds(1));
        Assert.Single(await search.SearchAsync("budget"));
        Assert.True((await getChunk.GetChunkAsync("doc-fin#0")).Found);

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(await search.SearchAsync("budget"));
        Assert.False((await getChunk.GetChunkAsync("doc-fin#0")).Found);
    }

    [Fact]
    public async Task Ingest_stamps_the_tenant_of_the_context_and_takes_no_tenant_argument()
    {
        var world = new AuthorizationWorld();
        var sink = new InMemoryIngestSink();
        var tool = new IngestTool(sink, world.Accessor);

        IngestTicket ticket;
        using (AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice")))
        {
            ticket = await tool.IngestAsync("new policy text", "hr-policies");
        }

        Assert.Equal("tenant-a", ticket.TenantId);
        Assert.Equal("tenant-a", Assert.Single(sink.Queued).TenantId);
        var parameters = typeof(IngestTool).GetMethod(nameof(IngestTool.IngestAsync))!.GetParameters();
        Assert.DoesNotContain(parameters, p => p.Name!.Contains("tenant", StringComparison.OrdinalIgnoreCase));
    }

    // --- Composition ---------------------------------------------------------

    private static SearchTool SearchTool(AuthorizationWorld world, IReranker? reranker = null) =>
        new(new AxisEmbeddingService(), world.Store, reranker ?? new RecordingReranker(), world.Accessor, world.Guard);

    private static GetChunkTool GetChunkTool(AuthorizationWorld world, ITenantChunkLookup lookup) =>
        new(lookup, world.Registry, world.Accessor, world.Guard);

    private static ChunkResource ChunkResource(AuthorizationWorld world, ITenantChunkLookup lookup) =>
        new(lookup, world.Registry, world.Accessor, world.Guard);

    // Every row the world wrote, keyed by storage key, as the hosts' lookup holds them.
    private static InMemoryChunkLookup Lookup(AuthorizationWorld world)
    {
        var rows = world.Store.SearchAsync(Axis(0), 1000).GetAwaiter().GetResult();
        return new InMemoryChunkLookup(rows.Select(r => r.Chunk));
    }

    internal sealed class AxisEmbeddingService : IEmbeddingService
    {
        public string EmbeddingModel => "axis-4";

        public int Dimensions => 4;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
            => Task.FromResult(new EmbeddedChunk(chunk, Axis(0), EmbeddingModel));

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default)
            => Task.FromResult<ReadOnlyMemory<float>>(Axis(0));

        public IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
            IAsyncEnumerable<DocumentChunk> chunks, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    internal sealed class RecordingReranker : IReranker
    {
        private readonly List<RetrievalResult> _seen = [];

        public IReadOnlyList<RetrievalResult> Seen => _seen;

        public string Implementation => "recording";

        public Task<IReadOnlyList<RetrievalResult>> RerankAsync(
            string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken cancellationToken = default)
        {
            _seen.AddRange(candidates);
            return Task.FromResult<IReadOnlyList<RetrievalResult>>([.. candidates.Take(topK)]);
        }
    }

    /// <summary>A broken adapter: answers every tenant with the rows it holds.</summary>
    private sealed class TenantIgnoringLookup(IReadOnlyList<DocumentChunk> rows) : ITenantChunkLookup
    {
        public Task<IReadOnlyList<DocumentChunk>> GetVersionsAsync(
            string tenantId, string chunkId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DocumentChunk>>([.. rows.Where(r => r.ChunkId == chunkId)]);
    }
}
