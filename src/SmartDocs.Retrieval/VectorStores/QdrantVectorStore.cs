using System.Globalization;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Retrieval.Filtering;

namespace SmartDocs.Retrieval.VectorStores;

/// <summary>
/// Qdrant-backed <see cref="IVectorStore"/>. Uses the official
/// <c>Qdrant.Client</c> gRPC client.
/// </summary>
/// <remarks>
/// <para>
/// Each <see cref="EmbeddedChunk"/> becomes a Qdrant point keyed by a stable Guid
/// derived from the chunk's <see cref="DocumentChunk.StorageKey"/>
/// (<see cref="StorageKey.ToPointKey"/>). An unstamped row's point key is its chunk
/// id, so first-edition point ids are unchanged; a row stamped with a tenant or a
/// version gets its own point, so two tenants that both own <c>doc-1#0</c>, or two
/// versions of one chunk, never overwrite each other.
/// </para>
/// <para>
/// The chunk text, the full <see cref="DocumentMetadata"/> (including the row stamps
/// <c>tenant_id</c>, <c>access_group</c>, <c>document_version</c> and
/// <c>index_generation</c>) and the <see cref="EvidenceLocator"/> ride in the point's
/// payload, so a search round-trip rebuilds a complete <see cref="DocumentChunk"/>
/// without a separate document store. A stamp that is <see langword="null"/> is left
/// out of the payload, so the compiled <c>m.AccessGroup == null</c> clause
/// (<c>is_empty</c>) matches it. A stamp that is present but not a string fails
/// closed on read (<see cref="InvalidDataException"/>) rather than reading as
/// unstamped. The chunk's <see cref="DocumentChunk.Provenance"/> signature rides
/// under <c>provenance</c> when it is set.
/// </para>
/// <para>
/// Given <see cref="QdrantHybridVectors"/>, the store uses the hybrid layout that
/// <see cref="Hybrid.QdrantHybridRetriever"/> reads: the collection is created with a
/// named dense vector and a named sparse vector (<c>Modifier.Idf</c>), every point
/// carries both (the sparse one holds the chunk's hashed term frequencies, encoded as
/// the retriever encodes a query), and <see cref="SearchAsync"/> queries the dense one.
/// </para>
/// </remarks>
public sealed class QdrantVectorStore : IVectorStore, IVectorStoreScroll
{
    /// <summary>Points per <c>Scroll</c> request of <see cref="ScrollAsync"/>.</summary>
    private const uint ScrollPageSize = 256;

    private readonly QdrantClient _client;
    private readonly int _vectorSize;
    private readonly Distance _distance;
    private readonly bool _useScalarQuantization;
    private readonly QdrantHybridVectors? _hybridVectors;

    /// <param name="client">An initialized Qdrant gRPC client (default port 6334).</param>
    /// <param name="collectionName">The Qdrant collection backing this store.</param>
    /// <param name="vectorSize">Embedding dimensionality. Must match the model used at index time.</param>
    /// <param name="distance">Similarity metric, fixed at collection-creation time.</param>
    /// <param name="useScalarQuantization">
    /// When <see langword="true"/>, the collection is created with int8 scalar
    /// quantization (<c>quantization_config</c>) — roughly 4x smaller vectors at
    /// ~99% recall, pinned in RAM for fast rescoring. Off by default so the
    /// baseline collection layout is byte-for-byte unchanged; opt in per the
    /// recall/memory trade-off discussed in Chapter 6.
    /// </param>
    public QdrantVectorStore(
        QdrantClient client,
        string collectionName,
        int vectorSize,
        Distance distance = Distance.Cosine,
        bool useScalarQuantization = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(vectorSize);

        _client = client;
        CollectionName = collectionName;
        _vectorSize = vectorSize;
        _distance = distance;
        _useScalarQuantization = useScalarQuantization;
    }

