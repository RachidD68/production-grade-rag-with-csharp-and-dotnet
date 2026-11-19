using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Ingestion.Indexing;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>
/// Representation rows fold back onto their parent per (tenant, parent chunk id, version):
/// two tenants can both own <c>doc-1#0</c>, and two versions of it coexist until collect.
/// </summary>
public sealed class ParentFoldingTests
{
    private static readonly ReadOnlyMemory<float> Vector = new([1f, 0f]);

    private static RetrievalResult Hit(string chunkId, string? tenant, string? version, double score)
    {
        var meta = new DocumentMetadata("doc-1", "x", "x", "x", "Internal", "Policy", 2026, "x", new DateOnly(2026, 1, 1), "x")
        {
            TenantId = tenant,
            DocumentVersion = version,
        };
        return new RetrievalResult(new DocumentChunk(chunkId, "doc-1", 0, $"{tenant} text", 0, 10, meta), score);
    }

    [Fact]
    public void Two_tenants_children_of_the_same_parent_id_fold_to_two_parents()
    {
        var folded = IndexedRepresentation.CollapseToParents(
        [
            Hit("doc-1#0::query:0", "tenant-a", "v1", 0.9),
            Hit("doc-1#0::query:1", "tenant-b", "v1", 0.8),
            Hit("doc-1#0::query:2", "tenant-a", "v1", 0.7),
            Hit("doc-1#0::query:0", "tenant-b", "v1", 0.6),
        ]);

        Assert.Equal(2, folded.Count);
        Assert.Equal([("tenant-a", 0.9), ("tenant-b", 0.8)], folded.Select(r => (r.Chunk.Metadata.TenantId, r.Score)));
        Assert.All(folded, r => Assert.Equal("doc-1#0", r.Chunk.ChunkId));
        Assert.Equal(
            [new StorageKey("tenant-a", "doc-1#0", "v1"), new StorageKey("tenant-b", "doc-1#0", "v1")],
            folded.Select(r => r.Chunk.StorageKey));
    }

    [Fact]
    public void Two_versions_of_one_parent_fold_separately_and_unstamped_rows_fold_as_before()
    {
        var folded = IndexedRepresentation.CollapseToParents(
        [
            Hit("doc-1#0::query:0", "tenant-a", "v1", 0.9),
            Hit("doc-1#0::query:0", "tenant-a", "v2", 0.8),
            Hit("doc-1#1::query:0", null, null, 0.7),
            Hit("doc-1#1::query:1", null, null, 0.6),
        ]);

        Assert.Equal([("v1", 0.9), ("v2", 0.8), (null, 0.7)], folded.Select(r => (r.Chunk.Metadata.DocumentVersion, r.Score)));
    }

    [Fact]
    public async Task The_parent_resolving_store_passes_storage_key_deletes_through()
    {
        var inner = new InMemoryVectorStore();
        IVectorStore store = new ParentResolvingVectorStore(inner);
        var row = Hit("doc-1#0::query:0", "tenant-a", "v1", 1).Chunk;
        var other = Hit("doc-1#0::query:0", "tenant-b", "v1", 1).Chunk;
        await store.UpsertAsync([new EmbeddedChunk(row, Vector, "m"), new EmbeddedChunk(other, Vector, "m")]);

        await store.DeleteByStorageKeyAsync([row.StorageKey]);

        var left = await inner.SearchAsync(Vector, 10);
        Assert.Equal(["tenant-b"], left.Select(r => r.Chunk.Metadata.TenantId));
    }
}
