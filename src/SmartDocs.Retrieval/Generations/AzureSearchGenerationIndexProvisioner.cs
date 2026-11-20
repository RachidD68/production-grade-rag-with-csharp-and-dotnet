using Azure;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.Retrieval.Generations;

/// <summary>
/// Creates, opens and drops the Azure AI Search index of a generation, built from
/// the generation's <see cref="EmbeddingProfile"/>: its dimensions and its distance
/// (<c>cosine</c>, <c>dot</c> or <c>euclid</c>).
/// </summary>
/// <remarks>
/// <para>
/// Azure AI Search index and alias names allow lowercase letters, digits, dashes
/// and underscores, but no consecutive dashes and no consecutive underscores, so
/// the registry's <see cref="IndexGeneration.PhysicalIndexName"/>
/// <c>{alias}__{id}</c> cannot be created as is. It is created as
/// <c>{alias}-{id}</c> (<see cref="ServiceIndexName"/>); generation ids are
/// <c>g-yyyyMMdd-nnn</c>, so the result keeps single separators. The alias pointer
/// names that same index, so a request pinned through the pointer carries the
/// service name in <c>RetrievalContext.PhysicalIndexName</c> and in
/// <see cref="ActiveGeneration.PhysicalIndexName"/>: compare generations across the
/// pointer and the registry by <see cref="ActiveGeneration.GenerationId"/>, never by
/// physical name.
/// </para>
/// <para>
/// <see cref="Open"/> makes no service call and never creates anything: a reader
/// pinned to a generation queries its existing index. Only <see cref="CreateAsync"/>
/// calls <see cref="AzureAiSearchVectorStore.EnsureCollectionExistsAsync"/>, which
/// also refuses a name that is an alias.
/// </para>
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
    /// <returns>
    /// Whether the generation's service index (<see cref="ServiceIndexName"/>) exists: one
    /// <c>GetIndex</c> call, HTTP 404 is <see langword="false"/>; never <see langword="null"/>.
    /// Any other service failure propagates.
    /// </returns>
    public async ValueTask<bool?> ExistsAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        try
        {
            await _indexClient.GetIndexAsync(ServiceIndexName(generation.PhysicalIndexName), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        try
        {
            await _indexClient.DeleteIndexAsync(ServiceIndexName(generation.PhysicalIndexName), cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Already gone: collect is idempotent.
        }
    }

    /// <summary>
    /// The Azure AI Search name of a physical index: the registry separator
    /// <c>__</c> becomes <c>-</c>; a name that is already a service name is returned
    /// unchanged.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The result is not a valid index name: 2 to 128 characters, lowercase letters,
    /// digits, dashes and underscores, starting and ending alphanumeric, and no two
    /// separators in a row (the service forbids <c>--</c> and <c>__</c>; <c>-_</c> and
    /// <c>_-</c> are refused too, so a mangled registry name never reaches the service).
    /// </exception>
    public static string ServiceIndexName(string physicalIndexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalIndexName);
        var name = physicalIndexName.Replace("__", "-", StringComparison.Ordinal);
        return IsValidServiceName(name)
            ? name
            : throw new ArgumentException(
                $"'{physicalIndexName}' does not map to a valid Azure AI Search index name "
                + "(lowercase letters, digits, single dashes or underscores, alphanumeric at both ends).",
                nameof(physicalIndexName));
    }

    private static bool IsValidServiceName(string name)
    {
        if (name.Length is < 2 or > 128 || !IsLowerAlphanumeric(name[0]) || !IsLowerAlphanumeric(name[^1]))
        {
            return false;
        }
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (IsLowerAlphanumeric(c))
            {
                continue;
            }
            // The last character is alphanumeric, so name[i + 1] exists here.
            if (c is not ('-' or '_') || name[i + 1] is '-' or '_')
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsLowerAlphanumeric(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);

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
            _indexClient, ServiceIndexName(generation.PhysicalIndexName), embedding.Dimensions, MetricOf(embedding.Distance));
    }
}
