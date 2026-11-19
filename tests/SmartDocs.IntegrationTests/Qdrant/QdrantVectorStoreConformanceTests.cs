using Qdrant.Client;
using SmartDocs.Core.Abstractions;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.Qdrant;

/// <summary>
/// The shared storage-key conformance cases, run against a live Qdrant. Gated behind
/// <c>RUN_QDRANT_INTEGRATION=1</c> and a Qdrant on localhost:6334 (gRPC); each case
/// gets its own throwaway collection.
/// </summary>
[Trait("Category", "RealQdrant")]
public sealed class QdrantVectorStoreConformanceTests : VectorStoreConformance, IDisposable
{
    private const string GateVar = "RUN_QDRANT_INTEGRATION";
    private const string HowToRun = "start a local Qdrant on localhost:6334 (gRPC)";

    private readonly QdrantClient _client = new("localhost", port: 6334);

    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        var store = new QdrantVectorStore(_client, $"smartdocs-conformance-{Guid.NewGuid():N}", Dimensions);
        await store.EnsureCollectionExistsAsync();
        return store;
    }

    protected override async Task DisposeStoreAsync(IVectorStore store)
    {
        try { await _client.DeleteCollectionAsync(store.CollectionName); } catch { /* best-effort cleanup */ }
    }

    public void Dispose() => _client.Dispose();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Two_versions_of_one_chunk_both_survive() => TwoVersionsOfOneChunkBothSurvive();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Two_tenants_with_the_same_document_id_both_survive() => TwoTenantsWithTheSameDocumentIdBothSurvive();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Delete_by_storage_key_removes_exactly_one_row() => DeleteByStorageKeyRemovesExactlyOneRow();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Delete_by_chunk_id_leaves_stamped_rows() => DeleteByChunkIdLeavesStampedRows();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Tenant_prefilter_draws_top_k_from_the_tenant() => TenantPrefilterDrawsTopKFromTheTenant();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Stamps_round_trip() => StampsRoundTrip();
}
