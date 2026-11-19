using Azure;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.Retrieval.Generations;

/// <summary>
/// Creates, opens and drops the Azure AI Search index of a generation. The index is
/// named <see cref="IndexGeneration.PhysicalIndexName"/> (<c>{alias}__{id}</c>) and
/// built from the generation's <see cref="EmbeddingProfile"/>: its dimensions and
/// its distance (<c>cosine</c>, <c>dot</c> or <c>euclid</c>).
/// </summary>
/// <remarks>
/// <see cref="Open"/> makes no service call and never creates anything: a reader
/// pinned to a generation queries its existing index. Only <see cref="CreateAsync"/>
/// calls <see cref="AzureAiSearchVectorStore.EnsureCollectionExistsAsync"/>, which
/// also refuses a name that is an alias.
/// </remarks>
public sealed class AzureSearchGenerationIndexProvisioner : IGenerationIndexProvisioner
{
    private readonly SearchIndexClient _indexClient;

    /// <param name="indexClient">The index client of the search service, shared by every store it opens.</param>
    public AzureSearchGenerationIndexProvisioner(SearchIndexClient indexClient)
    {
        ArgumentNullException.ThrowIfNull(indexClient);
        _indexClient = indexClient;
    }

    /// <inheritdoc />
    public async Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        var store = StoreOf(generation);
        await store.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
        return store;
    }

    /// <inheritdoc />
    public IVectorStore Open(IndexGeneration generation) => StoreOf(generation);

    /// <inheritdoc />
    public async Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        try
        {
            await _indexClient.DeleteIndexAsync(generation.PhysicalIndexName, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone: collect is idempotent.
        }
    }

    /// <summary>Maps an <see cref="EmbeddingProfile.Distance"/> to the HNSW metric.</summary>
    /// <exception cref="NotSupportedException">The distance is not <c>cosine</c>, <c>dot</c> or <c>euclid</c>.</exception>
    internal static VectorSearchAlgorithmMetric MetricOf(string distance) => distance switch
    {
        "cosine" => VectorSearchAlgorithmMetric.Cosine,
        "dot" => VectorSearchAlgorithmMetric.DotProduct,
        "euclid" => VectorSearchAlgorithmMetric.Euclidean,
        _ => throw new NotSupportedException($"Distance '{distance}' has no Azure AI Search metric; use cosine, dot or euclid."),
    };

    private AzureAiSearchVectorStore StoreOf(IndexGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        var embedding = generation.Spec.Embedding;
        return new AzureAiSearchVectorStore(
            _indexClient, generation.PhysicalIndexName, embedding.Dimensions, MetricOf(embedding.Distance));
    }
}
