using SmartDocs.Core.Documents;
using SmartDocs.Operations.Compliance;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.UnitTests.Contracts;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// <see cref="VectorStoreErasureStore"/> addresses rows by the footprint's tenant: a
/// document id is unique only within a tenant, so erasing one tenant's subject must not
/// touch another tenant's document that has the same id.
/// </summary>
public sealed class VectorStoreErasureStoreTests
{
    private const string Subject = "usr-alice";
    private static readonly ReadOnlyMemory<float> Probe = new float[] { 1f, 0f };

    private static EmbeddedChunk Row(string documentId, string? tenant, string text)
    {
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta(documentId, tenant: tenant), text: text);
        return new EmbeddedChunk(chunk, Probe, "stub");
    }

    private static async Task<IReadOnlyList<DocumentChunk>> AllAsync(InMemoryVectorStore store) =>
        [.. (await store.SearchAsync(Probe, topK: 100)).Select(h => h.Chunk)];

    [Fact]
    public async Task Erasing_one_tenant_leaves_the_other_tenants_row_with_the_same_document_id()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(
        [
            Row("doc-7", "tenant-a", "Alice requested a standing desk."),
            Row("doc-7", "tenant-b", "Bob's unrelated document that reuses the id."),
        ]);
        var inventory = new InMemorySubjectDataInventory();
        inventory.SetTenant(Subject, "tenant-a");
        inventory.AddSourceDocument(Subject, "doc-7");
        var erasure = new VectorStoreErasureStore(store, inventory, Probe);

        var erased = await erasure.EraseAsync(Subject);

        Assert.Equal(1, erased);
        Assert.Equal(0, await erasure.CountRemainingAsync(Subject));
        var left = Assert.Single(await AllAsync(store));
        Assert.Equal("tenant-b", left.Metadata.TenantId);
    }

    [Fact]
    public async Task A_footprint_without_tenant_matches_only_unstamped_rows()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(
        [
            Row("doc-7", null, "Alice requested a standing desk."),
            Row("doc-7", "tenant-b", "Bob's unrelated document that reuses the id."),
        ]);
        var inventory = new InMemorySubjectDataInventory();
        inventory.AddSourceDocument(Subject, "doc-7");
        var erasure = new VectorStoreErasureStore(store, inventory, Probe);

        var erased = await erasure.EraseAsync(Subject);

        Assert.Equal(1, erased);
        Assert.Equal(0, await erasure.CountRemainingAsync(Subject));
        var left = Assert.Single(await AllAsync(store));
        Assert.Equal("tenant-b", left.Metadata.TenantId);
    }
}
