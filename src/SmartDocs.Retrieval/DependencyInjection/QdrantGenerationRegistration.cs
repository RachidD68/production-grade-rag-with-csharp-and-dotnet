using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qdrant.Client;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.Retrieval.DependencyInjection;

/// <summary>
/// Registers index generations over Qdrant: the active generation is a collection
/// alias (<see cref="QdrantAliasGenerationPointer"/>), and each generation is its own
/// collection (<see cref="QdrantGenerationIndexProvisioner"/>).
/// </summary>
public static class QdrantGenerationRegistration
{
    /// <summary>
    /// Adds <see cref="IActiveGenerationPointer"/> and <see cref="IGenerationIndexProvisioner"/>
    /// over Qdrant. A <see cref="QdrantClient"/> singleton for <paramref name="host"/> /
    /// <paramref name="port"/> is added unless one is already registered.
    /// </summary>
    /// <remarks>
    /// When a <see cref="QdrantHybridVectors"/> is registered (the Qdrant hybrid
    /// retriever registers one), the provisioner runs in hybrid mode: each generation
    /// declares the named dense and sparse vectors that retriever queries. The lookup
    /// happens when the provisioner is resolved, so registration order does not matter.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="aliasName">The alias readers resolve; generation collections are <c>{alias}__{id}</c>.</param>
    /// <param name="host">Qdrant host (default <c>localhost</c>).</param>
    /// <param name="port">Qdrant gRPC port (default 6334).</param>
    /// <param name="useScalarQuantization">Create generation collections with int8 scalar quantization.</param>
    public static IServiceCollection AddSmartDocsQdrantGenerations(
        this IServiceCollection services,
        string aliasName,
        string host = "localhost",
        int port = 6334,
        bool useScalarQuantization = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasName);
        ArgumentException.ThrowIfNullOrWhiteSpace(host);

        services.TryAddSingleton(_ => new QdrantClient(host, port));
        services.AddSingleton<IActiveGenerationPointer>(sp =>
            new QdrantAliasGenerationPointer(sp.GetRequiredService<QdrantClient>(), aliasName));
        services.AddSingleton<IGenerationIndexProvisioner>(sp =>
            sp.GetService<QdrantHybridVectors>() is { } hybrid
                ? new QdrantGenerationIndexProvisioner(sp.GetRequiredService<QdrantClient>(), hybrid, useScalarQuantization)
                : new QdrantGenerationIndexProvisioner(sp.GetRequiredService<QdrantClient>(), useScalarQuantization));
        return services;
    }
}
