using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using SmartDocs.Api.Composition;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// The API's <c>qdrant</c> backend provisions generations in the layout the registered
/// retriever reads: hybrid collections (named dense + sparse vectors) when a
/// <see cref="QdrantHybridVectors"/> is registered, one unnamed vector otherwise, the same
/// rule as <c>AddSmartDocsQdrantGenerations</c>. Construction only: the
/// <c>QdrantClient</c> connects lazily, so no Qdrant server is contacted.
/// </summary>
public sealed class QdrantProvisionerCompositionTests
{
    private static ServiceProvider Compose(QdrantHybridVectors? hybrid)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmartDocs:Retrieval:Backend"] = "qdrant",
                ["SmartDocs:Retrieval:VectorSize"] = "768",
                ["SmartDocs:Retrieval:Qdrant:Host"] = "qdrant.internal",
                ["SmartDocs:Retrieval:Qdrant:Collection"] = "smartdocs-chunks",
            })
            .Build();
        var services = new ServiceCollection();
        if (hybrid is not null)
        {
            services.AddSingleton(hybrid);
        }

        services.AddSmartDocsRetrievalBackend(configuration, new TestEnvironment());
        return services.BuildServiceProvider();
    }

    [Fact]
    public void With_hybrid_vectors_registered_the_provisioner_creates_hybrid_generations()
    {
        var hybrid = new QdrantHybridVectors("dense-v", "sparse-v");
        using var provider = Compose(hybrid);

        var provisioner = Assert.IsType<QdrantGenerationIndexProvisioner>(
            provider.GetRequiredService<IGenerationIndexProvisioner>());

        Assert.NotNull(provisioner.HybridVectors);
        Assert.Equal(hybrid, provisioner.HybridVectors);
    }

    [Fact]
    public void Without_hybrid_vectors_the_provisioner_creates_single_vector_generations()
    {
        using var provider = Compose(hybrid: null);

        var provisioner = Assert.IsType<QdrantGenerationIndexProvisioner>(
            provider.GetRequiredService<IGenerationIndexProvisioner>());

        Assert.Null(provisioner.HybridVectors);
    }

    [Fact]
    public void Hybrid_vectors_registered_after_the_backend_are_still_picked_up()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmartDocs:Retrieval:Backend"] = "qdrant",
                ["SmartDocs:Retrieval:VectorSize"] = "768",
                ["SmartDocs:Retrieval:Qdrant:Host"] = "qdrant.internal",
                ["SmartDocs:Retrieval:Qdrant:Collection"] = "smartdocs-chunks",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSmartDocsRetrievalBackend(configuration, new TestEnvironment());
        services.AddSingleton(new QdrantHybridVectors());
        using var provider = services.BuildServiceProvider();

        var provisioner = Assert.IsType<QdrantGenerationIndexProvisioner>(
            provider.GetRequiredService<IGenerationIndexProvisioner>());

        Assert.NotNull(provisioner.HybridVectors);
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;

        public string ApplicationName { get; set; } = "SmartDocs.Api";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
