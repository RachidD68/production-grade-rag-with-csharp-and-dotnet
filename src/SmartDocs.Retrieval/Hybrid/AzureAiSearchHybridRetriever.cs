using System.Collections.Concurrent;
using Azure;
using Azure.Core;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Models;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Filtering;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.Retrieval.Hybrid;

/// <summary>
/// Single-store hybrid retriever over Azure AI Search. A single
/// <see cref="SearchClient.SearchAsync{T}(string, SearchOptions, System.Threading.CancellationToken)"/>
/// call combines the keyword leg (the <c>searchText</c>, scored with Azure's
/// BM25) and the vector leg (a <see cref="VectorizedQuery"/> over the embedding
/// field); Azure AI Search fuses the two internally with Reciprocal Rank Fusion.
/// This is the "the database is the hybrid" path Chapter 14 teaches — dense,
/// sparse, and fusion all happen in the service, not in process (contrast
/// <see cref="SmartDocs.Retrieval.HybridRetriever"/>, which fans out and fuses in .NET).
/// </summary>
/// <remarks>
/// <para>
/// The query embedding is produced by the injected <see cref="IEmbeddingService"/>
/// (mirroring the dense retriever's query-task prefix) and sent on the vector
/// field; the same raw query string drives the keyword leg.
/// </para>
/// <para>
/// The optional semantic ranker (off by default) is a SEPARATE rerank layer: it
/// re-orders the top fused candidates with a cross-encoder-style model AFTER the
/// vector+keyword RRF fusion. It is NOT the fusion step itself — enabling it adds
/// an L2 rerank on top of the hybrid L1 ranking, at additional cost and latency.
/// </para>
/// <para>
/// With an <see cref="IRetrievalContextAccessor"/> the retriever is
/// request-scoped: every query needs an ambient <see cref="RetrievalContext"/>
/// (otherwise it throws <see cref="RetrievalContextRequiredException"/> before any
/// call), sends <c>ctx.ToFilter()</c> as the OData <c>$filter</c> of both legs, and
/// queries <see cref="RetrievalContext.PhysicalIndexName"/>, the index the request
/// was pinned to at start, instead of the configured name (typically the alias).
/// Without an accessor it behaves as in the first edition.
/// </para>
/// <para>
/// Integration adapter: build-verified and correct-by-construction, but not run
/// in CI (it needs a live Azure AI Search index) — the same policy as
/// <see cref="AzureAiSearchVectorStore"/>.
/// </para>
/// </remarks>
public sealed class AzureAiSearchHybridRetriever : IRetriever
{
    private readonly Func<string, SearchClient> _clientFactory;
    private readonly ConcurrentDictionary<string, SearchClient> _clients = new(StringComparer.Ordinal);
    private readonly string _indexName;
    private readonly IEmbeddingService _embeddings;
    private readonly string _vectorFieldName;
    private readonly string? _semanticConfigurationName;
    private readonly IRetrievalContextAccessor? _contextAccessor;

    /// <summary>
    /// Creates the retriever using an admin <see cref="AzureKeyCredential"/>.
    /// </summary>
    /// <param name="endpoint">The Azure AI Search service endpoint.</param>
    /// <param name="indexName">The index to search when no context pins one.</param>
    /// <param name="credential">An <c>AzureKeyCredential</c> (query or admin key) — never hardcoded.</param>
    /// <param name="embeddings">Embeds the query (query-task prefix applied).</param>
    /// <param name="vectorFieldName">The index's vector field. Defaults to the store's <c>vector</c> field.</param>
    /// <param name="semanticConfigurationName">
    /// Optional semantic-configuration name. When set, the semantic ranker reranks
    /// the fused results (a separate L2 layer). <see langword="null"/> (default)
    /// leaves the ranker off.
    /// </param>
    /// <param name="contextAccessor">
    /// When set, each query takes its base filter and its physical index from the
    /// ambient <see cref="RetrievalContext"/>, and a query without one is refused.
    /// </param>
    public AzureAiSearchHybridRetriever(
        Uri endpoint,
        string indexName,
        AzureKeyCredential credential,
        IEmbeddingService embeddings,
        string vectorFieldName = AzureAiSearchVectorStore.VectorFieldName,
        string? semanticConfigurationName = null,
        IRetrievalContextAccessor? contextAccessor = null)
        : this(ClientFactory(endpoint, credential), indexName, embeddings, vectorFieldName, semanticConfigurationName, contextAccessor)
    {
    }

