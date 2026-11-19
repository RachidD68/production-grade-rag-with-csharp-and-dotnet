using Azure.Search.Documents.Indexes.Models;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// Second-edition row identity for <see cref="AzureAiSearchVectorStore"/>: the four row
/// stamps and the locator ride in the search document, the document key derives from
/// <see cref="StorageKey"/>, stamped rows are deleted by storage key, and a reader
/// never creates an index under an alias name. No live service: the SDK clients are
/// replaced by <see cref="FakeSearchIndexClient"/>. The live conformance run is the
/// gated <c>AzureAiSearchConformanceTests</c> in IntegrationTests.
/// </summary>
public sealed class AzureAiSearchStampTests
{
    private static EmbeddedChunk Row(string? tenant, string? version, EvidenceLocator? locator = null,
        string? accessGroup = null, string? generation = null)
    {
        var meta = new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "Jane", new DateOnly(2026, 3, 14), "Remote Work")
        {
            TenantId = tenant,
            AccessGroup = accessGroup,
            DocumentVersion = version,
            IndexGeneration = generation,
        };
        var chunk = new DocumentChunk("doc-1#0", "doc-1", 0, "Two days a week.", 40, 56, meta) { Locator = locator };
        return new EmbeddedChunk(chunk, new ReadOnlyMemory<float>([0.1f, 0.2f, 0.3f]), "test-model");
    }

    [Fact]
    public void BuildIndex_makes_tenant_and_access_group_filterable_but_not_the_generation()
    {
        var index = AzureAiSearchVectorStore.BuildIndex("smartdocs-g-1", vectorSize: 3);

        Assert.True(Assert.Single(index.Fields, f => f.Name == "tenant_id").IsFilterable);
        Assert.True(Assert.Single(index.Fields, f => f.Name == "access_group").IsFilterable);
        Assert.True(Assert.Single(index.Fields, f => f.Name == "document_version").IsFilterable);
        Assert.NotEqual(true, Assert.Single(index.Fields, f => f.Name == "index_generation").IsFilterable);
        Assert.Contains(index.Fields, f => f.Name == "page_number");
        Assert.Contains(index.Fields, f => f.Name == "section_path");
    }

    [Fact]
    public void BuildIndex_takes_the_distance_metric()
    {
        var index = AzureAiSearchVectorStore.BuildIndex("i", vectorSize: 3, VectorSearchAlgorithmMetric.DotProduct);

        var hnsw = Assert.IsType<HnswAlgorithmConfiguration>(Assert.Single(index.VectorSearch.Algorithms));
        Assert.Equal(VectorSearchAlgorithmMetric.DotProduct, hnsw.Parameters.Metric);
    }

    [Fact]
    public void Stamps_and_locator_round_trip_through_the_search_document()
    {
        var locator = new EvidenceLocator(40, 56, PageNumber: 3, Region: new RegionBox(0.1, 0.2, 0.5, 0.25), SectionPath: "Policy/Remote work");
        var original = Row("tenant-a", "sha-v1", locator, accessGroup: "hr-managers", generation: "g-20261119-001");

        var rebuilt = AzureAiSearchVectorStore.BuildChunk(AzureAiSearchVectorStore.ToSearchDocument(original));

        Assert.Equal("tenant-a", rebuilt.Metadata.TenantId);
        Assert.Equal("hr-managers", rebuilt.Metadata.AccessGroup);
        Assert.Equal("sha-v1", rebuilt.Metadata.DocumentVersion);
        Assert.Equal("g-20261119-001", rebuilt.Metadata.IndexGeneration);
        Assert.Equal(locator, rebuilt.Locator);
        Assert.Equal(original.Chunk.StorageKey, rebuilt.StorageKey);
    }

    [Fact]
    public void An_unstamped_row_round_trips_with_null_stamps_and_no_locator()
    {
        var rebuilt = AzureAiSearchVectorStore.BuildChunk(AzureAiSearchVectorStore.ToSearchDocument(Row(null, null)));

        Assert.Null(rebuilt.Metadata.TenantId);
        Assert.Null(rebuilt.Metadata.AccessGroup);
        Assert.Null(rebuilt.Metadata.DocumentVersion);
        Assert.Null(rebuilt.Metadata.IndexGeneration);
        Assert.Null(rebuilt.Locator);
        Assert.False(rebuilt.StorageKey.IsStamped);
    }

    [Fact]
    public void Document_key_of_an_unstamped_row_is_unchanged_from_the_first_edition()
    {
        var doc = AzureAiSearchVectorStore.ToSearchDocument(Row(null, null));

        Assert.Equal(AzureAiSearchVectorStore.EncodeKey("doc-1#0"), doc.Id);
    }

    [Fact]
    public void Document_key_carries_the_tenant_and_the_version()
    {
        var a1 = AzureAiSearchVectorStore.ToSearchDocument(Row("tenant-a", "sha-v1")).Id;
        var b1 = AzureAiSearchVectorStore.ToSearchDocument(Row("tenant-b", "sha-v1")).Id;
        var a2 = AzureAiSearchVectorStore.ToSearchDocument(Row("tenant-a", "sha-v2")).Id;

        Assert.Equal(3, new[] { a1, b1, a2 }.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(AzureAiSearchVectorStore.KeyOf(new StorageKey("tenant-a", "doc-1#0", "sha-v1")), a1);
    }

    [Fact]
    public async Task DeleteByStorageKeyAsync_deletes_the_stamped_document_keys()
    {
        var service = new FakeSearchIndexClient();
        var store = new AzureAiSearchVectorStore(service, "smartdocs-g-1", vectorSize: 3);
        var a1 = new StorageKey("tenant-a", "doc-1#0", "sha-v1");
        var legacy = StorageKey.Unstamped("doc-2#0");

        await store.DeleteByStorageKeyAsync([a1, legacy]);

        Assert.Equal(
            [AzureAiSearchVectorStore.KeyOf(a1), AzureAiSearchVectorStore.EncodeKey("doc-2#0")],
            service.SearchClients["smartdocs-g-1"].DeletedKeys);
    }

    [Fact]
    public async Task An_uncompilable_caller_clause_keeps_the_context_clauses_server_side()
    {
        var service = new FakeSearchIndexClient();
        var store = new AzureAiSearchVectorStore(service, "smartdocs-g-1", vectorSize: 3);
        var ctx = SmartDocs.UnitTests.Contracts.AuthorizationFixtures.Context(tenant: "tenant-a", groups: ["hr"]);
        // title is searchable, not filterable: that conjunct alone is post-filtered.
        var filter = ctx.ToFilter().And(MetadataFilter.Where(m => m.Title == "Remote Work"));

        await Assert.ThrowsAsync<FakeSearchClient.SearchCapturedException>(
            () => store.SearchAsync(new ReadOnlyMemory<float>([0.1f, 0.2f, 0.3f]), 5, filter));

        var captured = Assert.Single(service.SearchClients["smartdocs-g-1"].Searches);
        Assert.NotNull(captured.Options.Filter);
        Assert.Contains("tenant_id eq 'tenant-a'", captured.Options.Filter, StringComparison.Ordinal);
        Assert.Contains("(access_group eq null or search.in(access_group, 'hr', '|'))", captured.Options.Filter, StringComparison.Ordinal);
        Assert.DoesNotContain("title", captured.Options.Filter, StringComparison.Ordinal);
        // The remainder is checked in process, so the candidate set is over-fetched.
        Assert.Equal(20, captured.Options.Size);
    }

    [Fact]
    public async Task A_fully_compilable_filter_is_sent_whole_without_over_fetching()
    {
        var service = new FakeSearchIndexClient();
        var store = new AzureAiSearchVectorStore(service, "smartdocs-g-1", vectorSize: 3);
        var filter = MetadataFilter.Where(m => m.TenantId == "tenant-a").And(MetadataFilter.Where(m => m.Office == "Paris"));

        await Assert.ThrowsAsync<FakeSearchClient.SearchCapturedException>(
            () => store.SearchAsync(new ReadOnlyMemory<float>([0.1f, 0.2f, 0.3f]), 5, filter));

        var captured = Assert.Single(service.SearchClients["smartdocs-g-1"].Searches);
        Assert.Equal("(tenant_id eq 'tenant-a' and office eq 'Paris')", captured.Options.Filter);
        Assert.Equal(5, captured.Options.Size);
    }

    [Fact]
    public async Task DeleteAsync_by_chunk_id_addresses_only_the_unstamped_key()
    {
        var service = new FakeSearchIndexClient();
        var store = new AzureAiSearchVectorStore(service, "smartdocs-g-1", vectorSize: 3);

        await store.DeleteAsync(["doc-1#0"]);

        var key = Assert.Single(service.SearchClients["smartdocs-g-1"].DeletedKeys);
        Assert.Equal(AzureAiSearchVectorStore.EncodeKey("doc-1#0"), key);
        Assert.NotEqual(AzureAiSearchVectorStore.KeyOf(new StorageKey("tenant-a", "doc-1#0", "sha-v1")), key);
    }

    [Fact]
    public async Task EnsureCollectionExistsAsync_on_an_alias_name_throws_and_creates_nothing()
    {
        var service = new FakeSearchIndexClient();
        service.SeedAlias("smartdocs", "smartdocs-g-20261119-001");
        var store = new AzureAiSearchVectorStore(service, "smartdocs", vectorSize: 3);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsureCollectionExistsAsync());

        Assert.Equal("'smartdocs' is an alias; open the generation's physical index", ex.Message);
        Assert.Empty(service.CreatedIndexes);
    }

    [Fact]
    public async Task EnsureCollectionExistsAsync_on_a_physical_name_creates_the_index()
    {
        var service = new FakeSearchIndexClient();
        var store = new AzureAiSearchVectorStore(service, "smartdocs-g-20261119-001", vectorSize: 3);

        await store.EnsureCollectionExistsAsync();

        Assert.Equal("smartdocs-g-20261119-001", Assert.Single(service.CreatedIndexes).Name);
    }
}