    /// <summary>
    /// A store over a hybrid collection: a named dense vector plus a named sparse vector
    /// (see <see cref="QdrantHybridVectors"/>), the layout <see cref="Hybrid.QdrantHybridRetriever"/> queries.
    /// </summary>
    /// <param name="client">An initialized Qdrant gRPC client (default port 6334).</param>
    /// <param name="collectionName">The Qdrant collection backing this store.</param>
    /// <param name="vectorSize">Embedding dimensionality of the dense vector.</param>
    /// <param name="hybridVectors">The names of the dense and sparse vectors.</param>
    /// <param name="distance">Similarity metric of the dense vector.</param>
    /// <param name="useScalarQuantization">Int8 scalar quantization on the dense vector.</param>
    public QdrantVectorStore(
        QdrantClient client,
        string collectionName,
        int vectorSize,
        QdrantHybridVectors hybridVectors,
        Distance distance = Distance.Cosine,
        bool useScalarQuantization = false)
        : this(client, collectionName, vectorSize, distance, useScalarQuantization)
    {
        ArgumentNullException.ThrowIfNull(hybridVectors);
        _hybridVectors = hybridVectors;
    }

    public string CollectionName { get; }

    /// <summary>The named vectors of a hybrid collection; <see langword="null"/> for one unnamed vector.</summary>
    public QdrantHybridVectors? HybridVectors => _hybridVectors;

