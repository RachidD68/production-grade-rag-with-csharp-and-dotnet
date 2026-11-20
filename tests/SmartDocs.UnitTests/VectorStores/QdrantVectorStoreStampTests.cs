using System.Security.Cryptography;
using System.Text;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// The second-edition storage contract of <see cref="QdrantVectorStore"/>: the point id
/// comes from <see cref="StorageKey.ToPointKey"/>, the four row stamps and the evidence
/// locator ride in the payload, deletes address a full storage key, and a reader never
/// creates a collection over an alias. Driven through the real client over
/// <see cref="QdrantFakeGrpc"/>, so no live Qdrant is needed.
/// </summary>
public sealed class QdrantVectorStoreStampTests
{
    private const string Collection = "smartdocs__g-20261119-001";

    [Fact]
    public async Task Unstamped_point_id_is_unchanged_from_the_first_edition()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);

        await store.UpsertAsync([Row(null, null)]);

        var point = Assert.Single(fake.Requests<UpsertPoints>("Points/Upsert").Single().Points);
        Assert.Equal(LegacyPointId("doc-1#0"), point.Id.Uuid);
    }

    [Fact]
    public async Task Two_tenants_with_the_same_chunk_id_get_different_point_ids()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);

        await store.UpsertAsync([Row("tenant-a", "sha-v1"), Row("tenant-b", "sha-v1"), Row("tenant-a", "sha-v2")]);

        var ids = fake.Requests<UpsertPoints>("Points/Upsert").Single().Points.Select(p => p.Id.Uuid).ToList();
        Assert.Equal(3, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(PointIdOf(new StorageKey("tenant-a", "doc-1#0", "sha-v1")), ids[0]);
        Assert.DoesNotContain(LegacyPointId("doc-1#0"), ids);
    }

    [Fact]
    public async Task Stamps_and_locator_are_written_to_the_payload()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);
        var row = Row("tenant-a", "sha-v1", accessGroup: "hr-managers", generation: "g-20261119-001",
            locator: new EvidenceLocator(10, 42, PageNumber: 3, new RegionBox(0.1, 0.2, 0.5, 0.25), "Leave/Remote work"));

        await store.UpsertAsync([row]);

        var payload = Assert.Single(fake.Requests<UpsertPoints>("Points/Upsert").Single().Points).Payload;
        Assert.Equal("tenant-a", payload["tenant_id"].StringValue);
        Assert.Equal("hr-managers", payload["access_group"].StringValue);
        Assert.Equal("sha-v1", payload["document_version"].StringValue);
        Assert.Equal("g-20261119-001", payload["index_generation"].StringValue);
        var locator = payload["locator"].StructValue.Fields;
        Assert.Equal(10, locator["start_offset"].IntegerValue);
        Assert.Equal(42, locator["end_offset"].IntegerValue);
        Assert.Equal(3, locator["page_number"].IntegerValue);
        Assert.Equal(0.5, locator["region"].StructValue.Fields["width"].DoubleValue);
        Assert.Equal("Leave/Remote work", locator["section_path"].StringValue);
    }

    [Fact]
    public async Task Missing_stamps_are_omitted_so_is_empty_matches_them()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);

        await store.UpsertAsync([Row(null, null)]);

        var payload = Assert.Single(fake.Requests<UpsertPoints>("Points/Upsert").Single().Points).Payload;
        Assert.False(payload.ContainsKey("tenant_id"));
        Assert.False(payload.ContainsKey("access_group"));
        Assert.False(payload.ContainsKey("document_version"));
        Assert.False(payload.ContainsKey("index_generation"));
        Assert.False(payload.ContainsKey("locator"));
    }

    [Fact]
    public async Task Stamps_and_locator_round_trip_through_search()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);
        var row = Row("tenant-a", "sha-v1", accessGroup: "hr-managers", generation: "g-20261119-001",
            locator: new EvidenceLocator(10, 42, PageNumber: 3, new RegionBox(0.1, 0.2, 0.5, 0.25), "Leave/Remote work"));
        await store.UpsertAsync([row]);
        var written = fake.Requests<UpsertPoints>("Points/Upsert").Single().Points.Single();
        fake.On("Points/Query", _ => QueryAnswer(written));

        var hit = Assert.Single(await store.SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 1));

        Assert.Equal(row.Chunk.Metadata, hit.Chunk.Metadata);
        Assert.Equal(row.Chunk.Locator, hit.Chunk.Locator);
        Assert.Equal(row.Chunk.StorageKey, hit.Chunk.StorageKey);
    }

    [Theory]
    [InlineData("tenant_id")]
    [InlineData("access_group")]
    public async Task A_non_string_security_stamp_fails_closed_instead_of_reading_as_unrestricted(string key)
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);
        await store.UpsertAsync([Row("tenant-a", "sha-v1", accessGroup: "hr-managers")]);
        var written = fake.Requests<UpsertPoints>("Points/Upsert").Single().Points.Single().Clone();
        written.Payload[key] = 42L;
        fake.On("Points/Query", _ => QueryAnswer(written));

        await Assert.ThrowsAsync<InvalidDataException>(() => store.SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 1));
    }

    [Fact]
    public async Task Integral_region_coordinates_round_trip()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);
        await store.UpsertAsync([Row(null, null, locator: new EvidenceLocator(0, 29, PageNumber: 1, new RegionBox(10, 20, 300, 400), null))]);
        var written = fake.Requests<UpsertPoints>("Points/Upsert").Single().Points.Single().Clone();
        // A JSON payload keeps no int/float distinction: Qdrant can hand an integral number back as an integer.
        var box = written.Payload["locator"].StructValue.Fields["region"].StructValue.Fields;
        foreach (var field in box.Keys.ToList())
        {
            box[field] = new Value { IntegerValue = (long)box[field].DoubleValue };
        }
        fake.On("Points/Query", _ => QueryAnswer(written));

        var hit = Assert.Single(await store.SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 1));

        Assert.Equal(new RegionBox(10, 20, 300, 400), hit.Chunk.Locator?.Region);
    }

    [Fact]
    public async Task Provenance_round_trips_through_the_payload()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);
        var row = Row("tenant-a", "sha-v1");
        row = row with { Chunk = row.Chunk with { Provenance = "hmac-sha256:abc123" } };
        await store.UpsertAsync([row]);
        var written = fake.Requests<UpsertPoints>("Points/Upsert").Single().Points.Single();
        fake.On("Points/Query", _ => QueryAnswer(written));

        var hit = Assert.Single(await store.SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 1));

        Assert.Equal("hmac-sha256:abc123", written.Payload["provenance"].StringValue);
        Assert.Equal("hmac-sha256:abc123", hit.Chunk.Provenance);
    }

    [Fact]
    public async Task A_chunk_without_provenance_writes_no_provenance_key()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);

        await store.UpsertAsync([Row(null, null)]);

        Assert.False(fake.Requests<UpsertPoints>("Points/Upsert").Single().Points.Single().Payload.ContainsKey("provenance"));
    }

    [Fact]
    public async Task A_legacy_payload_reads_back_unstamped()
    {
        var fake = UpsertServer();
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);
        await store.UpsertAsync([Row(null, null)]);
        var written = fake.Requests<UpsertPoints>("Points/Upsert").Single().Points.Single();
        fake.On("Points/Query", _ => QueryAnswer(written));

        var hit = Assert.Single(await store.SearchAsync(new float[] { 1, 0, 0, 0 }, topK: 1));

        Assert.Equal(StorageKey.Unstamped("doc-1#0"), hit.Chunk.StorageKey);
        Assert.Null(hit.Chunk.Metadata.AccessGroup);
        Assert.Null(hit.Chunk.Metadata.IndexGeneration);
        Assert.Null(hit.Chunk.Locator);
    }

    [Fact]
    public async Task Delete_by_storage_key_targets_the_stamped_point_ids()
    {
        var fake = new QdrantFakeGrpc().On("Points/Delete", _ => QdrantFakeGrpc.Completed());
        IVectorStore store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);
        var a = new StorageKey("tenant-a", "doc-1#0", "sha-v1");
        var b = new StorageKey("tenant-b", "doc-1#0", "sha-v1");

        await store.DeleteByStorageKeyAsync([a, b, StorageKey.Unstamped("doc-1#0")]);

        var ids = fake.Requests<DeletePoints>("Points/Delete").Single().Points.Points.Ids.Select(i => i.Uuid);
        Assert.Equal([PointIdOf(a), PointIdOf(b), LegacyPointId("doc-1#0")], ids);
    }

    [Fact]
    public async Task Delete_by_chunk_id_targets_only_the_unstamped_point_id()
    {
        var fake = new QdrantFakeGrpc().On("Points/Delete", _ => QdrantFakeGrpc.Completed());
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);

        await store.DeleteAsync(["doc-1#0"]);

        var id = Assert.Single(fake.Requests<DeletePoints>("Points/Delete").Single().Points.Points.Ids);
        Assert.Equal(LegacyPointId("doc-1#0"), id.Uuid);
    }

    [Fact]
    public async Task Ensure_on_an_alias_name_throws_and_creates_nothing()
    {
        var fake = new QdrantFakeGrpc()
            .WithAliases(("smartdocs", Collection))
            .WithCollectionExists(_ => false)
            .On("Collections/Create", _ => QdrantFakeGrpc.Ok());
        var store = new QdrantVectorStore(fake.Client, "smartdocs", vectorSize: 4);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsureCollectionExistsAsync());

        Assert.Equal("'smartdocs' is an alias; open the generation's physical index", ex.Message);
        Assert.DoesNotContain("Collections/Create", fake.Methods);
    }

    [Fact]
    public async Task Ensure_on_a_physical_name_still_creates_the_collection()
    {
        var fake = new QdrantFakeGrpc()
            .WithAliases(("smartdocs", "smartdocs__g-20261118-001"))
            .WithCollectionExists(_ => false)
            .On("Collections/Create", _ => QdrantFakeGrpc.Ok());
        var store = new QdrantVectorStore(fake.Client, Collection, vectorSize: 4);

        await store.EnsureCollectionExistsAsync();

        Assert.Equal(Collection, fake.Requests<CreateCollection>("Collections/Create").Single().CollectionName);
    }

    private static QdrantFakeGrpc UpsertServer() =>
        new QdrantFakeGrpc().On("Points/Upsert", _ => QdrantFakeGrpc.Completed());

    private static QueryResponse QueryAnswer(PointStruct written)
    {
        var scored = new ScoredPoint { Id = written.Id, Score = 0.9f };
        scored.Payload.Add(written.Payload);
        var response = new QueryResponse();
        response.Result.Add(scored);
        return response;
    }

    private static EmbeddedChunk Row(string? tenantId, string? version, string? accessGroup = null,
        string? generation = null, EvidenceLocator? locator = null)
    {
        var metadata = new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "author", new DateOnly(2026, 1, 1), "Remote work")
        {
            TenantId = tenantId,
            AccessGroup = accessGroup,
            DocumentVersion = version,
            IndexGeneration = generation,
        };
        var chunk = new DocumentChunk("doc-1#0", "doc-1", 0, "Remote work: two days a week.", 0, 29, metadata)
        {
            Locator = locator,
        };
        return new EmbeddedChunk(chunk, new float[] { 1, 0, 0, 0 }, "test-model");
    }

    // The first edition's derivation, restated here so a change to it is caught.
    private static string LegacyPointId(string chunkId) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(chunkId)).AsSpan(0, 16)).ToString();

    private static string PointIdOf(StorageKey key) => LegacyPointId(key.ToPointKey());
}
