using Azure;
using Azure.Search.Documents.Indexes;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.AzureSearch;

/// <summary>
/// The storage-key conformance cases (<see cref="VectorStoreConformance"/>) against a
/// live Azure AI Search service: two tenants and two versions of one chunk id coexist,
/// deletes address one storage key, and a tenant filter is a server-side pre-filter.
/// Gated behind <c>RUN_AZURE_SEARCH_INTEGRATION=1</c> plus <c>AZURE_SEARCH_ENDPOINT</c>
/// and <c>AZURE_SEARCH_API_KEY</c>. Each case runs in its own throw-away index.
/// </summary>
[Trait("Category", "RealAzureSearch")]
public sealed class AzureAiSearchConformanceTests : VectorStoreConformance
{
    private const string GateVar = "RUN_AZURE_SEARCH_INTEGRATION";
    private const string HowToRun = "set AZURE_SEARCH_ENDPOINT and AZURE_SEARCH_API_KEY";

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

    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        var store = new AzureAiSearchVectorStore(Service.Client, $"smartdocs-conf-{Guid.NewGuid():N}", Dimensions);
        await store.EnsureCollectionExistsAsync();
        return new SettlingStore(store);
    }

    protected override async Task DisposeStoreAsync(IVectorStore store)
    {
        try
        {
            await Service.Client.DeleteIndexAsync(store.CollectionName, CancellationToken.None);
        }
        catch (RequestFailedException)
        {
            // best-effort cleanup
        }
    }

    /// <summary>The live service the gate names.</summary>
    internal static class Service
    {
        private static readonly Lazy<SearchIndexClient> LazyClient = new(() =>
        {
            var endpoint = Environment.GetEnvironmentVariable("AZURE_SEARCH_ENDPOINT");
            var apiKey = Environment.GetEnvironmentVariable("AZURE_SEARCH_API_KEY");
            Assert.False(string.IsNullOrWhiteSpace(endpoint), "AZURE_SEARCH_ENDPOINT must be set when the gate is on.");
            Assert.False(string.IsNullOrWhiteSpace(apiKey), "AZURE_SEARCH_API_KEY must be set when the gate is on.");
            return new SearchIndexClient(new Uri(endpoint!), new AzureKeyCredential(apiKey!));
        });

        public static SearchIndexClient Client => LazyClient.Value;
    }

    /// <summary>
    /// Azure AI Search indexing is near-real-time, not immediate: a document is
    /// searchable about a second after the upload returns. The decorator waits after
    /// every write so the shared cases can search right away.
    /// </summary>
    private sealed class SettlingStore(IVectorStore inner) : IVectorStore
    {
        private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

        public string CollectionName => inner.CollectionName;

        public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) =>
            inner.EnsureCollectionExistsAsync(cancellationToken);

        public async Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
        {
            await inner.UpsertAsync(chunks, cancellationToken);
            await Task.Delay(Settle, cancellationToken);
        }

        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
            ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryVector, topK, filter, cancellationToken);

        public async Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
        {
            await inner.DeleteAsync(chunkIds, cancellationToken);
            await Task.Delay(Settle, cancellationToken);
        }

        public async Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
        {
            await inner.DeleteByStorageKeyAsync(keys, cancellationToken);
            await Task.Delay(Settle, cancellationToken);
        }
    }
}
