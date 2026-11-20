using RagInDotNet.Samples.TrustByDesign;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// The TrustByDesign replay feeds the cited rows a chunk lookup holds now. A lookup
/// keyed by chunk id alone can return a newer version of the chunk, so a row reaches
/// the replay only when its storage key is the one the citation pinned.
/// </summary>
public sealed class TrustByDesignCitedRowsTests
{
    private const string Tenant = "contoso";

    private static DocumentChunk Chunk(string chunkId, string version, string tenant = Tenant) =>
        new(chunkId, "doc-1", 0, "text of " + version, 0, 10,
            new DocumentMetadata("doc-1", "HR", "HR", "Paris", "Internal", "Policy", 2026, "hr", new DateOnly(2026, 11, 1), "Leave")
            {
                TenantId = tenant,
                DocumentVersion = version,
            });

    private static Citation CitationOf(string chunkId, string version) =>
        new("Leave accrues monthly.", 1, chunkId, "doc-1", "Leave", CitationStatus.Supported, DocumentVersion: version)
        {
            TenantId = Tenant,
        };

    [Fact]
    public async Task The_row_at_the_pinned_storage_key_is_replayed()
    {
        var lookup = new StubLookup(Chunk("c-1", "v1"));

        var rows = await CitedRows.CurrentAsync(lookup, [CitationOf("c-1", "v1")]);

        Assert.Equal(new StorageKey(Tenant, "c-1", "v1"), Assert.Single(rows).Chunk.StorageKey);
    }

    [Fact]
    public async Task A_newer_version_under_the_same_chunk_id_is_not_replayed()
    {
        var lookup = new StubLookup(Chunk("c-1", "v2"));

        var rows = await CitedRows.CurrentAsync(lookup, [CitationOf("c-1", "v1")]);

        Assert.Empty(rows);
    }

    [Fact]
    public async Task A_row_of_another_tenant_under_the_same_chunk_id_is_not_replayed()
    {
        var lookup = new StubLookup(Chunk("c-1", "v1", tenant: "fabrikam"));

        var rows = await CitedRows.CurrentAsync(lookup, [CitationOf("c-1", "v1")]);

        Assert.Empty(rows);
    }

    [Fact]
    public async Task An_erased_row_is_absent()
    {
        var rows = await CitedRows.CurrentAsync(new StubLookup(), [CitationOf("c-1", "v1")]);

        Assert.Empty(rows);
    }

    private sealed class StubLookup(params DocumentChunk[] chunks) : IChunkLookup
    {
        public Task<DocumentChunk?> GetByIdAsync(string chunkId, CancellationToken cancellationToken = default) =>
            Task.FromResult(chunks.FirstOrDefault(c => c.ChunkId == chunkId));
    }
}
