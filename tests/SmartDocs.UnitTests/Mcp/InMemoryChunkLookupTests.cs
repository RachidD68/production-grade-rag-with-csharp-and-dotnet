using SmartDocs.Core.Documents;
using SmartDocs.Mcp;

namespace SmartDocs.UnitTests.Mcp;

/// <summary>
/// The tenant-qualified side of <see cref="InMemoryChunkLookup"/>: rows are keyed by
/// <see cref="StorageKey"/>, so two tenants that both own <c>doc-1#0</c> (and two
/// versions of one chunk) never overwrite each other, and a lookup for one tenant
/// never returns another tenant's row.
/// </summary>
public sealed class InMemoryChunkLookupTests
{
    [Fact]
    public async Task Two_tenants_with_the_same_chunk_id_keep_their_own_rows()
    {
        var lookup = new InMemoryChunkLookup(
        [
            Stamped("tenant-a", "doc-1", "v1", "A's text"),
            Stamped("tenant-b", "doc-1", "v1", "B's text"),
        ]);

        var a = Assert.Single(await lookup.GetVersionsAsync("tenant-a", "doc-1#0"));
        var b = Assert.Single(await lookup.GetVersionsAsync("tenant-b", "doc-1#0"));

        Assert.Equal("A's text", a.Text);
        Assert.Equal("B's text", b.Text);
    }

    [Fact]
    public async Task Every_stored_version_of_a_chunk_is_returned_for_its_tenant()
    {
        var lookup = new InMemoryChunkLookup(
        [
            Stamped("tenant-a", "doc-1", "v1", "old"),
            Stamped("tenant-a", "doc-1", "v2", "new"),
        ]);

        var versions = await lookup.GetVersionsAsync("tenant-a", "doc-1#0");

        Assert.Equal(["v1", "v2"], versions.Select(v => v.Metadata.DocumentVersion).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_unknown_tenant_or_chunk_returns_no_rows()
    {
        var lookup = new InMemoryChunkLookup([Stamped("tenant-a", "doc-1", "v1", "text")]);

        Assert.Empty(await lookup.GetVersionsAsync("tenant-b", "doc-1#0"));
        Assert.Empty(await lookup.GetVersionsAsync("tenant-a", "doc-2#0"));
    }

    [Fact]
    public async Task The_by_id_port_still_resolves_an_unstamped_chunk()
    {
        var unstamped = new DocumentChunk("doc-1#0", "doc-1", 0, "legacy", 0, 6, Metadata("doc-1"));
        var lookup = new InMemoryChunkLookup([unstamped]);

        Assert.Same(unstamped, await lookup.GetByIdAsync("doc-1#0"));
        Assert.Empty(await lookup.GetVersionsAsync("tenant-a", "doc-1#0"));
    }

    internal static DocumentChunk Stamped(string tenant, string documentId, string version, string text) =>
        new($"{documentId}#0", documentId, 0, text, 0, text.Length, Metadata(documentId) with
        {
            TenantId = tenant,
            DocumentVersion = version,
        });

    private static DocumentMetadata Metadata(string documentId) =>
        new(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "author", new DateOnly(2026, 1, 1), documentId);
}
