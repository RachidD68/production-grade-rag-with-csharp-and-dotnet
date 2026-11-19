using SmartDocs.Core.Authorization;
using SmartDocs.Mcp;
using SmartDocs.UnitTests.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;
using static SmartDocs.UnitTests.Mcp.McpBoundaryTests;

namespace SmartDocs.UnitTests.Mcp;

/// <summary>
/// Unit tests for the constructor-DI MCP tool surface. Each tool is constructed
/// directly over an <see cref="AuthorizationWorld"/> (no MCP host) and its method
/// invoked inside an ambient <see cref="RetrievalContext"/> scope, so the tests assert
/// the tool's contract — typed results, by-id lookup, the clearance check, and the
/// ingest write tool — deterministically and offline.
/// </summary>
public sealed class McpToolsTests
{
    [Fact]
    public async Task Search_returns_typed_hits_scoped_to_tenant()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "hr-vacation", "20 days vacation", Axis(0));
        var tool = Search(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice", "Confidential"));
        var results = await tool.SearchAsync("vacation", k: 5);

        var single = Assert.Single(results);
        Assert.Equal("hr-vacation#0", single.Chunk.ChunkId);
        Assert.Equal("20 days vacation", single.Chunk.Text);
        Assert.Equal("tenant-a", single.Chunk.Metadata.TenantId);
    }

    [Fact]
    public async Task SearchAndRerank_returns_typed_reranked_hits()
    {
        // The recording reranker preserves the store order (hr-a is nearer).
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "hr-a", "alpha", [1f, 0f, 0f, 0f]);
        await world.PublishAsync("tenant-a", "hr-b", "bravo", [1f, 0.5f, 0f, 0f]);
        var tool = Search(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice"));
        var results = await tool.SearchAndRerankAsync("anything", k: 5);

        Assert.Equal(["hr-a#0", "hr-b#0"], results.Select(r => r.Chunk.ChunkId));
    }

    [Fact]
    public async Task Search_drops_hits_outside_the_principal_clearance()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "pub", "public text", Axis(0), level: "Public");
        await world.PublishAsync("tenant-a", "secret", "confidential text", Axis(0), level: "Confidential");
        var tool = Search(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice", "Public"));
        var results = await tool.SearchAsync("anything", k: 10);

        Assert.Equal("pub#0", Assert.Single(results).Chunk.ChunkId);
    }

    [Fact]
    public async Task GetChunk_returns_the_chunk_by_id()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "hr-vacation", "20 days vacation", Axis(0));
        var tool = GetChunk(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice"));
        var result = await tool.GetChunkAsync("hr-vacation#0");

        Assert.True(result.Found);
        Assert.Equal("ok", result.Reason);
        Assert.Equal("20 days vacation", result.Chunk!.Text);
    }

    [Fact]
    public async Task GetChunk_returns_not_found_for_unknown_id()
    {
        var world = new AuthorizationWorld();
        var tool = GetChunk(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice"));
        var result = await tool.GetChunkAsync("does-not-exist#0");

        Assert.False(result.Found);
        Assert.Null(result.Chunk);
    }

    [Fact]
    public async Task GetChunk_denies_a_chunk_outside_the_principal_clearance()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "secret", "confidential text", Axis(0), level: "Confidential");
        var tool = GetChunk(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice", "Public"));
        var result = await tool.GetChunkAsync("secret#0");

        // Denied — and indistinguishable from not-found by design.
        Assert.False(result.Found);
        Assert.Null(result.Chunk);
        Assert.Equal("not-found-or-denied", result.Reason);
    }

    [Fact]
    public async Task ChunkResource_returns_text_for_an_authorized_chunk()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "hr-vacation", "20 days vacation", Axis(0));
        var resource = Resource(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice"));
        var contents = await resource.ReadChunkAsync("hr-vacation#0");

        Assert.Equal("smartdocs://chunk/hr-vacation#0", contents.Uri);
        Assert.Equal("20 days vacation", contents.Text);
    }

    [Fact]
    public async Task ChunkResource_denies_a_chunk_outside_the_principal_clearance()
    {
        var world = new AuthorizationWorld();
        await world.PublishAsync("tenant-a", "secret", "confidential text", Axis(0), level: "Confidential");
        var resource = Resource(world);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice", "Public"));
        var contents = await resource.ReadChunkAsync("secret#0");

        // The body must NOT leak the confidential text.
        Assert.DoesNotContain("confidential text", contents.Text, StringComparison.Ordinal);
        Assert.Contains("not authorized", contents.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Ingest_returns_a_tracking_id()
    {
        var world = new AuthorizationWorld();
        var sink = new InMemoryIngestSink();
        var tool = new IngestTool(sink, world.Accessor);

        using var scope = AmbientRetrievalContextAccessor.Begin(world.Grant("tenant-a", "alice"));
        var ticket = await tool.IngestAsync("some content", "hr-policies");

        Assert.False(string.IsNullOrWhiteSpace(ticket.TrackingId));
        Assert.Equal("hr-policies", ticket.Silo);
        Assert.Equal("queued", ticket.Status);
        Assert.Single(sink.Queued);
    }

    // --- Composition ---------------------------------------------------------

    private static SearchTool Search(AuthorizationWorld world) =>
        new(new AxisEmbeddingService(), world.Store, new RecordingReranker(), world.Accessor, world.Guard);

    private static GetChunkTool GetChunk(AuthorizationWorld world) =>
        new(LookupOf(world), world.Registry, world.Accessor, world.Guard);

    private static ChunkResource Resource(AuthorizationWorld world) =>
        new(LookupOf(world), world.Registry, world.Accessor, world.Guard);

    private static InMemoryChunkLookup LookupOf(AuthorizationWorld world) =>
        new(world.Store.SearchAsync(Axis(0), 1000).GetAwaiter().GetResult().Select(r => r.Chunk));
}
