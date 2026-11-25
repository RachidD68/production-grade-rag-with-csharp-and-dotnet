using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.DependencyInjection;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;
using QdrantDistance = Qdrant.Client.Grpc.Distance;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// <see cref="QdrantAliasGenerationPointer"/> (the active generation is a Qdrant alias)
/// and <see cref="QdrantGenerationIndexProvisioner"/> (one collection per generation),
/// driven through the real client over <see cref="QdrantFakeGrpc"/>.
/// </summary>
public sealed class QdrantGenerationTests
{
    private const string Alias = "smartdocs";

    // ----- pointer -----------------------------------------------------------

    [Fact]
    public async Task Pointer_reads_null_when_the_alias_is_unset()
    {
        var fake = new QdrantFakeGrpc().WithAliases(("other", "other__g-1"));

        var active = await new QdrantAliasGenerationPointer(fake.Client, Alias).ReadAsync();

        Assert.Null(active);
    }

    [Fact]
    public async Task Pointer_maps_the_alias_target_back_to_a_generation_id()
    {
        var fake = new QdrantFakeGrpc().WithAliases((Alias, "smartdocs__g-20261119-001"));

        var active = await new QdrantAliasGenerationPointer(fake.Client, Alias).ReadAsync();

        Assert.Equal(new ActiveGeneration("g-20261119-001", "smartdocs__g-20261119-001", "smartdocs__g-20261119-001"), active);
    }

    [Fact]
    public void Pointer_kind_is_qdrant_alias()
    {
        Assert.Equal("qdrant-alias", new QdrantAliasGenerationPointer(new QdrantFakeGrpc().Client, Alias).Kind);
    }

    [Fact]
    public async Task Cas_from_unset_creates_the_alias_in_one_request()
    {
        var fake = new QdrantFakeGrpc().WithAliases().On("Collections/UpdateAliases", _ => QdrantFakeGrpc.Ok());

        var swapped = await new QdrantAliasGenerationPointer(fake.Client, Alias).TryCompareAndSwapAsync(null, Generation("g-20261119-001"));

        Assert.True(swapped);
        var action = Assert.Single(Assert.Single(fake.Requests<ChangeAliases>("Collections/UpdateAliases")).Actions);
        Assert.Equal(Alias, action.CreateAlias.AliasName);
        Assert.Equal("smartdocs__g-20261119-001", action.CreateAlias.CollectionName);
    }

    [Fact]
    public async Task Cas_moves_the_alias_with_one_atomic_delete_and_create()
    {
        var fake = new QdrantFakeGrpc()
            .WithAliases((Alias, "smartdocs__g-20261119-001"))
            .On("Collections/UpdateAliases", _ => QdrantFakeGrpc.Ok());
        var pointer = new QdrantAliasGenerationPointer(fake.Client, Alias);
        var expected = await pointer.ReadAsync();

        var swapped = await pointer.TryCompareAndSwapAsync(expected, Generation("g-20261119-002"));

        Assert.True(swapped);
        var actions = Assert.Single(fake.Requests<ChangeAliases>("Collections/UpdateAliases")).Actions;
        Assert.Equal(2, actions.Count);
        Assert.Equal(Alias, actions[0].DeleteAlias.AliasName);
        Assert.Equal(Alias, actions[1].CreateAlias.AliasName);
        Assert.Equal("smartdocs__g-20261119-002", actions[1].CreateAlias.CollectionName);
    }

    [Fact]
    public async Task Cas_with_a_stale_expected_value_fails_and_moves_nothing()
    {
        var fake = new QdrantFakeGrpc().WithAliases((Alias, "smartdocs__g-20261119-002"));
        var stale = new ActiveGeneration("g-20261119-001", "smartdocs__g-20261119-001", "smartdocs__g-20261119-001");

        var swapped = await new QdrantAliasGenerationPointer(fake.Client, Alias).TryCompareAndSwapAsync(stale, Generation("g-20261119-003"));

        Assert.False(swapped);
        Assert.DoesNotContain("Collections/UpdateAliases", fake.Methods);
    }

