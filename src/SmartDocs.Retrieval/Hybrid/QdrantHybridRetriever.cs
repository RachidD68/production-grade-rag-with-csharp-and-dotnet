using System.Text.RegularExpressions;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Filtering;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.Retrieval.Hybrid;

/// <summary>
/// Single-store hybrid retriever over a Qdrant collection that holds BOTH a
/// dense (named) vector and a sparse (named) vector per point. It issues ONE
/// <c>QueryAsync</c> built from two <see cref="PrefetchQuery"/> legs — a dense
/// nearest-neighbor leg and a sparse leg — and lets Qdrant fuse them
/// <em>server-side</em> with <see cref="Fusion.Rrf"/> (the Query API, Qdrant
/// 1.10+). The collection's sparse vector should be configured with
/// <see cref="Modifier.Idf"/> so Qdrant applies IDF weighting to the sparse
/// leg at query time.
/// </summary>
/// <remarks>
/// <para>
/// This is the "the database is the hybrid" counterpart to the in-process
/// <see cref="SmartDocs.Retrieval.HybridRetriever"/>: dense + sparse + RRF all happen in
/// the engine, not in .NET. The dense vector is produced by the injected
/// <see cref="IEmbeddingService"/>; the sparse query vector is built from the
/// query terms (see <see cref="BuildSparseQueryVector"/>).
/// </para>
/// <para>
/// <b>Retrieval context.</b> Given an <see cref="IRetrievalContextAccessor"/>, every
/// query reads the ambient <see cref="RetrievalContext"/>: it runs against the
/// context's pinned <see cref="RetrievalContext.PhysicalIndexName"/> (never the alias)
/// and carries <see cref="RetrievalContext.ToFilter"/> as a native pre-filter on both
/// prefetch legs and on the fused query, so no leg can surface another tenant's row.
/// With an accessor but no current context it throws
/// <see cref="RetrievalContextRequiredException"/>: access is denied by default. The
/// pinned collection must hold the named dense and sparse vectors this retriever
/// queries.
/// </para>
/// <para>
/// A collection in this layout is what <see cref="VectorStores.QdrantVectorStore"/>
/// creates and writes when given <see cref="VectorStores.QdrantHybridVectors"/>; under
/// index generations, registering this retriever makes
/// <c>QdrantGenerationIndexProvisioner</c> provision every generation that way, and
/// each point's sparse vector is encoded with <see cref="BuildSparseVector"/>, the
/// same encoder the query uses.
/// </para>
/// <para>
/// Integration adapter: build-verified and correct-by-construction, but not
/// run in CI (it needs a live Qdrant with a hybrid collection) — the same
/// policy as <see cref="VectorStores.QdrantVectorStore"/>.
/// </para>
/// </remarks>
public sealed partial class QdrantHybridRetriever : IRetriever
{
    /// <summary>The RRF prefetch fan-out multiplier — each leg fetches <c>topK × this</c> candidates before fusion.</summary>
    private const int CandidateMultiplier = 4;

    /// <summary>
    /// Size of the sparse-index hashing space. Query terms are hashed into
    /// <c>[0, SparseIndexSpace)</c>. With IDF enabled on the collection, the
    /// per-term weights below are scaled by Qdrant's IDF at query time.
    /// </summary>
    private const uint SparseIndexSpace = 1_000_000u;

    private readonly QdrantClient _client;
    private readonly IEmbeddingService _embeddings;
    private readonly string _collectionName;
    private readonly string _denseVectorName;
    private readonly string _sparseVectorName;
    private readonly IRetrievalContextAccessor? _contextAccessor;

    /// <param name="client">An initialized Qdrant gRPC client (default port 6334).</param>
    /// <param name="embeddings">Embeds the query (query-task prefix applied), mirroring the dense retriever.</param>
    /// <param name="collectionName">The hybrid Qdrant collection (named dense + sparse vectors).</param>
    /// <param name="denseVectorName">The collection's named dense vector. Default <c>dense</c>.</param>
    /// <param name="sparseVectorName">The collection's named sparse vector (IDF-modified). Default <c>sparse</c>.</param>
    /// <param name="contextAccessor">
    /// The ambient retrieval context. When given, the context's base filter and pinned
    /// physical index enter the native query, and a call without a context is refused.
    /// <see langword="null"/> keeps the first-edition behavior (no filter, <paramref name="collectionName"/>).
    /// </param>
    public QdrantHybridRetriever(
        QdrantClient client,
        IEmbeddingService embeddings,
        string collectionName,
        string denseVectorName = "dense",
        string sparseVectorName = "sparse",
        IRetrievalContextAccessor? contextAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(denseVectorName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sparseVectorName);

        _client = client;
        _embeddings = embeddings;
        _collectionName = collectionName;
        _denseVectorName = denseVectorName;
        _sparseVectorName = sparseVectorName;
        _contextAccessor = contextAccessor;
    }

