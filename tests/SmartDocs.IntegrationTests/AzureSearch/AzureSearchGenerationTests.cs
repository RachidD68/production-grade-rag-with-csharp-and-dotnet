using Azure;
using Azure.Search.Documents.Indexes.Models;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.AzureSearch;

/// <summary>
/// Index generations against a live Azure AI Search service: the alias pointer's ETag
/// compare-and-swap wins once and loses on a stale expectation, and
/// <see cref="AzureAiSearchVectorStore.EnsureCollectionExistsAsync"/> on the alias name
/// throws and creates nothing. Gated like <see cref="AzureAiSearchConformanceTests"/>.
/// </summary>
[Trait("Category", "RealAzureSearch")]
public sealed class AzureSearchGenerationTests
{
    private const string GateVar = "RUN_AZURE_SEARCH_INTEGRATION";
    private const string HowToRun = "set AZURE_SEARCH_ENDPOINT and AZURE_SEARCH_API_KEY";

    private static IndexGeneration Generation(string alias, string id) => new(
        id,
        IndexGenerationState.Ready,
        $"{alias}__{id}",
        new IndexGenerationSpec(new EmbeddingProfile("itest", 4, "cosine"), "fixed-512",
            [new ParserIdentity("markdown-frontmatter", "2.0.0")], "azure-search/hnsw/2026-10-01"),
        1,
        DateTimeOffset.UtcNow,
        []);

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Pointer_swap_succeeds_once_and_fails_on_a_stale_expected_value()
    {
        var client = AzureAiSearchConformanceTests.Service.Client;
        var alias = $"sd-itest-{Guid.NewGuid():N}"[..24];
        var provisioner = new AzureSearchGenerationIndexProvisioner(client);
        var g1 = Generation(alias, "g-20261119-001");
        var g2 = Generation(alias, "g-20261119-002");
        var g3 = Generation(alias, "g-20261119-003");
        var pointer = new AzureSearchAliasGenerationPointer(client, alias);

        try
        {
            foreach (var g in new[] { g1, g2, g3 })
            {
                await provisioner.CreateAsync(g);
            }

            Assert.Null(await pointer.ReadAsync());
            Assert.True(await pointer.TryCompareAndSwapAsync(null, g1));
            Assert.False(await pointer.TryCompareAndSwapAsync(null, g2));

            var atG1 = await pointer.ReadAsync();
            Assert.Equal(g1.Id, atG1?.GenerationId);
            Assert.True(await pointer.TryCompareAndSwapAsync(atG1, g2));
            Assert.False(await pointer.TryCompareAndSwapAsync(atG1, g3));

            var active = await pointer.ReadAsync();
            Assert.Equal(new ActiveGeneration(g2.Id, AzureSearchGenerationIndexProvisioner.ServiceIndexName(g2.PhysicalIndexName), active!.Value.Revision), active);
        }
        finally
        {
            await DeleteAliasAsync(alias);
            foreach (var g in new[] { g1, g2, g3 })
            {
                await provisioner.DropAsync(g);
            }
        }
    }

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Ensure_on_the_alias_name_throws_and_creates_nothing()
    {
        var client = AzureAiSearchConformanceTests.Service.Client;
        var alias = $"sd-itest-{Guid.NewGuid():N}"[..24];
        var provisioner = new AzureSearchGenerationIndexProvisioner(client);
        var g1 = Generation(alias, "g-20261119-001");

        try
        {
            await provisioner.CreateAsync(g1);
            await client.CreateAliasAsync(new SearchAlias(alias, AzureSearchGenerationIndexProvisioner.ServiceIndexName(g1.PhysicalIndexName)));

            var reader = new AzureAiSearchVectorStore(client, alias, vectorSize: 4);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.EnsureCollectionExistsAsync());
            Assert.Contains("is an alias", ex.Message, StringComparison.Ordinal);

            var lookup = await Assert.ThrowsAsync<RequestFailedException>(() => client.GetIndexAsync(alias));
            Assert.Equal(404, lookup.Status);
        }
        finally
        {
            await DeleteAliasAsync(alias);
            await provisioner.DropAsync(g1);
        }
    }

    private static async Task DeleteAliasAsync(string alias)
    {
        try
        {
            await AzureAiSearchConformanceTests.Service.Client.DeleteAliasAsync(alias, new MatchConditions(), CancellationToken.None);
        }
        catch (RequestFailedException)
        {
            // best-effort cleanup
        }
    }
}
