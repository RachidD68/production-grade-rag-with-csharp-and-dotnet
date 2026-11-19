using Qdrant.Client;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.Qdrant;

/// <summary>
/// <see cref="QdrantAliasGenerationPointer"/>, <see cref="QdrantGenerationIndexProvisioner"/>
/// and the alias check of <see cref="QdrantVectorStore.EnsureCollectionExistsAsync"/>
/// against a live Qdrant. Gated behind <c>RUN_QDRANT_INTEGRATION=1</c>.
/// </summary>
[Trait("Category", "RealQdrant")]
public sealed class QdrantGenerationIntegrationTests
{
    private const string GateVar = "RUN_QDRANT_INTEGRATION";
    private const string HowToRun = "start a local Qdrant on localhost:6334 (gRPC)";

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Pointer_cas_succeeds_once_and_fails_on_a_stale_expected_value()
    {
        var alias = $"smartdocs-itest-{Guid.NewGuid():N}";
        using var client = new QdrantClient("localhost", port: 6334);
        var provisioner = new QdrantGenerationIndexProvisioner(client);
        var pointer = new QdrantAliasGenerationPointer(client, alias);
        var g1 = Generation(alias, "g-20261119-001");
        var g2 = Generation(alias, "g-20261119-002");
        try
        {
            await provisioner.CreateAsync(g1);
            await provisioner.CreateAsync(g2);

            Assert.Null(await pointer.ReadAsync());
            Assert.True(await pointer.TryCompareAndSwapAsync(null, g1));
            var atG1 = await pointer.ReadAsync();
            Assert.Equal(new ActiveGeneration(g1.Id, g1.PhysicalIndexName, g1.PhysicalIndexName), atG1);

            Assert.True(await pointer.TryCompareAndSwapAsync(atG1, g2));
            Assert.False(await pointer.TryCompareAndSwapAsync(atG1, g1));   // stale: the alias moved to g2
            Assert.False(await pointer.TryCompareAndSwapAsync(null, g1));   // stale: the alias is set
            Assert.Equal(g2.Id, (await pointer.ReadAsync())?.GenerationId);

            await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.DropAsync(g2));
        }
        finally
        {
            try { await client.DeleteAliasAsync(alias); } catch { /* best-effort cleanup */ }
            try { await client.DeleteCollectionAsync(g1.PhysicalIndexName); } catch { /* best-effort cleanup */ }
            try { await client.DeleteCollectionAsync(g2.PhysicalIndexName); } catch { /* best-effort cleanup */ }
        }
    }

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Ensure_on_the_alias_name_throws_and_creates_nothing()
    {
        var alias = $"smartdocs-itest-{Guid.NewGuid():N}";
        using var client = new QdrantClient("localhost", port: 6334);
        var g1 = Generation(alias, "g-20261119-001");
        try
        {
            await new QdrantGenerationIndexProvisioner(client).CreateAsync(g1);
            await client.CreateAliasAsync(alias, g1.PhysicalIndexName);
            var collectionsBefore = (await client.ListCollectionsAsync()).Order(StringComparer.Ordinal).ToList();

            var reader = new QdrantVectorStore(client, alias, vectorSize: 4);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.EnsureCollectionExistsAsync());

            Assert.Equal($"'{alias}' is an alias; open the generation's physical index", ex.Message);
            Assert.Equal(collectionsBefore, (await client.ListCollectionsAsync()).Order(StringComparer.Ordinal).ToList());
        }
        finally
        {
            try { await client.DeleteAliasAsync(alias); } catch { /* best-effort cleanup */ }
            try { await client.DeleteCollectionAsync(g1.PhysicalIndexName); } catch { /* best-effort cleanup */ }
        }
    }

    private static IndexGeneration Generation(string alias, string id) => new(
        id,
        IndexGenerationState.Preparing,
        $"{alias}__{id}",
        new IndexGenerationSpec(new EmbeddingProfile("test-model", 4, "cosine"), "fixed-512", [], "qdrant/hnsw-m16-ef128/v1"),
        2,
        DateTimeOffset.UnixEpoch,
        []);
}