    public string Strategy => "hybrid-qdrant";

    [GeneratedRegex(@"[\p{L}\d_]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        // Resolve the context before any work: no context, no query (deny by default).
        var context = _contextAccessor is null
            ? null
            : _contextAccessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        var baseFilter = context is null ? null : QdrantFilterCompiler.ToGrpcFilter(context.ToFilter());
        var collectionName = context?.PhysicalIndexName ?? _collectionName;

        var denseVec = await _embeddings.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);
        var (sparseValues, sparseIndices) = BuildSparseQueryVector(query);

        var candidateLimit = (ulong)(topK * CandidateMultiplier);

        // Dense prefetch leg: nearest neighbors over the named dense vector.
        var densePrefetch = new PrefetchQuery
        {
            Query = denseVec.ToArray(), // float[] -> VectorInput -> Query (dense nearest)
            Using = _denseVectorName,
            Limit = candidateLimit,
            Filter = baseFilter,
        };

        // Sparse prefetch leg: (values, indices) tuple -> sparse Query. With
        // Modifier.Idf configured on the collection's sparse vector, Qdrant
        // applies IDF weighting to these term weights at query time.
        var sparsePrefetch = new PrefetchQuery
        {
            Query = (sparseValues, sparseIndices),
            Using = _sparseVectorName,
            Limit = candidateLimit,
            Filter = baseFilter,
        };

        // Server-side Reciprocal Rank Fusion over the two prefetch legs.
        var scored = await _client.QueryAsync(
            collectionName: collectionName,
            query: Fusion.Rrf, // Fusion -> Query (fuse the prefetch results)
            prefetch: [densePrefetch, sparsePrefetch],
            filter: baseFilter,
            limit: (ulong)topK,
            payloadSelector: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return [.. scored.Select(p => new RetrievalResult(QdrantVectorStore.BuildChunk(p.Payload), p.Score))];
    }

    /// <summary>
    /// Builds a sparse query vector (parallel <c>values</c> / <c>indices</c>
    /// arrays, the form Qdrant's <see cref="Query"/> accepts) from the query
    /// terms. Tokenization matches <see cref="SmartDocs.Retrieval.SparseRetriever"/> — the
    /// same Unicode word regex, lower-cased — so the query lexicon lines up with
    /// the corpus side. Each distinct term contributes a raw term-frequency
    /// weight at a deterministic hashed index; Qdrant's <see cref="Modifier.Idf"/>
    /// (configured on the collection) supplies the IDF factor server-side, so
    /// this method intentionally does NOT pre-weight by IDF.
    /// </summary>
    /// <remarks>
    /// Hashing terms into a fixed index space is the standard "term → sparse
    /// dimension" trick: it avoids shipping a vocabulary map to the client. The
    /// hash is FNV-1a over the UTF-16 bytes, reduced modulo
    /// <see cref="SparseIndexSpace"/>. Indices are de-duplicated so repeated
    /// terms accumulate their term frequency into one weight.
    /// </remarks>
    internal static (float[] Values, uint[] Indices) BuildSparseQueryVector(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        return BuildSparseVector(query);
    }

    /// <summary>
    /// Encodes any text (a query or a chunk) as hashed term frequencies; see
    /// <see cref="BuildSparseQueryVector"/>. A text without a term encodes as empty arrays.
    /// The indexing side and the query side must share this encoder, or the sparse leg
    /// matches nothing.
    /// </summary>
    internal static (float[] Values, uint[] Indices) BuildSparseVector(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var weights = new Dictionary<uint, float>();
        foreach (System.Text.RegularExpressions.Match m in TokenRegex().Matches(text))
        {
            var term = m.Value.ToLowerInvariant();
            var index = HashTerm(term);
            weights[index] = weights.TryGetValue(index, out var w) ? w + 1f : 1f;
        }

        var indices = new uint[weights.Count];
        var values = new float[weights.Count];
        var i = 0;
        foreach (var (index, weight) in weights)
        {
            indices[i] = index;
            values[i] = weight;
            i++;
        }
        return (values, indices);
    }

    /// <summary>FNV-1a hash of a term, reduced into the sparse index space.</summary>
    private static uint HashTerm(string term)
    {
        const uint OffsetBasis = 2166136261u;
        const uint Prime = 16777619u;
        var hash = OffsetBasis;
        foreach (var ch in term)
        {
            hash = (hash ^ ch) * Prime;
        }
        return hash % SparseIndexSpace;
    }
}
