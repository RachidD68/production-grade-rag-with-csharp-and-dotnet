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

    private static EmbeddedChunk Row(string documentId, string? tenant, string text, int index = 0)
    {
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta(documentId, tenant: tenant), index, text);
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
    public async Task A_tenant_footprint_also_erases_the_unstamped_legacy_rows_of_its_documents()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(
        [
            Row("doc-7", null, "Alice requested a standing desk (first-edition row)."),
            Row("doc-7", "tenant-a", "Alice requested a standing desk.", index: 1),
            Row("doc-7", "tenant-b", "Bob's unrelated document that reuses the id."),
        ]);
        var inventory = new InMemorySubjectDataInventory();
        inventory.SetTenant(Subject, "tenant-a");
        inventory.AddSourceDocument(Subject, "doc-7");
        var erasure = new VectorStoreErasureStore(store, inventory, Probe);

        var erased = await erasure.EraseAsync(Subject);

        // Matching only the stamped tenant would leave the unstamped row stored while the
        // receipt verifies zero remaining.
        Assert.Equal(2, erased);
        Assert.Equal(0, await erasure.CountRemainingAsync(Subject));
        var left = Assert.Single(await AllAsync(store));
        Assert.Equal("tenant-b", left.Metadata.TenantId);
    }

    [Fact]
    public async Task A_footprint_without_tenant_erases_unstamped_rows()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(
        [
            Row("doc-7", null, "Alice requested a standing desk."),
            Row("doc-9", "tenant-b", "Bob's unrelated document."),
        ]);
        var inventory = new InMemorySubjectDataInventory();
        inventory.AddSourceDocument(Subject, "doc-7");
        var erasure = new VectorStoreErasureStore(store, inventory, Probe);

        var erased = await erasure.EraseAsync(Subject);

        Assert.Equal(1, erased);
        Assert.Equal(0, await erasure.CountRemainingAsync(Subject));
        var left = Assert.Single(await AllAsync(store));
        Assert.Equal("doc-9", left.DocumentId);
    }

    [Fact]
    public async Task A_footprint_without_tenant_fails_closed_when_a_stamped_row_shares_the_document_id()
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

        await Assert.ThrowsAsync<InvalidOperationException>(() => erasure.EraseAsync(Subject));
        await Assert.ThrowsAsync<InvalidOperationException>(() => erasure.CountRemainingAsync(Subject));
        Assert.Equal(2, (await AllAsync(store)).Count);
    }

    [Fact]
    public async Task A_footprint_without_tenant_never_verifies_an_erasure_of_stamped_rows()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(
        [
            Row("doc-7", "tenant-a", "Alice requested a standing desk."),
            Row("doc-7", "tenant-a", "Alice's second chunk.", index: 1),
        ]);
        var inventory = new InMemorySubjectDataInventory();
        inventory.AddSourceDocument(Subject, "doc-7");
        var erasure = new VectorStoreErasureStore(store, inventory, Probe);

        // Matching only unstamped rows would erase 0 and verify 0 while both rows are served.
        await Assert.ThrowsAsync<InvalidOperationException>(() => erasure.EraseAsync(Subject));
        await Assert.ThrowsAsync<InvalidOperationException>(() => erasure.CountRemainingAsync(Subject));
    }
}
