using System.Globalization;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Retrieval.Filtering;

namespace SmartDocs.Retrieval.VectorStores;

/// <summary>
/// Azure AI Search-backed <see cref="IVectorStore"/>. Uses the official
/// <c>Azure.Search.Documents</c> SDK: a <see cref="SearchIndexClient"/> to
/// create/update the index and a <see cref="SearchClient"/> for upsert,
/// vector search, and delete.
/// </summary>
/// <remarks>
/// <para>
/// Each <see cref="EmbeddedChunk"/> becomes one search document. The document
/// key is a URL-safe base64 encoding of the chunk's
/// <see cref="StorageKey.ToPointKey"/> — Azure document keys only allow
/// <c>[A-Za-z0-9_-=]</c>, so the raw <c>{DocumentId}#{ChunkIndex}</c> id cannot
/// be used directly. An unstamped row's point key is its chunk id, so its key is
/// the first edition's; a tenant- or version-stamped row gets its own document,
/// so two tenants can both own <c>doc-1#0</c> and two versions of one chunk
/// coexist between publish and collect. The chunk text and full <see cref="DocumentMetadata"/>
/// ride in retrievable fields so a search round-trip reconstructs a complete
/// <see cref="DocumentChunk"/> without a separate document store — the same
/// payload-co-location decision the Qdrant adapter makes.
/// </para>
/// <para>
/// The index is created with a cosine HNSW vector profile over a
/// <c>Collection(Edm.Single)</c> field. Search runs a vectorized k-NN query via
/// <see cref="VectorizedQuery"/>; no query text is sent (embedding happens
/// before the store, per <see cref="IVectorStore"/>).
/// </para>
/// <para>
/// The four row stamps (<c>tenant_id</c>, <c>access_group</c>,
/// <c>document_version</c>, <c>index_generation</c>) and the evidence locator ride
/// in the document. <c>tenant_id</c> and <c>access_group</c> are filterable, so a
/// <c>RetrievalContext</c> filter is a server-side pre-filter; <c>index_generation</c>
/// is an audit stamp only, because a request is pinned to the generation's physical
/// index rather than filtered by generation.
/// </para>
/// <para>
/// <see cref="EnsureCollectionExistsAsync"/> refuses an alias name: a reader opens
/// the physical index of its pinned generation, and only a provisioner creates one.
/// </para>
/// </remarks>
public sealed class AzureAiSearchVectorStore : IVectorStore
{
    internal const string VectorProfileName = "smartdocs-vector-profile";
    internal const string HnswConfigName = "smartdocs-hnsw";
    internal const string VectorFieldName = "vector";
    internal const string KeyFieldName = "id";

    private readonly SearchIndexClient _indexClient;
    private readonly SearchClient _searchClient;
    private readonly int _vectorSize;
    private readonly VectorSearchAlgorithmMetric _metric = VectorSearchAlgorithmMetric.Cosine;

    /// <param name="endpoint">The Azure AI Search service endpoint, e.g. <c>https://my-svc.search.windows.net</c>.</param>
    /// <param name="indexName">The index backing this store (its <see cref="CollectionName"/>).</param>
    /// <param name="vectorSize">Embedding dimensionality. Must match the model used at index time.</param>
    /// <param name="credential">
    /// An <c>AzureKeyCredential</c> (admin key). No credentials are hardcoded —
    /// pass them from configuration. Use the <see cref="TokenCredential"/>
    /// overload for Entra ID / managed identity.
    /// </param>
    public AzureAiSearchVectorStore(
        Uri endpoint,
        string indexName,
        int vectorSize,
        AzureKeyCredential credential)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(vectorSize);
        ArgumentNullException.ThrowIfNull(credential);

