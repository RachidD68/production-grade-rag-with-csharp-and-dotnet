using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// The API picks its vector store from <c>SmartDocs:Retrieval:Backend</c> (the
/// setting <c>deploy/modules/appService.bicep</c> writes) and refuses to start
/// when the demo store would serve production or a backend setting is missing.
/// Construction only: no Qdrant or Azure AI Search service is contacted.
/// </summary>
public sealed class RetrievalBackendSelectionTests
{
    private static Dictionary<string, string?> QdrantSettings() => new()
    {
        ["SmartDocs:Retrieval:Backend"] = "qdrant",
        ["SmartDocs:Retrieval:VectorSize"] = "1536",
        ["SmartDocs:Retrieval:Qdrant:Host"] = "qdrant.internal",
        ["SmartDocs:Retrieval:Qdrant:Collection"] = "smartdocs-chunks",
    };

    private static Dictionary<string, string?> AzureSearchSettings() => new()
    {
        ["SmartDocs:Retrieval:Backend"] = "azure-search",
        ["SmartDocs:Retrieval:VectorSize"] = "1536",
        ["SmartDocs:Retrieval:AzureSearch:Endpoint"] = "https://example-search.search.windows.net",
        ["SmartDocs:Retrieval:AzureSearch:IndexName"] = "smartdocs-chunks",
    };

    private static Exception? StartupFailure(string environment, Dictionary<string, string?> settings)
    {
        using var host = new ApiTestHost(environment, settings);
        return Record.Exception(() =>
        {
            using var client = host.CreateClient();
        });
    }

    private static string AllMessages(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }
        return string.Join(" | ", messages);
    }

    [Fact]
    public void Production_with_the_demo_backend_fails_at_startup()
    {
        var ex = StartupFailure("Production", new() { ["SmartDocs:Retrieval:Backend"] = "in-memory-demo" });

        Assert.NotNull(ex);
        Assert.Contains("in-memory-demo", AllMessages(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void Production_without_a_backend_setting_fails_at_startup()
    {
        var ex = StartupFailure("Production", new());

        Assert.NotNull(ex);
        Assert.Contains("SmartDocs:Retrieval:Backend", AllMessages(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_backend_fails_at_startup()
    {
        var ex = StartupFailure("Development", new() { ["SmartDocs:Retrieval:Backend"] = "pinecone" });

        Assert.NotNull(ex);
        Assert.Contains("pinecone", AllMessages(ex), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SmartDocs:Retrieval:Qdrant:Host")]
    [InlineData("SmartDocs:Retrieval:Qdrant:Collection")]
    [InlineData("SmartDocs:Retrieval:VectorSize")]
    public void Qdrant_backend_with_a_missing_setting_fails_at_startup(string missing)
    {
        var settings = QdrantSettings();
        settings.Remove(missing);

        var ex = StartupFailure("Production", settings);

        Assert.NotNull(ex);
        Assert.Contains(missing, AllMessages(ex), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SmartDocs:Retrieval:AzureSearch:Endpoint")]
    [InlineData("SmartDocs:Retrieval:AzureSearch:IndexName")]
    public void Azure_search_backend_with_a_missing_setting_fails_at_startup(string missing)
    {
        var settings = AzureSearchSettings();
        settings.Remove(missing);

        var ex = StartupFailure("Production", settings);

        Assert.NotNull(ex);
        Assert.Contains(missing, AllMessages(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_backend_registers_the_qdrant_store()
    {
        using var host = new ApiTestHost("Production", QdrantSettings());

        var store = host.Services.GetRequiredService<IVectorStore>();

        Assert.IsType<QdrantVectorStore>(store);
        Assert.Equal("smartdocs-chunks", store.CollectionName);
    }

    [Fact]
    public void Azure_search_backend_registers_the_azure_ai_search_store()
    {
        using var host = new ApiTestHost("Production", AzureSearchSettings());

        var store = host.Services.GetRequiredService<IVectorStore>();

        Assert.IsType<AzureAiSearchVectorStore>(store);
        Assert.Equal("smartdocs-chunks", store.CollectionName);
    }

    [Fact]
    public void Development_defaults_to_the_seeded_demo_store()
    {
        using var host = new ApiTestHost("Development");

        var store = host.Services.GetRequiredService<IVectorStore>();

        Assert.Equal("smartdocs-api-demo", store.CollectionName);
    }
}
