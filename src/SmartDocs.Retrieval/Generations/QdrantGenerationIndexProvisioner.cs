using Qdrant.Client;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.Retrieval.Generations;

/// <summary>
/// One Qdrant collection per index generation, named by
/// <see cref="IndexGeneration.PhysicalIndexName"/> (<c>{alias}__{id}</c>).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="CreateAsync"/> creates the collection with the <see cref="QdrantVectorStore"/>
/// settings taken from the generation's <see cref="EmbeddingProfile"/>, then adds two
/// keyword payload indexes: <c>tenant_id</c> (with <c>is_tenant</c>, so Qdrant lays
/// out each tenant's points together) and <c>access_group</c>. There is no
/// <c>index_generation</c> index: rows are stamped with their generation for evidence
/// and audit, but a request selects its generation by the collection it is pinned to.
/// </para>
/// <para>
/// <b>Hybrid mode.</b> Given <see cref="QdrantHybridVectors"/>, every generation is a
/// hybrid collection: a named dense vector plus a named IDF-modified sparse vector,
/// the layout <see cref="Hybrid.QdrantHybridRetriever"/> queries on the pinned
/// physical index. The stores it creates and opens write both vectors. Without it,
/// a generation holds one unnamed vector, which only the dense path can read.
/// </para>
/// <para>
/// <b>The spec records the layout.</b> A generation whose
/// <see cref="IndexGenerationSpec.IndexFormatVersion"/> is a hybrid format
/// (<see cref="HybridIndexFormat"/>, any <c>qdrant/hybrid…</c> value) is created and
/// opened hybrid even by a provisioner built without <see cref="QdrantHybridVectors"/>,
/// with the configured names or the defaults <c>dense</c> and <c>sparse</c>. The reindex
/// tool discovers Qdrant generations in that format by default, so the collection it
/// builds is the one the hybrid retriever queries, and every later reader (the API,
/// the erasure store) opens it with the same layout. Any other format follows the
/// provisioner's own mode, as before.
/// </para>
/// <para>
/// <see cref="Open"/> never calls the server and never creates anything; it is the
/// reader path. <see cref="DropAsync"/> refuses a collection an alias still points at,
/// and returns quietly when the collection is already gone.
/// </para>
/// </remarks>
public sealed class QdrantGenerationIndexProvisioner : IGenerationIndexProvisioner
{
    /// <summary>The payload key of the tenant index (<c>is_tenant</c>).</summary>
    public const string TenantIndexField = "tenant_id";

    /// <summary>The payload key of the access-group index.</summary>
    public const string AccessGroupIndexField = "access_group";

    /// <summary>The index format of a generation with one unnamed dense vector.</summary>
    public const string DenseIndexFormat = "qdrant/hnsw/v1";

    /// <summary>The index format of a hybrid generation: a named dense vector plus a named IDF-modified sparse vector.</summary>
    public const string HybridIndexFormat = "qdrant/hybrid/v1";

    private readonly QdrantClient _client;
    private readonly bool _useScalarQuantization;

    /// <param name="client">An initialized Qdrant gRPC client.</param>
    /// <param name="useScalarQuantization">Create generation collections with int8 scalar quantization (see <see cref="QdrantVectorStore"/>).</param>
    public QdrantGenerationIndexProvisioner(QdrantClient client, bool useScalarQuantization = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _useScalarQuantization = useScalarQuantization;
    }

    /// <summary>A provisioner whose generations are hybrid collections (named dense + sparse vectors).</summary>
    /// <param name="client">An initialized Qdrant gRPC client.</param>
    /// <param name="hybridVectors">The names of the dense and sparse vectors every generation declares.</param>
    /// <param name="useScalarQuantization">Int8 scalar quantization on the dense vector.</param>
    public QdrantGenerationIndexProvisioner(QdrantClient client, QdrantHybridVectors hybridVectors, bool useScalarQuantization = false)
        : this(client, useScalarQuantization)
    {
        ArgumentNullException.ThrowIfNull(hybridVectors);
        HybridVectors = hybridVectors;
    }