    [Fact]
    public async Task Cas_expecting_unset_fails_when_the_alias_exists()
    {
        var fake = new QdrantFakeGrpc().WithAliases((Alias, "smartdocs__g-20261119-001"));

        var swapped = await new QdrantAliasGenerationPointer(fake.Client, Alias).TryCompareAndSwapAsync(null, Generation("g-20261119-002"));

        Assert.False(swapped);
        Assert.DoesNotContain("Collections/UpdateAliases", fake.Methods);
    }

    [Fact]
    public async Task Cas_refuses_a_generation_whose_physical_name_is_not_derived_from_the_alias()
    {
        var fake = new QdrantFakeGrpc().WithAliases();
        var foreign = Generation("g-20261119-001") with { PhysicalIndexName = "elsewhere__g-20261119-001" };

        await Assert.ThrowsAsync<ArgumentException>(
            () => new QdrantAliasGenerationPointer(fake.Client, Alias).TryCompareAndSwapAsync(null, foreign).AsTask());
        Assert.Empty(fake.Calls);
    }

    [Theory]
    [InlineData(StatusCode.NotFound)]
    [InlineData(StatusCode.AlreadyExists)]
    public async Task Cas_that_loses_a_race_on_the_alias_update_returns_false(StatusCode code)
    {
        var fake = new QdrantFakeGrpc()
            .WithAliases((Alias, "smartdocs__g-20261119-001"))
            .On("Collections/UpdateAliases", _ => throw new RpcException(new Status(code, "moved by another writer")));
        var pointer = new QdrantAliasGenerationPointer(fake.Client, Alias);
        var expected = await pointer.ReadAsync();

        Assert.False(await pointer.TryCompareAndSwapAsync(expected, Generation("g-20261119-002")));
    }

    [Fact]
    public async Task Cas_still_throws_on_a_transport_failure()
    {
        var fake = new QdrantFakeGrpc()
            .WithAliases()
            .On("Collections/UpdateAliases", _ => throw new RpcException(new Status(StatusCode.Unavailable, "down")));

        var ex = await Assert.ThrowsAsync<RpcException>(
            () => new QdrantAliasGenerationPointer(fake.Client, Alias).TryCompareAndSwapAsync(null, Generation("g-20261119-001")).AsTask());
        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
    }

    // ----- provisioner -------------------------------------------------------

    [Fact]
    public async Task Create_builds_the_collection_with_tenant_and_access_group_indexes()
    {
        var fake = ProvisioningServer(exists: false);

        var store = await new QdrantGenerationIndexProvisioner(fake.Client).CreateAsync(Generation("g-20261119-001"));

        Assert.Equal("smartdocs__g-20261119-001", store.CollectionName);
        var create = Assert.Single(fake.Requests<CreateCollection>("Collections/Create"));
        Assert.Equal("smartdocs__g-20261119-001", create.CollectionName);
        Assert.Equal(768ul, create.VectorsConfig.Params.Size);
        Assert.Equal(QdrantDistance.Cosine, create.VectorsConfig.Params.Distance);

        var indexes = fake.Requests<CreateFieldIndexCollection>("Points/CreateFieldIndex");
        Assert.Equal(["tenant_id", "access_group"], indexes.Select(i => i.FieldName));
        Assert.All(indexes, i => Assert.Equal(FieldType.Keyword, i.FieldType));
        Assert.True(indexes[0].FieldIndexParams.KeywordIndexParams.IsTenant);
        Assert.False(indexes[1].FieldIndexParams?.KeywordIndexParams?.IsTenant ?? false);
        Assert.DoesNotContain(indexes, i => i.FieldName == "index_generation");
    }

    [Fact]
    public async Task Hybrid_create_declares_named_dense_and_sparse_vectors()
    {
        var fake = ProvisioningServer(exists: false);

        await new QdrantGenerationIndexProvisioner(fake.Client, new QdrantHybridVectors()).CreateAsync(Generation("g-20261119-001"));

        var create = Assert.Single(fake.Requests<CreateCollection>("Collections/Create"));
        Assert.Equal(VectorsConfig.ConfigOneofCase.ParamsMap, create.VectorsConfig.ConfigCase);
        var dense = Assert.Single(create.VectorsConfig.ParamsMap.Map);
        Assert.Equal("dense", dense.Key);
        Assert.Equal(768ul, dense.Value.Size);
        Assert.Equal(QdrantDistance.Cosine, dense.Value.Distance);
        var sparse = Assert.Single(create.SparseVectorsConfig.Map);
        Assert.Equal("sparse", sparse.Key);
        Assert.Equal(Modifier.Idf, sparse.Value.Modifier);
        Assert.Equal(["tenant_id", "access_group"], fake.Requests<CreateFieldIndexCollection>("Points/CreateFieldIndex").Select(i => i.FieldName));
    }

