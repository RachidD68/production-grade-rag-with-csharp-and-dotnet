using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.UnitTests.Contracts;

/// <summary>The default <see cref="IVectorStore.DeleteByStorageKeyAsync"/> every pre-existing store inherits.</summary>
public sealed class VectorStoreDeleteContractTests
{
    private sealed class LegacyStore : IVectorStore
    {
        public List<string> Deleted { get; } = [];

        public string CollectionName => "legacy";

        public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([]);

        public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
        {
            Deleted.AddRange(chunkIds);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Unstamped_keys_delegate_to_delete_by_chunk_id()
    {
        var store = new LegacyStore();
        IVectorStore port = store;

        await port.DeleteByStorageKeyAsync([StorageKey.Unstamped("doc-1#0"), StorageKey.Unstamped("doc-1#1")]);

        Assert.Equal(["doc-1#0", "doc-1#1"], store.Deleted);
    }

    [Fact]
    public async Task A_stamped_key_on_a_store_that_does_not_override_throws_naming_the_store()
    {
        var store = new LegacyStore();
        IVectorStore port = store;

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            port.DeleteByStorageKeyAsync([StorageKey.Unstamped("doc-1#0"), new StorageKey("tenant-a", "doc-1#0", null)]));

        Assert.Contains(nameof(LegacyStore), ex.Message, StringComparison.Ordinal);
        Assert.Empty(store.Deleted);
    }
}
