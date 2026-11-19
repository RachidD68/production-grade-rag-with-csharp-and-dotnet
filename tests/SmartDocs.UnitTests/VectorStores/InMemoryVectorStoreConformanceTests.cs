using SmartDocs.Core.Abstractions;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.TestSupport;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>The shared storage-key conformance cases, run against <see cref="InMemoryVectorStore"/>.</summary>
public sealed class InMemoryVectorStoreConformanceTests : VectorStoreConformance
{
    protected override Task<IVectorStore> CreateStoreAsync() =>
        Task.FromResult<IVectorStore>(new InMemoryVectorStore("conformance"));

    [Fact]
    public Task Two_versions_of_one_chunk_both_survive() => TwoVersionsOfOneChunkBothSurvive();

    [Fact]
    public Task Two_tenants_with_the_same_document_id_both_survive() => TwoTenantsWithTheSameDocumentIdBothSurvive();

    [Fact]
    public Task Delete_by_storage_key_removes_exactly_one_row() => DeleteByStorageKeyRemovesExactlyOneRow();

    [Fact]
    public Task Delete_by_chunk_id_leaves_stamped_rows() => DeleteByChunkIdLeavesStampedRows();

    [Fact]
    public Task Tenant_prefilter_draws_top_k_from_the_tenant() => TenantPrefilterDrawsTopKFromTheTenant();

    [Fact]
    public Task Stamps_round_trip() => StampsRoundTrip();
}