    /// <summary>
    /// Creates the retriever using an Entra ID <see cref="TokenCredential"/>
    /// (e.g. <c>DefaultAzureCredential</c> / managed identity).
    /// </summary>
    /// <param name="endpoint">The Azure AI Search service endpoint.</param>
    /// <param name="indexName">The index to search when no context pins one.</param>
    /// <param name="credential">An Entra ID <see cref="TokenCredential"/>.</param>
    /// <param name="embeddings">Embeds the query (query-task prefix applied).</param>
    /// <param name="vectorFieldName">The index's vector field. Defaults to the store's <c>vector</c> field.</param>
    /// <param name="semanticConfigurationName">
    /// Optional semantic-configuration name. When set, the semantic ranker reranks
    /// the fused results (a separate L2 layer). <see langword="null"/> (default)
    /// leaves the ranker off.
    /// </param>
    /// <param name="contextAccessor">
    /// When set, each query takes its base filter and its physical index from the
    /// ambient <see cref="RetrievalContext"/>, and a query without one is refused.
    /// </param>
    public AzureAiSearchHybridRetriever(
        Uri endpoint,
        string indexName,
        TokenCredential credential,
        IEmbeddingService embeddings,
        string vectorFieldName = AzureAiSearchVectorStore.VectorFieldName,
        string? semanticConfigurationName = null,
        IRetrievalContextAccessor? contextAccessor = null)
        : this(ClientFactory(endpoint, credential), indexName, embeddings, vectorFieldName, semanticConfigurationName, contextAccessor)
    {
    }

    /// <summary>
    /// Creates the retriever over a caller-owned <see cref="SearchIndexClient"/>,
    /// whose <see cref="SearchIndexClient.GetSearchClient"/> serves every physical
    /// index a context pins.
    /// </summary>
    /// <param name="indexClient">The index client of the search service.</param>
    /// <param name="indexName">The index to search when no context pins one.</param>
    /// <param name="embeddings">Embeds the query (query-task prefix applied).</param>
    /// <param name="vectorFieldName">The index's vector field. Defaults to the store's <c>vector</c> field.</param>
    /// <param name="semanticConfigurationName">Optional semantic-configuration name (off when <see langword="null"/>).</param>
    /// <param name="contextAccessor">
    /// When set, each query takes its base filter and its physical index from the
    /// ambient <see cref="RetrievalContext"/>, and a query without one is refused.
    /// </param>
    public AzureAiSearchHybridRetriever(
        SearchIndexClient indexClient,
        string indexName,
        IEmbeddingService embeddings,
        string vectorFieldName = AzureAiSearchVectorStore.VectorFieldName,
        string? semanticConfigurationName = null,
        IRetrievalContextAccessor? contextAccessor = null)
        : this(ClientFactory(indexClient), indexName, embeddings, vectorFieldName, semanticConfigurationName, contextAccessor)
    {
    }

    private AzureAiSearchHybridRetriever(
        Func<string, SearchClient> clientFactory,
        string indexName,
        IEmbeddingService embeddings,
        string vectorFieldName,
        string? semanticConfigurationName,
        IRetrievalContextAccessor? contextAccessor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorFieldName);

