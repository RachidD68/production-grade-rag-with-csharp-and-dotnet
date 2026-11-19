using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.Generations;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// The API picks its vector backend from <c>SmartDocs:Retrieval:Backend</c> (the setting
/// <c>deploy/modules/appService.bicep</c> writes), checked against the named composition,
/// and refuses to start when the demo store would serve production or a backend setting
/// is missing. Each backend is the provisioner of its generations; the reader store is
/// always the authorized one. Construction only: no Qdrant or Azure AI Search service is
/// contacted.
/// </summary>
public sealed class RetrievalBackendSelectionTests : IDisposable
{
    private readonly CompositionFixture _files = new();

    public void Dispose() => _files.Dispose();

    private Dictionary<string, string?> QdrantSettings()
    {
        var settings = _files.Azure();
        settings.Remove("SmartDocs:Retrieval:AzureSearch:Endpoint");
        settings.Remove("SmartDocs:Retrieval:AzureSearch:IndexName");
        settings["SmartDocs:Retrieval:Backend"] = "qdrant";
        settings["SmartDocs:Retrieval:Qdrant:Host"] = "qdrant.internal";
        settings["SmartDocs:Retrieval:Qdrant:Collection"] = "smartdocs-chunks";
        return settings;
    }

    private static Exception? StartupFailure(string environment, Dictionary<string, string?> settings)
    {
        using var host = new ApiTestHost(environment, settings, headerAuth: false);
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
        var settings = _files.Azure();
        settings["SmartDocs:Retrieval:Backend"] = "in-memory-demo";

        var ex = StartupFailure("Production", settings);

        Assert.NotNull(ex);
        Assert.Contains("in-memory-demo", AllMessages(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void Production_without_a_backend_setting_fails_at_startup()
    {
        var settings = _files.Azure();
        settings.Remove("SmartDocs:Retrieval:Backend");

        var ex = StartupFailure("Production", settings);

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
        var settings = _files.Azure();
        settings.Remove(missing);

        var ex = StartupFailure("Production", settings);

        Assert.NotNull(ex);
        Assert.Contains(missing, AllMessages(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void Qdrant_backend_provisions_qdrant_generations_behind_the_authorized_store()
    {
        using var host = new ApiTestHost("Production", QdrantSettings(), headerAuth: false);

        var store = host.Services.GetRequiredService<IVectorStore>();

        Assert.IsType<AuthorizedVectorStore>(store);
        Assert.Equal("smartdocs-chunks", store.CollectionName);
        Assert.IsType<QdrantGenerationIndexProvisioner>(host.Services.GetRequiredService<IGenerationIndexProvisioner>());
        Assert.Equal("qdrant-alias", host.Services.GetRequiredService<IActiveGenerationPointer>().Kind);
    }

    [Fact]
    public void Azure_search_backend_provisions_azure_generations_behind_the_authorized_store()
    {
        using var host = new ApiTestHost("Production", _files.Azure(), headerAuth: false);

        var store = host.Services.GetRequiredService<IVectorStore>();

        Assert.IsType<AuthorizedVectorStore>(store);
        Assert.Equal("smartdocs-chunks", store.CollectionName);
        Assert.IsType<AzureSearchGenerationIndexProvisioner>(host.Services.GetRequiredService<IGenerationIndexProvisioner>());
        Assert.Equal("azure-search-alias", host.Services.GetRequiredService<IActiveGenerationPointer>().Kind);
    }

    [Fact]
    public void Development_defaults_to_the_seeded_demo_store()
    {
        using var host = new ApiTestHost("Development");

        var store = host.Services.GetRequiredService<IVectorStore>();

        Assert.IsType<AuthorizedVectorStore>(store);
        Assert.Equal("smartdocs-api-demo", store.CollectionName);
        Assert.IsType<InMemoryGenerationIndexProvisioner>(host.Services.GetRequiredService<IGenerationIndexProvisioner>());
    }
}