    [Fact]
    public async Task Hybrid_create_uses_the_configured_vector_names()
    {
        var fake = ProvisioningServer(exists: false);

        await new QdrantGenerationIndexProvisioner(fake.Client, new QdrantHybridVectors("text-dense", "text-bm25"))
            .CreateAsync(Generation("g-20261119-001"));

        var create = fake.Requests<CreateCollection>("Collections/Create").Single();
        Assert.Equal("text-dense", Assert.Single(create.VectorsConfig.ParamsMap.Map).Key);
        Assert.Equal("text-bm25", Assert.Single(create.SparseVectorsConfig.Map).Key);
    }

    [Fact]
    public async Task A_spec_that_records_the_hybrid_format_is_created_hybrid_without_a_configured_layout()
    {
        var fake = ProvisioningServer(exists: false);
        var generation = Generation("g-20261125-001") with { Spec = Spec() with { IndexFormatVersion = QdrantGenerationIndexProvisioner.HybridIndexFormat } };

        await new QdrantGenerationIndexProvisioner(fake.Client).CreateAsync(generation);

        var create = Assert.Single(fake.Requests<CreateCollection>("Collections/Create"));
        Assert.Equal(VectorsConfig.ConfigOneofCase.ParamsMap, create.VectorsConfig.ConfigCase);
        Assert.Equal("dense", Assert.Single(create.VectorsConfig.ParamsMap.Map).Key);
        var sparse = Assert.Single(create.SparseVectorsConfig.Map);
        Assert.Equal("sparse", sparse.Key);
        Assert.Equal(Modifier.Idf, sparse.Value.Modifier);
    }

    [Fact]
    public void Open_follows_the_layout_the_generation_spec_records()
    {
        var provisioner = new QdrantGenerationIndexProvisioner(new QdrantClient("localhost"));

        var hybrid = Assert.IsType<QdrantVectorStore>(provisioner.Open(
            Generation("g-20261125-001") with { Spec = Spec() with { IndexFormatVersion = QdrantGenerationIndexProvisioner.HybridIndexFormat } }));
        var dense = Assert.IsType<QdrantVectorStore>(provisioner.Open(Generation("g-20261125-002")));

        Assert.Equal(new QdrantHybridVectors(), hybrid.HybridVectors);
        Assert.Null(dense.HybridVectors);
        Assert.True(QdrantGenerationIndexProvisioner.IsHybridFormat("qdrant/hybrid/v1"));
        Assert.False(QdrantGenerationIndexProvisioner.IsHybridFormat(QdrantGenerationIndexProvisioner.DenseIndexFormat));
    }

    [Fact]
    public async Task A_hybrid_generation_store_writes_both_named_vectors_and_searches_the_dense_one()
    {
        var fake = new QdrantFakeGrpc()
            .On("Points/Upsert", _ => QdrantFakeGrpc.Completed())
            .On("Points/Query", _ => new QueryResponse());
        var store = new QdrantGenerationIndexProvisioner(fake.Client, new QdrantHybridVectors()).Open(Generation("g-20261119-001"));

        await store.UpsertAsync([Embedded("Remote work: two days a week, remote.")]);
        await store.SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 3);