        CollectionName = indexName;
        _vectorSize = vectorSize;
        _indexClient = new SearchIndexClient(endpoint, credential);
        _searchClient = new SearchClient(endpoint, indexName, credential);
    }

    /// <param name="endpoint">The Azure AI Search service endpoint.</param>
    /// <param name="indexName">The index backing this store.</param>
    /// <param name="vectorSize">Embedding dimensionality.</param>
    /// <param name="credential">An Entra ID <see cref="TokenCredential"/> (e.g. <c>DefaultAzureCredential</c>).</param>
    public AzureAiSearchVectorStore(
        Uri endpoint,
        string indexName,
        int vectorSize,
        TokenCredential credential)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(vectorSize);
        ArgumentNullException.ThrowIfNull(credential);

        CollectionName = indexName;
        _vectorSize = vectorSize;
        _indexClient = new SearchIndexClient(endpoint, credential);
        _searchClient = new SearchClient(endpoint, indexName, credential);
    }

    /// <summary>
    /// Creates the store over a caller-owned <see cref="SearchIndexClient"/>, which the
    /// generation provisioner shares across the physical indexes it opens.
    /// </summary>
    /// <param name="indexClient">The index client; its <see cref="SearchIndexClient.GetSearchClient"/> serves the documents.</param>
    /// <param name="indexName">The physical index backing this store (never an alias).</param>
    /// <param name="vectorSize">Embedding dimensionality.</param>
    /// <param name="metric">The HNSW similarity metric. Default cosine.</param>
    public AzureAiSearchVectorStore(
        SearchIndexClient indexClient,
        string indexName,
        int vectorSize,
        VectorSearchAlgorithmMetric? metric = null)
    {
        ArgumentNullException.ThrowIfNull(indexClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(vectorSize);

        CollectionName = indexName;
        _vectorSize = vectorSize;
        _metric = metric ?? VectorSearchAlgorithmMetric.Cosine;
        _indexClient = indexClient;
        _searchClient = indexClient.GetSearchClient(indexName);
    }

    public string CollectionName { get; }

    /// <summary>
    /// Creates the index if it does not exist, after checking that
    /// <see cref="CollectionName"/> is not an alias.
    /// </summary>
    /// <exception cref="InvalidOperationException">The name is an alias: open the generation's physical index instead.</exception>
    public async Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        // Readers never open the alias name, and creating an index under it would
        // fail on the service: say why instead.
        if (await IsAliasAsync(_indexClient, CollectionName, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"'{CollectionName}' is an alias; open the generation's physical index");
        }

        var index = BuildIndex(CollectionName, _vectorSize, _metric);
        // CreateOrUpdate is idempotent: creates on first call, no-ops when the
        // schema already matches. Mirrors Qdrant's EnsureCollectionExistsAsync.
        await _indexClient.CreateOrUpdateIndexAsync(index, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var docs = chunks.Select(ToSearchDocument).ToList();
        if (docs.Count == 0)
        {
            return;
        }
        await _searchClient.MergeOrUploadDocumentsAsync(docs, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        // Prefer a true pre-filter: translate the MetadataFilter into an OData
        // $filter that Azure AI Search evaluates server-side over the filterable
        // fields. The filter is compiled conjunct by conjunct, so a caller clause
        // the translator does not cover (title, a StartsWith...) does not push the
        // RetrievalContext clauses (tenant, ACL) out of the pre-filter: only that
        // remainder falls back to in-process post-filtering on filter.Matches.
        var (odata, usePostFilter) = filter is null
            ? (null, false)
            : AzureSearchFilterCompiler.CompileConjuncts(filter);

        var options = new SearchOptions
        {
            // When post-filtering we over-fetch so the in-process pass can still
            // yield up to topK after dropping non-matching hits.
            Size = usePostFilter ? topK * 4 : topK,
            Filter = odata,
            VectorSearch = new VectorSearchOptions
            {
                Queries =
                {
                    new VectorizedQuery(queryVector)
                    {
                        KNearestNeighborsCount = usePostFilter ? topK * 4 : topK,
                        Fields = { VectorFieldName },
                    },
                },
            },
        };

        // searchText null => pure vector k-NN (no BM25 leg). Hybrid is Ch 14.
        var response = await _searchClient
            .SearchAsync<SearchDocumentRecord>(searchText: null, options, cancellationToken)
            .ConfigureAwait(false);

        var results = new List<RetrievalResult>(topK);
        await foreach (var hit in response.Value.GetResultsAsync().ConfigureAwait(false))
        {
            var chunk = BuildChunk(hit.Document);
            // post-filter fallback: only when part of the filter did not translate.
            // The whole filter is re-checked; the compiled conjuncts hold already.
            if (usePostFilter && !filter!.Matches(chunk.Metadata))
            {
                continue;
            }
            results.Add(new RetrievalResult(chunk, hit.Score ?? 0d));
            if (results.Count >= topK)
            {
                break;
            }
        }
        return results;
    }

    /// <summary>
    /// Deletes UNSTAMPED rows by chunk id: the key is that of
    /// <see cref="StorageKey.Unstamped"/>, so a tenant- or version-stamped row with
    /// the same chunk id is left alone. Use <see cref="DeleteByStorageKeyAsync"/> for those.
    /// </summary>
    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        return DeleteKeysAsync(chunkIds.Select(id => KeyOf(StorageKey.Unstamped(id))).ToList(), cancellationToken);
    }

    /// <summary>Deletes exactly the rows with the given storage keys, stamped or not.</summary>
    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return DeleteKeysAsync(keys.Select(KeyOf).ToList(), cancellationToken);
    }

    /// <summary>True when <paramref name="name"/> names an alias on the service (a 404 means it does not).</summary>
    internal static async Task<bool> IsAliasAsync(SearchIndexClient indexClient, string name, CancellationToken cancellationToken)
    {
        try
        {
            await indexClient.GetAliasAsync(name, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    private async Task DeleteKeysAsync(List<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return;
        }
        await _searchClient
            .DeleteDocumentsAsync(KeyFieldName, keys, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the index schema: a key field, the cosine HNSW vector field, and
    /// retrievable chunk-text + metadata fields. Extracted so the schema is
    /// assertable in a unit test without a live service.
    /// </summary>
    internal static SearchIndex BuildIndex(string indexName, int vectorSize, VectorSearchAlgorithmMetric? metric = null)
    {
        var vectorSearch = new VectorSearch();
        vectorSearch.Algorithms.Add(new HnswAlgorithmConfiguration(HnswConfigName)
        {
            Parameters = new HnswParameters { Metric = metric ?? VectorSearchAlgorithmMetric.Cosine },
        });
        vectorSearch.Profiles.Add(new VectorSearchProfile(VectorProfileName, HnswConfigName));

        var fields = new List<SearchField>
        {
            new SimpleField(KeyFieldName, SearchFieldDataType.String) { IsKey = true },
            new VectorSearchField(VectorFieldName, vectorSize, VectorProfileName),
            new SimpleField("chunk_id", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("document_id", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("chunk_index", SearchFieldDataType.Int32),
            new SearchableField("text"),
            new SimpleField("start_offset", SearchFieldDataType.Int32),
            new SimpleField("end_offset", SearchFieldDataType.Int32),
            new SimpleField("silo", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("department", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("office", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("confidentiality", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("document_type", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("fiscal_year", SearchFieldDataType.Int32) { IsFilterable = true },
            new SimpleField("author", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("last_modified", SearchFieldDataType.String),
            new SearchableField("title"),
            // Row stamps. tenant_id and access_group carry the RetrievalContext
            // pre-filter; index_generation is evidence only and never filtered on.
            new SimpleField("tenant_id", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("access_group", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("document_version", SearchFieldDataType.String) { IsFilterable = true },
            new SimpleField("index_generation", SearchFieldDataType.String),
            // Evidence locator (Chapter 7).
            new SimpleField("locator_start_offset", SearchFieldDataType.Int32),
            new SimpleField("locator_end_offset", SearchFieldDataType.Int32),
            new SimpleField("page_number", SearchFieldDataType.Int32),
            new SimpleField("region_x", SearchFieldDataType.Double),
            new SimpleField("region_y", SearchFieldDataType.Double),
            new SimpleField("region_width", SearchFieldDataType.Double),
            new SimpleField("region_height", SearchFieldDataType.Double),
            new SimpleField("section_path", SearchFieldDataType.String),
        };

        return new SearchIndex(indexName, fields) { VectorSearch = vectorSearch };
    }

    internal static SearchDocumentRecord ToSearchDocument(EmbeddedChunk e)
    {
        var m = e.Chunk.Metadata;
        var locator = e.Chunk.Locator;
        return new SearchDocumentRecord
        {
            Id = KeyOf(e.Chunk.StorageKey),
            Vector = e.Vector.ToArray(),
            ChunkId = e.Chunk.ChunkId,
            DocumentId = e.Chunk.DocumentId,
            ChunkIndex = e.Chunk.ChunkIndex,
            Text = e.Chunk.Text,
            StartOffset = e.Chunk.StartCharOffset,
            EndOffset = e.Chunk.EndCharOffset,
            Silo = m.Silo,
            Department = m.Department,
            Office = m.Office,
            Confidentiality = m.ConfidentialityLevel,
            DocumentType = m.DocumentType,
            FiscalYear = m.FiscalYear,
            Author = m.Author,
            LastModified = m.LastModified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Title = m.Title,
            TenantId = m.TenantId,
            AccessGroup = m.AccessGroup,
            DocumentVersion = m.DocumentVersion,
            IndexGeneration = m.IndexGeneration,
            LocatorStartOffset = locator?.StartCharOffset,
            LocatorEndOffset = locator?.EndCharOffset,
            PageNumber = locator?.PageNumber,
            RegionX = locator?.Region?.X,
            RegionY = locator?.Region?.Y,
            RegionWidth = locator?.Region?.Width,
            RegionHeight = locator?.Region?.Height,
            SectionPath = locator?.SectionPath,
        };
    }

    internal static DocumentChunk BuildChunk(SearchDocumentRecord d)
    {
        ArgumentNullException.ThrowIfNull(d);
        var meta = new DocumentMetadata(
            Id: d.DocumentId,
            Silo: d.Silo,
            Department: d.Department,
            Office: d.Office,
            ConfidentialityLevel: d.Confidentiality,
            DocumentType: d.DocumentType,
            FiscalYear: d.FiscalYear,
            Author: d.Author,
            LastModified: DateOnly.ParseExact(d.LastModified, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            Title: d.Title)
        {
            TenantId = d.TenantId,
            AccessGroup = d.AccessGroup,
            DocumentVersion = d.DocumentVersion,
            IndexGeneration = d.IndexGeneration,
        };

        return new DocumentChunk(
            ChunkId: d.ChunkId,
            DocumentId: d.DocumentId,
            ChunkIndex: d.ChunkIndex,
            Text: d.Text,
            StartCharOffset: d.StartOffset,
            EndCharOffset: d.EndOffset,
            Metadata: meta)
        {
            Locator = LocatorOf(d),
        };
    }

    /// <summary>
    /// The document key of a row: <see cref="EncodeKey"/> over
    /// <see cref="StorageKey.ToPointKey"/>. For an unstamped key that is the chunk id,
    /// so first-edition keys are unchanged.
    /// </summary>
    internal static string KeyOf(StorageKey key) => EncodeKey(key.ToPointKey());

    private static EvidenceLocator? LocatorOf(SearchDocumentRecord d)
    {
        if (d.LocatorStartOffset is not { } start || d.LocatorEndOffset is not { } end)
        {
            return null;
        }
        var region = d is { RegionX: { } x, RegionY: { } y, RegionWidth: { } w, RegionHeight: { } h }
            ? new RegionBox(x, y, w, h)
            : null;
        return new EvidenceLocator(start, end, d.PageNumber, region, d.SectionPath);
    }

    /// <summary>
    /// Reversibly encodes a point key (a chunk id, which may contain '#', or a stamped-key digest) into a valid
    /// Azure document key using URL-safe base64. Deterministic, so re-ingesting
    /// the same chunk targets the same document and upsert stays idempotent.
    /// </summary>
    internal static string EncodeKey(string pointKey)
    {
        ArgumentNullException.ThrowIfNull(pointKey);
        var bytes = Encoding.UTF8.GetBytes(pointKey);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