    /// <summary>
    /// Creates the collection when it does not exist. Refuses an alias name: a reader
    /// that "ensured" the alias would otherwise create a collection that shadows it.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="CollectionName"/> is a Qdrant alias.</exception>
    public async Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        var aliases = await _client.ListAliasesAsync(cancellationToken).ConfigureAwait(false);
        if (aliases.Any(a => string.Equals(a.AliasName, CollectionName, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"'{CollectionName}' is an alias; open the generation's physical index");
        }
        if (await _client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
        try
        {
            var vectorParams = BuildVectorParams(_vectorSize, _distance, _useScalarQuantization);
            if (_hybridVectors is { } hybrid)
            {
                await _client.CreateCollectionAsync(
                    CollectionName,
                    new VectorParamsMap { Map = { [hybrid.DenseVectorName] = vectorParams } },
                    sparseVectorsConfig: BuildSparseVectorConfig(hybrid),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _client.CreateCollectionAsync(
                    CollectionName,
                    vectorParams,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Idempotent creation: in a scaled-out deployment another instance can
            // create the collection between the existence check above and this
            // call (a TOCTOU race). Re-verify — swallow only if it now exists;
            // otherwise the failure was real and must propagate.
            if (!await _client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }
    }

    /// <summary>
    /// Builds the <see cref="VectorParams"/> for collection creation. Extracted
    /// so the quantization wiring is unit-testable without a live Qdrant.
    /// When <paramref name="useScalarQuantization"/> is on, an int8
    /// <c>ScalarQuantization</c> config is attached with its storage tier set to
    /// <see cref="Memory.Pinned"/> (Qdrant 1.19's replacement for the retired
    /// <c>always_ram</c> flag: <c>Cold</c> = disk, <c>Cached</c> = disk with a
    /// RAM cache, <c>Pinned</c> = always in RAM); otherwise the params are the
    /// bare <c>Size</c>/<c>Distance</c> baseline.
    /// </summary>
    internal static VectorParams BuildVectorParams(int vectorSize, Distance distance, bool useScalarQuantization)
    {
        var vectorParams = new VectorParams { Size = (ulong)vectorSize, Distance = distance };
        if (useScalarQuantization)
        {
            vectorParams.QuantizationConfig = new QuantizationConfig
            {
                Scalar = new ScalarQuantization
                {
                    Type = QuantizationType.Int8,
                    // Pin quantized vectors in RAM so rescoring stays fast — the
                    // memory-fit win that makes quantization worthwhile (Ch 6 §RAM).
                    // Qdrant.Client 1.19 retired the AlwaysRam bool for this tier enum.
                    Memory = Memory.Pinned,
                },
            };
        }
        return vectorParams;
    }

    /// <summary>The sparse half of a hybrid collection: one IDF-modified sparse vector.</summary>
    internal static SparseVectorConfig BuildSparseVectorConfig(QdrantHybridVectors hybrid) =>
        new() { Map = { [hybrid.SparseVectorName] = new SparseVectorParams { Modifier = Modifier.Idf } } };

    public async Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var points = chunks.Select(c => BuildPoint(c, _hybridVectors)).ToList();
        if (points.Count == 0)
        {
            return;
        }
        await _client.UpsertAsync(CollectionName, points, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        // True pre-filter: when a MetadataFilter is supplied, compile it to a
        // native Qdrant gRPC Filter so the candidate set is narrowed inside the
        // engine before scoring. null => no filter (match all). Correct by
        // construction via QdrantFilterCompiler; exercised against a live Qdrant
        // in the integration suite (see QdrantVectorStoreTests), not in CI unit
        // tests, since it needs a running container.
        var grpcFilter = filter is null ? null : QdrantFilterCompiler.ToGrpcFilter(filter);

        // Universal Query API (Qdrant 1.10+; the only non-obsolete search surface in
        // Qdrant.Client 1.19). A float[] converts implicitly to a nearest-vector Query;
        // the hybrid retriever uses the same call with prefetch legs + RRF fusion.
        var hits = await _client.QueryAsync(
            CollectionName,
            query: queryVector.ToArray(),
            usingVector: _hybridVectors?.DenseVectorName,
            filter: grpcFilter,
            limit: (ulong)topK,
            payloadSelector: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return [.. hits.Select(h => new RetrievalResult(BuildChunk(h.Payload), h.Score))];
    }

    /// <summary>
    /// Every point the filter matches, through Qdrant's <c>Scroll</c> API and its
    /// <c>next_page_offset</c> cursor: exhaustive, unlike one similarity search page.
    /// </summary>
    public async IAsyncEnumerable<DocumentChunk> ScrollAsync(
        MetadataFilter? filter = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var grpcFilter = filter is null ? null : QdrantFilterCompiler.ToGrpcFilter(filter);
        PointId? offset = null;
        do
        {
            var page = await _client.ScrollAsync(
                CollectionName,
                filter: grpcFilter,
                limit: ScrollPageSize,
                offset: offset,
                payloadSelector: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var point in page.Result)
            {
                yield return BuildChunk(point.Payload);
            }
            offset = page.NextPageOffset;
        }
        while (offset is not null);
    }

    /// <summary>
    /// Deletes unstamped rows by chunk id: the point id of
    /// <c>StorageKey.Unstamped(chunkId)</c> is the chunk id's own point id, so a row
    /// stamped with a tenant or a version is never touched.
    /// </summary>
    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        return DeletePointsAsync([.. chunkIds.Select(ToPointId)], cancellationToken);
    }

    /// <summary>Deletes exactly the rows named by <paramref name="keys"/>, stamped or not.</summary>
    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return DeletePointsAsync([.. keys.Select(k => ToPointId(k.ToPointKey()))], cancellationToken);
    }

    private async Task DeletePointsAsync(List<PointId> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return;
        }
        await _client.DeleteAsync(CollectionName, ids, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The point written for one chunk: id from the storage key, payload with stamps and locator.</summary>
    internal static PointStruct BuildPoint(EmbeddedChunk e) => BuildPoint(e, hybridVectors: null);

    /// <summary>
    /// The point written for one chunk. With <paramref name="hybridVectors"/> it carries
    /// the named dense vector and, when the text has at least one term, the named sparse
    /// vector of its hashed term frequencies.
    /// </summary>
    internal static PointStruct BuildPoint(EmbeddedChunk e, QdrantHybridVectors? hybridVectors)
    {
        var p = new PointStruct
        {
            Id = ToPointId(e.Chunk.StorageKey.ToPointKey()),
            Vectors = hybridVectors is null ? e.Vector.ToArray() : HybridVectorsOf(e, hybridVectors),
        };
        var m = e.Chunk.Metadata;
        p.Payload["chunk_id"] = e.Chunk.ChunkId;
        p.Payload["document_id"] = e.Chunk.DocumentId;
        p.Payload["chunk_index"] = e.Chunk.ChunkIndex;
        p.Payload["text"] = e.Chunk.Text;
        p.Payload["start_offset"] = e.Chunk.StartCharOffset;
        p.Payload["end_offset"] = e.Chunk.EndCharOffset;
        p.Payload["silo"] = m.Silo;
        p.Payload["department"] = m.Department;
        p.Payload["office"] = m.Office;
        p.Payload["confidentiality"] = m.ConfidentialityLevel;
        p.Payload["document_type"] = m.DocumentType;
        p.Payload["fiscal_year"] = m.FiscalYear;
        p.Payload["author"] = m.Author;
        p.Payload["last_modified"] = m.LastModified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        p.Payload["title"] = m.Title;
        SetIfPresent(p.Payload, "tenant_id", m.TenantId);
        SetIfPresent(p.Payload, "access_group", m.AccessGroup);
        SetIfPresent(p.Payload, "document_version", m.DocumentVersion);
        SetIfPresent(p.Payload, "index_generation", m.IndexGeneration);
        SetIfPresent(p.Payload, "provenance", e.Chunk.Provenance);
        if (e.Chunk.Locator is { } locator)
        {
            p.Payload["locator"] = LocatorValue(locator);
        }
        return p;
    }

    /// <summary>
    /// Rebuilds a chunk from a point payload, stamps and locator included. Shared with
    /// <see cref="Hybrid.QdrantHybridRetriever"/>, which reads the same payload schema.
    /// </summary>
    internal static DocumentChunk BuildChunk(Google.Protobuf.Collections.MapField<string, Value> payload)
    {
        var meta = new DocumentMetadata(
            Id: payload["document_id"].StringValue,
            Silo: payload["silo"].StringValue,
            Department: payload["department"].StringValue,
            Office: payload["office"].StringValue,
            ConfidentialityLevel: payload["confidentiality"].StringValue,
            DocumentType: payload["document_type"].StringValue,
            FiscalYear: (int)payload["fiscal_year"].IntegerValue,
            Author: payload["author"].StringValue,
            LastModified: DateOnly.ParseExact(
                payload["last_modified"].StringValue, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            Title: payload["title"].StringValue)
        {
            TenantId = StampOrNull(payload, "tenant_id"),
            AccessGroup = StampOrNull(payload, "access_group"),
            DocumentVersion = StampOrNull(payload, "document_version"),
            IndexGeneration = StampOrNull(payload, "index_generation"),
        };

        return new DocumentChunk(
            ChunkId: payload["chunk_id"].StringValue,
            DocumentId: meta.Id,
            ChunkIndex: (int)payload["chunk_index"].IntegerValue,
            Text: payload["text"].StringValue,
            StartCharOffset: (int)payload["start_offset"].IntegerValue,
            EndCharOffset: (int)payload["end_offset"].IntegerValue,
            Metadata: meta)
        {
            Locator = payload.TryGetValue("locator", out var locator) && locator.KindCase == Value.KindOneofCase.StructValue
                ? ReadLocator(locator.StructValue)
                : null,
            Provenance = payload.TryGetValue("provenance", out var provenance) && provenance.KindCase == Value.KindOneofCase.StringValue
                ? provenance.StringValue
                : null,
        };
    }

    private static Vectors HybridVectorsOf(EmbeddedChunk e, QdrantHybridVectors hybrid)
    {
        var named = new Dictionary<string, Vector>(StringComparer.Ordinal) { [hybrid.DenseVectorName] = e.Vector.ToArray() };
        var (values, indices) = Hybrid.QdrantHybridRetriever.BuildSparseVector(e.Chunk.Text);
        if (indices.Length > 0)
        {
            named[hybrid.SparseVectorName] = (values, indices);
        }
        return named;
    }

    private static void SetIfPresent(Google.Protobuf.Collections.MapField<string, Value> payload, string key, string? value)
    {
        if (value is not null)
        {
            payload[key] = value;
        }
    }

    /// <summary>
    /// Reads a row stamp. A missing key or a JSON <c>null</c> is an unstamped row (the
    /// compiled <c>is_empty</c> clause matches both). Any other non-string value is a
    /// corrupt row and fails closed: read as <see langword="null"/>, a numeric
    /// <c>access_group</c> would make the row public and a numeric <c>tenant_id</c>
    /// would make it unstamped.
    /// </summary>
    /// <exception cref="InvalidDataException">The stamp is present but is not a string.</exception>
    private static string? StampOrNull(Google.Protobuf.Collections.MapField<string, Value> payload, string key)
    {
        if (!payload.TryGetValue(key, out var value))
        {
            return null;
        }
        return value.KindCase switch
        {
            Value.KindOneofCase.StringValue => value.StringValue,
            Value.KindOneofCase.NullValue or Value.KindOneofCase.None => null,
            _ => throw new InvalidDataException(
                $"Qdrant payload key '{key}' of chunk '{(payload.TryGetValue("chunk_id", out var id) ? id.StringValue : "?")}' is a {value.KindCase}, not a string; the row is refused."),
        };
    }

    /// <summary>A JSON number as a double, whether Qdrant hands it back as a double or as an integer.</summary>
    private static double Number(Value value) => value.KindCase switch
    {
        Value.KindOneofCase.DoubleValue => value.DoubleValue,
        Value.KindOneofCase.IntegerValue => value.IntegerValue,
        _ => throw new InvalidDataException($"Qdrant payload value is a {value.KindCase}, not a number."),
    };

    private static Value LocatorValue(EvidenceLocator locator)
    {
        var fields = new Struct();
        fields.Fields["start_offset"] = locator.StartCharOffset;
        fields.Fields["end_offset"] = locator.EndCharOffset;
        if (locator.PageNumber is { } page)
        {
            fields.Fields["page_number"] = page;
        }
        if (locator.Region is { } region)
        {
            var box = new Struct();
            box.Fields["x"] = region.X;
            box.Fields["y"] = region.Y;
            box.Fields["width"] = region.Width;
            box.Fields["height"] = region.Height;
            fields.Fields["region"] = new Value { StructValue = box };
        }
        if (locator.SectionPath is { } section)
        {
            fields.Fields["section_path"] = section;
        }
        return new Value { StructValue = fields };
    }

    private static EvidenceLocator ReadLocator(Struct locator)
    {
        var f = locator.Fields;
        RegionBox? region = null;
        if (f.TryGetValue("region", out var r) && r.KindCase == Value.KindOneofCase.StructValue)
        {
            var box = r.StructValue.Fields;
            region = new RegionBox(Number(box["x"]), Number(box["y"]), Number(box["width"]), Number(box["height"]));
        }
        return new EvidenceLocator(
            (int)f["start_offset"].IntegerValue,
            (int)f["end_offset"].IntegerValue,
            f.TryGetValue("page_number", out var page) ? (int)page.IntegerValue : null,
            region,
            f.TryGetValue("section_path", out var section) ? section.StringValue : null);
    }

    /// <summary>
    /// Stable Guid derivation from a point key (<see cref="StorageKey.ToPointKey"/>;
    /// for an unstamped row that is the chunk id, as in the first edition).
    /// </summary>
    internal static PointId ToPointId(string pointKey)
    {
        // Qdrant accepts UUID or u64. We hash the point key into a deterministic Guid.
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(pointKey));
        var guid = new Guid(bytes.AsSpan(0, 16));
        return new PointId { Uuid = guid.ToString() };
    }
}