    /// <summary>The hybrid layout of every generation; <see langword="null"/> for one unnamed vector.</summary>
    public QdrantHybridVectors? HybridVectors { get; }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The physical index already exists.</exception>
    public async Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        var store = (QdrantVectorStore)Open(generation);
        if (await _client.CollectionExistsAsync(store.CollectionName, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"Physical index '{store.CollectionName}' of generation '{generation.Id}' already exists.");
        }

        await store.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
        await _client.CreatePayloadIndexAsync(
            store.CollectionName,
            TenantIndexField,
            PayloadSchemaType.Keyword,
            new PayloadIndexParams { KeywordIndexParams = new KeywordIndexParams { IsTenant = true } },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await _client.CreatePayloadIndexAsync(
            store.CollectionName,
            AccessGroupIndexField,
            PayloadSchemaType.Keyword,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return store;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The generation's distance is not <c>cosine</c>, <c>dot</c> or <c>euclid</c>.</exception>
    public IVectorStore Open(IndexGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        var embedding = generation.Spec.Embedding;
        var distance = ToDistance(embedding.Distance);
        return LayoutOf(generation) is { } hybrid
            ? new QdrantVectorStore(_client, generation.PhysicalIndexName, embedding.Dimensions, hybrid, distance, _useScalarQuantization)
            : new QdrantVectorStore(_client, generation.PhysicalIndexName, embedding.Dimensions, distance, _useScalarQuantization);
    }

    /// <inheritdoc />
    /// <returns>Whether the generation's collection exists (one <c>CollectionExists</c> call); never <see langword="null"/>.</returns>
    public async ValueTask<bool?> ExistsAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        return await _client.CollectionExistsAsync(generation.PhysicalIndexName, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A collection that is already gone is not an error: a retried collect returns
    /// without a call beyond the existence check, as the Azure provisioner ignores a
    /// missing index.
    /// </remarks>
    /// <exception cref="InvalidOperationException">An alias still points at the physical index.</exception>
    public async Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        if (!await _client.CollectionExistsAsync(generation.PhysicalIndexName, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
        var aliases = await _client.ListCollectionAliasesAsync(generation.PhysicalIndexName, cancellationToken).ConfigureAwait(false);
        if (aliases.Count > 0)
        {
            throw new InvalidOperationException(
                $"Physical index '{generation.PhysicalIndexName}' is still the target of alias '{aliases[0]}'; move the alias before dropping it.");
        }
        await _client.DeleteCollectionAsync(generation.PhysicalIndexName, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether <paramref name="indexFormat"/> names the hybrid layout (<c>qdrant/hybrid…</c>).</summary>
    /// <param name="indexFormat">An <see cref="IndexGenerationSpec.IndexFormatVersion"/>.</param>
    public static bool IsHybridFormat(string? indexFormat) =>
        indexFormat is not null && indexFormat.StartsWith("qdrant/hybrid", StringComparison.Ordinal);

    // The hybrid layout of a generation: the configured one, or the defaults when only the
    // spec asks for it; null for one unnamed vector.
    private QdrantHybridVectors? LayoutOf(IndexGeneration generation) =>
        HybridVectors ?? (IsHybridFormat(generation.Spec.IndexFormatVersion) ? DefaultHybridVectors : null);

    private static readonly QdrantHybridVectors DefaultHybridVectors = new();

    private static Distance ToDistance(string distance) => distance switch
    {
        "cosine" => Distance.Cosine,
        "dot" => Distance.Dot,
        "euclid" => Distance.Euclid,
        _ => throw new ArgumentException(
            $"Unknown embedding distance '{distance}'; expected 'cosine', 'dot' or 'euclid'.", nameof(distance)),
    };
}
