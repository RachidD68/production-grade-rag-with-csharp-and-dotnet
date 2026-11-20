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
        return new QdrantVectorStore(
            _client,
            generation.PhysicalIndexName,
            embedding.Dimensions,
            ToDistance(embedding.Distance),
            _useScalarQuantization);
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

    private static Distance ToDistance(string distance) => distance switch
    {
        "cosine" => Distance.Cosine,
        "dot" => Distance.Dot,
        "euclid" => Distance.Euclid,
        _ => throw new ArgumentException(
            $"Unknown embedding distance '{distance}'; expected 'cosine', 'dot' or 'euclid'.", nameof(distance)),
    };
}