        _clientFactory = clientFactory;
        _indexName = indexName;
        _embeddings = embeddings;
        _vectorFieldName = vectorFieldName;
        _semanticConfigurationName = semanticConfigurationName;
        _contextAccessor = contextAccessor;
    }

    public string Strategy => "hybrid-azure";

    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        // Resolve the scope BEFORE any work: with an accessor, no context means no query.
        var (indexName, filter) = ResolveScope();

        var queryVec = await _embeddings.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);
        var options = BuildOptions(queryVec, topK, _vectorFieldName, _semanticConfigurationName, filter);

        // searchText is the keyword (BM25) leg; the VectorizedQuery is the dense
        // leg. Azure AI Search fuses the two server-side with RRF.
        var client = _clients.GetOrAdd(indexName, _clientFactory);
        var response = await client
            .SearchAsync<SearchDocumentRecord>(searchText: query, options, cancellationToken)
            .ConfigureAwait(false);

        var results = new List<RetrievalResult>(topK);
        await foreach (var hit in response.Value.GetResultsAsync().ConfigureAwait(false))
        {
            results.Add(new RetrievalResult(AzureAiSearchVectorStore.BuildChunk(hit.Document), hit.Score ?? 0d));
            if (results.Count >= topK)
            {
                break;
            }
        }
        return results;
    }

    /// <summary>
    /// The index and the OData filter of this query: the configured index and no
    /// filter without an accessor; the pinned physical index and the context filter
    /// with one.
    /// </summary>
    private (string IndexName, string? Filter) ResolveScope()
    {
        if (_contextAccessor is null)
        {
            return (_indexName, null);
        }

        var ctx = _contextAccessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        // RetrievalContext.ToFilter() is built from compiler-supported nodes only, so
        // a null here is a programming error. Never drop the base filter: fail closed.
        var filter = AzureSearchFilterCompiler.TryCompile(ctx.ToFilter())
            ?? throw new InvalidOperationException("The RetrievalContext filter did not compile to OData; the query is refused.");
        // The pointer already hands out the service name; a registry-form name
        // ({alias}__{id}) is mapped the same way the provisioner created it.
        return (AzureSearchGenerationIndexProvisioner.ServiceIndexName(ctx.PhysicalIndexName), filter);
    }

    /// <summary>The search request of one hybrid query. Extracted so it is assertable without a live service.</summary>
    internal static SearchOptions BuildOptions(
        ReadOnlyMemory<float> queryVector,
        int topK,
        string vectorFieldName,
        string? semanticConfigurationName,
        string? filter)
    {
        var options = new SearchOptions
        {
            Size = topK,
            // One $filter applies to both legs: the keyword leg and the vector leg
            // (as a pre-filter on the k-NN candidates).
            Filter = filter,
            VectorSearch = new VectorSearchOptions
            {
                Queries =
                {
                    new VectorizedQuery(queryVector)
                    {
                        KNearestNeighborsCount = topK,
                        Fields = { vectorFieldName },
                    },
                },
            },
        };

        // Optional L2 semantic rerank — a separate layer on top of the hybrid
        // RRF fusion, not the fusion itself. Off unless a config name was given.
        if (!string.IsNullOrWhiteSpace(semanticConfigurationName))
        {
            options.QueryType = SearchQueryType.Semantic;
            options.SemanticSearch = new SemanticSearchOptions
            {
                SemanticConfigurationName = semanticConfigurationName,
            };
        }
        return options;
    }

    private static Func<string, SearchClient> ClientFactory(Uri endpoint, AzureKeyCredential credential)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(credential);
        return name => new SearchClient(endpoint, name, credential);
    }

    private static Func<string, SearchClient> ClientFactory(Uri endpoint, TokenCredential credential)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(credential);
        return name => new SearchClient(endpoint, name, credential);
    }

    private static Func<string, SearchClient> ClientFactory(SearchIndexClient indexClient)
    {
        ArgumentNullException.ThrowIfNull(indexClient);
        return indexClient.GetSearchClient;
    }
}