        var vectors = Assert.Single(fake.Requests<UpsertPoints>("Points/Upsert").Single().Points).Vectors.Vectors_.Vectors;
        Assert.Equal([1f, 0f, 0f, 0f], vectors["dense"].Dense.Data);
        // Term frequencies under the same hashed indices the hybrid retriever queries with.
        var (values, indices) = SmartDocs.Retrieval.Hybrid.QdrantHybridRetriever.BuildSparseQueryVector("Remote work: two days a week, remote.");
        Assert.Equal(indices, vectors["sparse"].Sparse.Indices);
        Assert.Equal(values, vectors["sparse"].Sparse.Values);
        Assert.Equal("dense", fake.Requests<QueryPoints>("Points/Query").Single().Using);
    }

    [Fact]
    public async Task A_single_vector_generation_store_still_writes_one_unnamed_vector()
    {
        var fake = new QdrantFakeGrpc().On("Points/Upsert", _ => QdrantFakeGrpc.Completed());
        var store = new QdrantGenerationIndexProvisioner(fake.Client).Open(Generation("g-20261119-001"));

        await store.UpsertAsync([Embedded("Remote work.")]);

        var point = Assert.Single(fake.Requests<UpsertPoints>("Points/Upsert").Single().Points);
        Assert.Equal(Vectors.VectorsOptionsOneofCase.Vector, point.Vectors.VectorsOptionsCase);
    }

    [Fact]
    public async Task Create_refuses_a_physical_index_that_already_exists()
    {
        var fake = ProvisioningServer(exists: true);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new QdrantGenerationIndexProvisioner(fake.Client).CreateAsync(Generation("g-20261119-001")));

        Assert.DoesNotContain("Collections/Create", fake.Methods);
    }

    [Fact]
    public void Open_never_calls_the_server()
    {
        var fake = new QdrantFakeGrpc();

        var store = new QdrantGenerationIndexProvisioner(fake.Client).Open(Generation("g-20261119-001"));

        Assert.IsType<QdrantVectorStore>(store);
        Assert.Equal("smartdocs__g-20261119-001", store.CollectionName);
        Assert.Empty(fake.Calls);
    }

    [Theory]
    [InlineData("cosine", QdrantDistance.Cosine)]
    [InlineData("dot", QdrantDistance.Dot)]
    [InlineData("euclid", QdrantDistance.Euclid)]
    public async Task Create_maps_the_embedding_distance(string distance, QdrantDistance expected)
    {
        var fake = ProvisioningServer(exists: false);
        var generation = Generation("g-20261119-001") with
        {
            Spec = Spec() with { Embedding = new EmbeddingProfile("test-model", 768, distance) },
        };

        await new QdrantGenerationIndexProvisioner(fake.Client).CreateAsync(generation);

        Assert.Equal(expected, fake.Requests<CreateCollection>("Collections/Create").Single().VectorsConfig.Params.Distance);
    }

    [Fact]
    public void Open_rejects_an_unknown_distance()
    {
        var generation = Generation("g-20261119-001") with
        {
            Spec = Spec() with { Embedding = new EmbeddingProfile("test-model", 768, "manhattan") },
        };

        Assert.Throws<ArgumentException>(() => new QdrantGenerationIndexProvisioner(new QdrantFakeGrpc().Client).Open(generation));
    }

    [Fact]
    public async Task Drop_refuses_a_collection_an_alias_still_points_at()
    {
        var fake = new QdrantFakeGrpc().WithCollectionExists(_ => true).On("Collections/ListCollectionAliases", _ =>
        {
            var response = new ListAliasesResponse();
            response.Aliases.Add(new AliasDescription { AliasName = Alias, CollectionName = "smartdocs__g-20261119-001" });
            return response;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new QdrantGenerationIndexProvisioner(fake.Client).DropAsync(Generation("g-20261119-001")));

        Assert.DoesNotContain("Collections/Delete", fake.Methods);
    }

    [Fact]
    public async Task Drop_deletes_an_unaliased_collection()
    {
        var fake = new QdrantFakeGrpc()
            .WithCollectionExists(_ => true)
            .On("Collections/ListCollectionAliases", _ => new ListAliasesResponse())
            .On("Collections/Delete", _ => QdrantFakeGrpc.Ok());

        await new QdrantGenerationIndexProvisioner(fake.Client).DropAsync(Generation("g-20261119-001"));

        Assert.Equal("smartdocs__g-20261119-001", fake.Requests<DeleteCollection>("Collections/Delete").Single().CollectionName);
    }

    [Fact]
    public async Task Drop_of_a_collection_that_is_already_gone_returns_without_throwing()
    {
        // Only CollectionExists is scripted: any alias lookup or delete would fail the test.
        var fake = new QdrantFakeGrpc().WithCollectionExists(_ => false);

        await new QdrantGenerationIndexProvisioner(fake.Client).DropAsync(Generation("g-20261119-001"));

        Assert.Equal(["Collections/CollectionExists"], fake.Methods);
    }

    // ----- DI ----------------------------------------------------------------

    [Fact]
    public void Registration_wires_the_alias_pointer_and_the_provisioner()
    {
        using var provider = new ServiceCollection()
            .AddSmartDocsQdrantGenerations(Alias)
            .BuildServiceProvider();

        var pointer = provider.GetRequiredService<IActiveGenerationPointer>();
        Assert.IsType<QdrantAliasGenerationPointer>(pointer);
        Assert.Equal("qdrant-alias", pointer.Kind);
        Assert.IsType<QdrantGenerationIndexProvisioner>(provider.GetRequiredService<IGenerationIndexProvisioner>());
        Assert.Same(provider.GetRequiredService<QdrantClient>(), provider.GetRequiredService<QdrantClient>());
    }

    [Fact]
    public async Task Registering_the_qdrant_hybrid_retriever_provisions_hybrid_generations()
    {
        var fake = ProvisioningServer(exists: false);
        using var provider = new ServiceCollection()
            .AddSingleton(fake.Client)
            .AddSmartDocsHybridRetriever("qdrant", new HybridRetrieverOptions { QdrantCollectionName = Alias })
            .AddSmartDocsQdrantGenerations(Alias)
            .BuildServiceProvider();

        await provider.GetRequiredService<IGenerationIndexProvisioner>().CreateAsync(Generation("g-20261119-001"));

        var create = Assert.Single(fake.Requests<CreateCollection>("Collections/Create"));
        Assert.Equal("dense", Assert.Single(create.VectorsConfig.ParamsMap.Map).Key);
        Assert.Equal("sparse", Assert.Single(create.SparseVectorsConfig.Map).Key);
    }

    [Fact]
    public async Task Without_the_hybrid_retriever_generations_keep_one_unnamed_vector()
    {
        var fake = ProvisioningServer(exists: false);
        using var provider = new ServiceCollection()
            .AddSingleton(fake.Client)
            .AddSmartDocsQdrantGenerations(Alias)
            .BuildServiceProvider();

        await provider.GetRequiredService<IGenerationIndexProvisioner>().CreateAsync(Generation("g-20261119-001"));

        var create = Assert.Single(fake.Requests<CreateCollection>("Collections/Create"));
        Assert.Equal(VectorsConfig.ConfigOneofCase.Params, create.VectorsConfig.ConfigCase);
        Assert.Null(create.SparseVectorsConfig);
    }

    private static SmartDocs.Core.Documents.EmbeddedChunk Embedded(string text)
    {
        var metadata = new SmartDocs.Core.Documents.DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "author", new DateOnly(2026, 1, 1), "Remote work");
        return new SmartDocs.Core.Documents.EmbeddedChunk(
            new SmartDocs.Core.Documents.DocumentChunk("doc-1#0", "doc-1", 0, text, 0, text.Length, metadata),
            new float[] { 1, 0, 0, 0 },
            "test-model");
    }

    private static QdrantFakeGrpc ProvisioningServer(bool exists) => new QdrantFakeGrpc()
        .WithAliases((Alias, "smartdocs__g-20261118-001"))
        .WithCollectionExists(_ => exists)
        .On("Collections/Create", _ => QdrantFakeGrpc.Ok())
        .On("Points/CreateFieldIndex", _ => QdrantFakeGrpc.Completed());

    private static IndexGenerationSpec Spec() =>
        new(new EmbeddingProfile("test-model", 768, "cosine"), "fixed-512", [], "qdrant/hnsw-m16-ef128/v1");

    private static IndexGeneration Generation(string id) =>
        new(id, IndexGenerationState.Preparing, $"{Alias}__{id}", Spec(), 2, DateTimeOffset.UnixEpoch, []);
}
