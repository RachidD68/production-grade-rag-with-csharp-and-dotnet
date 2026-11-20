using Qdrant.Client;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.Hybrid;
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

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task A_hybrid_generation_serves_the_qdrant_hybrid_retriever_on_its_pinned_index()
    {
        var alias = $"smartdocs-itest-{Guid.NewGuid():N}";
        using var client = new QdrantClient("localhost", port: 6334);
        var provisioner = new QdrantGenerationIndexProvisioner(client, new QdrantHybridVectors());
        var g1 = Generation(alias, "g-20261119-001");
        try
        {
            var store = await provisioner.CreateAsync(g1);
            await store.UpsertAsync([
                Row("doc-1#0", "Remote work is allowed two days a week.", [1, 0, 0, 0]),
                Row("doc-2#0", "Expense reports are due on the fifth.", [0, 1, 0, 0]),
            ]);

            // Dense path over the named dense vector.
            var dense = await provisioner.Open(g1).SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 1);
            Assert.Equal("doc-1#0", Assert.Single(dense).Chunk.ChunkId);

            // Native hybrid on the pinned physical index (never the alias).
            var accessor = new AmbientRetrievalContextAccessor();
            var retriever = new QdrantHybridRetriever(client, new FixedEmbeddings([0, 1, 0, 0]), alias, contextAccessor: accessor);
            using (AmbientRetrievalContextAccessor.Begin(Context(g1)))
            {
                var hits = await retriever.RetrieveAsync("expense reports", topK: 2);
                Assert.Equal("doc-2#0", hits[0].Chunk.ChunkId);
            }
        }
        finally
        {
            try { await client.DeleteCollectionAsync(g1.PhysicalIndexName); } catch { /* best-effort cleanup */ }
        }
    }

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Drop_of_a_collection_that_is_already_gone_returns()
    {
        using var client = new QdrantClient("localhost", port: 6334);

        await new QdrantGenerationIndexProvisioner(client).DropAsync(Generation($"smartdocs-itest-{Guid.NewGuid():N}", "g-20261119-001"));
    }

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Qdrant_does_not_reject_a_racing_alias_writer_so_only_the_registry_revision_excludes_it()
    {
        var alias = $"smartdocs-itest-{Guid.NewGuid():N}";
        using var client = new QdrantClient("localhost", port: 6334);
        var g1 = Generation(alias, "g-20261119-001");
        var g2 = Generation(alias, "g-20261119-002");
        try
        {
            var provisioner = new QdrantGenerationIndexProvisioner(client);
            await provisioner.CreateAsync(g1);
            await provisioner.CreateAsync(g2);
            await client.CreateAliasAsync(alias, g1.PhysicalIndexName);

            // A first publish that lost the race sends a bare CreateAlias over the winner's
            // alias, and a mover whose alias was already removed sends a DeleteAlias of a
            // missing one. Qdrant applies both without NotFound / AlreadyExists, so the
            // pointer's mapping of those codes to a lost swap never fires on this server.
            await client.UpdateAliasesAsync(
                [new AliasOperations { CreateAlias = new CreateAlias { AliasName = alias, CollectionName = g2.PhysicalIndexName } }]);
            Assert.Equal(g2.Id, (await new QdrantAliasGenerationPointer(client, alias).ReadAsync())?.GenerationId);
            await client.UpdateAliasesAsync(
                [new AliasOperations { DeleteAlias = new DeleteAlias { AliasName = $"smartdocs-itest-{Guid.NewGuid():N}" } }]);
        }
        finally
        {
            try { await client.DeleteAliasAsync(alias); } catch { /* best-effort cleanup */ }
            try { await client.DeleteCollectionAsync(g1.PhysicalIndexName); } catch { /* best-effort cleanup */ }
            try { await client.DeleteCollectionAsync(g2.PhysicalIndexName); } catch { /* best-effort cleanup */ }
        }
    }

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Integral_regions_round_trip_and_a_numeric_tenant_stamp_fails_closed()
    {
        var alias = $"smartdocs-itest-{Guid.NewGuid():N}";
        using var client = new QdrantClient("localhost", port: 6334);
        var g1 = Generation(alias, "g-20261119-001");
        try
        {
            var store = await new QdrantGenerationIndexProvisioner(client).CreateAsync(g1);
            var row = Row("doc-1#0", "Remote work.", [1, 0, 0, 0]);
            row = row with
            {
                Chunk = row.Chunk with
                {
                    Locator = new EvidenceLocator(0, 12, PageNumber: 2, new RegionBox(10, 20, 300, 400), null),
                    Provenance = "hmac-sha256:itest",
                },
            };
            await store.UpsertAsync([row]);

            var hit = Assert.Single(await store.SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 1));
            Assert.Equal(new RegionBox(10, 20, 300, 400), hit.Chunk.Locator?.Region);
            Assert.Equal("hmac-sha256:itest", hit.Chunk.Provenance);

            await client.SetPayloadAsync(g1.PhysicalIndexName, new Dictionary<string, Value> { ["tenant_id"] = 42L }, new Filter());
            await Assert.ThrowsAsync<InvalidDataException>(() => store.SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 1));
        }
        finally
        {
            try { await client.DeleteCollectionAsync(g1.PhysicalIndexName); } catch { /* best-effort cleanup */ }
        }
    }

    private static EmbeddedChunk Row(string chunkId, string text, float[] vector)
    {
        var metadata = new DocumentMetadata(chunkId.Split('#')[0], "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "author", new DateOnly(2026, 1, 1), "t")
        { TenantId = "tenant-a" };
        return new EmbeddedChunk(new DocumentChunk(chunkId, metadata.Id, 0, text, 0, text.Length, metadata), vector, "test-model");
    }

    private static RetrievalContext Context(IndexGeneration generation) => new()
    {
        TenantId = "tenant-a",
        SubjectId = "alice",
        Security = new SecurityContext("Internal"),
        AclPolicyVersion = "itest",
        IndexGeneration = generation.Id,
        PhysicalIndexName = generation.PhysicalIndexName,
        RequestId = "req-itest",
    };

    private sealed class FixedEmbeddings(float[] vector) : IEmbeddingService
    {
        public string EmbeddingModel => "test-model";

        public int Dimensions => vector.Length;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EmbeddedChunk(chunk, vector, EmbeddingModel));

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<ReadOnlyMemory<float>>(vector);

        public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
            IAsyncEnumerable<DocumentChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in chunks.WithCancellation(cancellationToken))
            {
                yield return new EmbeddedChunk(chunk, vector, EmbeddingModel);
            }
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
