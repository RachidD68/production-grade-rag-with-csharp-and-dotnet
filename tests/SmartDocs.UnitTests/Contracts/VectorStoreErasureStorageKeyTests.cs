using SmartDocs.Core.Documents;
using SmartDocs.Operations.Compliance;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Contracts;

/// <summary>
/// <see cref="VectorStoreErasureStore"/> deletes by <see cref="StorageKey"/>, so it also
/// erases tenant- and version-stamped rows, which a chunk-id delete leaves in place.
/// </summary>
public sealed class VectorStoreErasureStorageKeyTests
{
    private static readonly ReadOnlyMemory<float> Probe = new float[] { 1f, 0f };

    private static EmbeddedChunk Row(string documentId, string? version, string text)
    {
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta(documentId, version: version), text: text);
        return new EmbeddedChunk(chunk, Probe, "stub");
    }

    [Fact]
    public async Task Stamped_rows_of_every_version_are_erased_and_verified()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(
        [
            Row("usr-alice", "sha-v1", "Alice requested a standing desk."),
            Row("usr-alice", "sha-v2", "Alice requested a standing desk (v2)."),
            Row("hr-001", "sha-v1", "25 vacation days per year."),
        ]);
        var inventory = new InMemorySubjectDataInventory();
        inventory.SetTenant("usr-alice", "tenant-a");
        inventory.AddSourceDocument("usr-alice", "usr-alice");
        var erasure = new VectorStoreErasureStore(store, inventory, Probe);

        var erased = await erasure.EraseAsync("usr-alice");

        Assert.Equal(2, erased);
        Assert.Equal(0, await erasure.CountRemainingAsync("usr-alice"));
        var left = Assert.Single(await store.SearchAsync(Probe, topK: 10));
        Assert.Equal("hr-001", left.Chunk.DocumentId);
    }
}
