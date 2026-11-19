using Azure;
using Azure.Search.Documents.Indexes.Models;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.DependencyInjection;
using SmartDocs.Retrieval.Generations;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// The Azure AI Search side of index generations: the alias pointer is a true
/// compare-and-swap on the alias ETag, and the provisioner creates, opens (without
/// any service call) and drops one physical index per generation. The service is
/// <see cref="FakeSearchIndexClient"/>; the live run is the gated
/// <c>AzureSearchGenerationTests</c> in IntegrationTests.
/// </summary>
public sealed class AzureAiSearchGenerationTests
{
    private const string Alias = "smartdocs";

    private static IndexGeneration Generation(string id, string distance = "cosine", int dimensions = 3) => new(
        Id: id,
        State: IndexGenerationState.Ready,
        PhysicalIndexName: $"{Alias}__{id}",
        Spec: new IndexGenerationSpec(new EmbeddingProfile("test-model", dimensions, distance), "fixed-512",
            [new ParserIdentity("markdown-frontmatter", "2.0.0")], "azure-search/hnsw/2026-10-01"),
        Revision: 3,
        CreatedUtc: new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero),
        History: []);

    [Fact]
    public void Pointer_kind_is_azure_search_alias()
    {
        Assert.Equal("azure-search-alias", new AzureSearchAliasGenerationPointer(new FakeSearchIndexClient(), Alias).Kind);
    }

    [Fact]
    public async Task An_unset_alias_reads_as_null()
    {
        var pointer = new AzureSearchAliasGenerationPointer(new FakeSearchIndexClient(), Alias);

        Assert.Null(await pointer.ReadAsync());
    }

    [Fact]
    public async Task Read_maps_the_physical_index_back_to_the_generation_id_and_uses_the_etag_as_revision()
    {
        var service = new FakeSearchIndexClient();
        var seeded = service.SeedAlias(Alias, "smartdocs-g-20261119-001");
        var pointer = new AzureSearchAliasGenerationPointer(service, Alias);

        var active = await pointer.ReadAsync();

        Assert.Equal(new ActiveGeneration("g-20261119-001", "smartdocs-g-20261119-001", seeded.ETag!.Value.ToString()), active);
    }

    [Fact]
    public async Task The_first_publish_creates_the_alias()
    {
        var service = new FakeSearchIndexClient();
        var pointer = new AzureSearchAliasGenerationPointer(service, Alias);

        Assert.True(await pointer.TryCompareAndSwapAsync(null, Generation("g-20261119-001")));

        var active = await pointer.ReadAsync();
        Assert.Equal("g-20261119-001", active?.GenerationId);
        Assert.Equal(["smartdocs-g-20261119-001"], service.Aliases[Alias].Indexes);
    }

    [Theory]
    // Azure AI Search index names forbid consecutive dashes and consecutive
    // underscores, so the registry's {alias}__{id} becomes {alias}-{id}.
    [InlineData("smartdocs__g-20261119-001", "smartdocs-g-20261119-001")]
    [InlineData("smartdocs-g-20261119-001", "smartdocs-g-20261119-001")]
    [InlineData("smart_docs__g-20261119-001", "smart_docs-g-20261119-001")]
    public void Registry_names_map_to_valid_service_index_names(string registryName, string serviceName)
    {
        Assert.Equal(serviceName, AzureSearchGenerationIndexProvisioner.ServiceIndexName(registryName));
        Assert.True(FakeSearchIndexClient.IsValidServiceName(serviceName));
    }

    [Theory]
    [InlineData("SmartDocs__G1")]
    [InlineData("smartdocs--g-1")]
    [InlineData("smartdocs___g-1")]
    [InlineData("smartdocs__-g-1")]
    [InlineData("-smartdocs__g-1")]
    [InlineData("smartdocs__g-1-")]
    [InlineData("smart docs__g-1")]
    public void Names_the_service_would_reject_are_refused(string registryName)
    {
        Assert.Throws<ArgumentException>(() => AzureSearchGenerationIndexProvisioner.ServiceIndexName(registryName));
    }

    [Theory]
    [InlineData("smartdocs-g-20261119-001", "g-20261119-001")]
    [InlineData("smartdocs__g-20261119-001", "g-20261119-001")]
    [InlineData("legacy-index", "legacy-index")]
    public void Generation_id_is_read_back_from_the_service_name(string physical, string id)
    {
        Assert.Equal(id, AzureSearchAliasGenerationPointer.GenerationIdOf(Alias, physical));
    }

    [Fact]
    public async Task An_unset_expectation_loses_when_the_alias_exists()
    {
        var service = new FakeSearchIndexClient();
        service.SeedAlias(Alias, "smartdocs-g-20261119-001");
        var pointer = new AzureSearchAliasGenerationPointer(service, Alias);

        Assert.False(await pointer.TryCompareAndSwapAsync(null, Generation("g-20261119-002")));
        Assert.Equal(["smartdocs-g-20261119-001"], service.Aliases[Alias].Indexes);
    }

    [Fact]
    public async Task The_swap_succeeds_once_and_a_stale_expectation_loses()
    {
        var service = new FakeSearchIndexClient();
        var pointer = new AzureSearchAliasGenerationPointer(service, Alias);
        Assert.True(await pointer.TryCompareAndSwapAsync(null, Generation("g-20261119-001")));
        var g1 = await pointer.ReadAsync();

        Assert.True(await pointer.TryCompareAndSwapAsync(g1, Generation("g-20261119-002")));
        // A second writer still holding g1's ETag loses: the alias did not move again.
        Assert.False(await pointer.TryCompareAndSwapAsync(g1, Generation("g-20261119-003")));

        var active = await pointer.ReadAsync();
        Assert.Equal("g-20261119-002", active?.GenerationId);
        Assert.NotEqual(g1!.Value.Revision, active!.Value.Revision);
    }

    [Fact]
    public async Task A_swap_against_a_deleted_alias_loses()
    {
        var service = new FakeSearchIndexClient();
        var pointer = new AzureSearchAliasGenerationPointer(service, Alias);
        var stale = new ActiveGeneration("g-20261119-001", "smartdocs-g-20261119-001", "\"0x0001\"");

        Assert.False(await pointer.TryCompareAndSwapAsync(stale, Generation("g-20261119-002")));
        Assert.Empty(service.Aliases);
    }

    [Fact]
    public async Task Provisioner_creates_the_physical_index_with_the_generation_dimensions_and_metric()
    {
        var service = new FakeSearchIndexClient();
        var provisioner = new AzureSearchGenerationIndexProvisioner(service);

        var store = await provisioner.CreateAsync(Generation("g-20261119-002", distance: "dot", dimensions: 8));

        Assert.Equal("smartdocs-g-20261119-002", store.CollectionName);
        var index = Assert.Single(service.CreatedIndexes);
        Assert.Equal("smartdocs-g-20261119-002", index.Name);
        Assert.Equal(8, Assert.Single(index.Fields, f => f.Name == "vector").VectorSearchDimensions);
        var hnsw = Assert.IsType<HnswAlgorithmConfiguration>(Assert.Single(index.VectorSearch.Algorithms));
        Assert.Equal(VectorSearchAlgorithmMetric.DotProduct, hnsw.Parameters.Metric);
    }

    [Fact]
    public void Provisioner_open_makes_no_service_call()
    {
        var service = new FakeSearchIndexClient();
        var provisioner = new AzureSearchGenerationIndexProvisioner(service);

        var store = provisioner.Open(Generation("g-20261119-001"));

        Assert.Equal("smartdocs-g-20261119-001", store.CollectionName);
        Assert.Empty(service.CreatedIndexes);
        Assert.Equal(0, service.AliasReads);
    }

    [Fact]
    public async Task Provisioner_drop_deletes_the_index_and_ignores_a_missing_one()
    {
        var service = new FakeSearchIndexClient();
        var provisioner = new AzureSearchGenerationIndexProvisioner(service);
        var g = Generation("g-20261119-001");
        await provisioner.CreateAsync(g);

        await provisioner.DropAsync(g);
        await provisioner.DropAsync(g);

        Assert.Equal(["smartdocs-g-20261119-001"], service.DeletedIndexes);
    }

    [Theory]
    [InlineData("manhattan")]
    [InlineData("")]
    public async Task Provisioner_refuses_an_unknown_distance(string distance)
    {
        var provisioner = new AzureSearchGenerationIndexProvisioner(new FakeSearchIndexClient());

        await Assert.ThrowsAsync<NotSupportedException>(() => provisioner.CreateAsync(Generation("g-20261119-001", distance)));
    }

    [Fact]
    public void Di_registers_the_alias_pointer_and_the_provisioner()
    {
        var services = new ServiceCollection()
            .AddSmartDocsAzureSearchGenerations(new Uri("https://example.search.windows.net"), Alias, new AzureKeyCredential("test-key"));
        using var provider = services.BuildServiceProvider();

        var pointer = Assert.IsType<AzureSearchAliasGenerationPointer>(provider.GetRequiredService<IActiveGenerationPointer>());
        Assert.Equal(Alias, pointer.AliasName);
        Assert.IsType<AzureSearchGenerationIndexProvisioner>(provider.GetRequiredService<IGenerationIndexProvisioner>());
    }
}
