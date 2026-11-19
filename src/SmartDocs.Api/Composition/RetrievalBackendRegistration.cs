using System.Globalization;
using Azure.Identity;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Qdrant.Client;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Configuration;
using SmartDocs.Retrieval.DependencyInjection;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.Api.Composition;

/// <summary>
/// The vector-store backends the API can serve from, selected by
/// <see cref="RetrievalBackendRegistration.BackendKey"/>. The values match the
/// <c>hybridBackend</c> parameter of <c>deploy/main.bicep</c>, which
/// <c>deploy/modules/appService.bicep</c> writes to <c>SmartDocs__Retrieval__Backend</c>.
/// </summary>
public static class RetrievalBackends
{
    /// <summary>The seeded in-memory demo corpus (<see cref="DemoCorpus"/>). Development only.</summary>
    public const string InMemoryDemo = "in-memory-demo";

    /// <summary>A Qdrant collection over gRPC (<see cref="QdrantVectorStore"/>).</summary>
    public const string Qdrant = "qdrant";

    /// <summary>An Azure AI Search index, keyless through managed identity (<see cref="AzureAiSearchVectorStore"/>).</summary>
    public const string AzureSearch = "azure-search";
}

/// <summary>
/// Registers the API's <see cref="IVectorStore"/> from configuration and fails at
/// startup, never on the first request, when the selection is unsafe or incomplete.
/// <para>
/// Settings (all under <c>SmartDocs:Retrieval</c>):
/// <list type="bullet">
///   <item><description><c>Backend</c>: <c>in-memory-demo</c>, <c>qdrant</c> or <c>azure-search</c>. Defaults to <c>in-memory-demo</c> in the Development environment only; required everywhere else.</description></item>
///   <item><description><c>VectorSize</c>: embedding width of the index (required for <c>qdrant</c> and <c>azure-search</c>).</description></item>
///   <item><description><c>Qdrant:Host</c>, <c>Qdrant:Collection</c> (required), <c>Qdrant:Port</c> (gRPC, default 6334), <c>Qdrant:Https</c> (default false), <c>Qdrant:ApiKey</c> (optional).</description></item>
///   <item><description><c>AzureSearch:Endpoint</c>, <c>AzureSearch:IndexName</c> (required), <c>AzureSearch:ManagedIdentityClientId</c> (optional; system-assigned identity when absent).</description></item>
/// </list>
/// </para>
/// </summary>
public static class RetrievalBackendRegistration
{
    /// <summary>The configuration section of the retrieval settings.</summary>
    public const string SectionName = "SmartDocs:Retrieval";

    /// <summary>The configuration key that selects the backend.</summary>
    public const string BackendKey = SectionName + ":Backend";

    /// <summary>The collection name of the seeded demo store.</summary>
    public const string DemoCollectionName = "smartdocs-api-demo";

    /// <summary>
    /// Register the <see cref="IVectorStore"/> selected by <see cref="BackendKey"/>.
    /// </summary>
    /// <param name="services">The DI container being built.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="environment">The host environment; the demo backend is refused outside Development.</param>
    /// <returns>The selected backend (one of the <see cref="RetrievalBackends"/> values).</returns>
    /// <exception cref="InvalidOperationException">
    /// The backend is unknown, is missing outside Development, is the demo backend
    /// outside Development, or a setting the backend requires is missing or invalid.
    /// </exception>
    public static string AddSmartDocsRetrievalBackend(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var backend = configuration[BackendKey]?.Trim();
        if (string.IsNullOrEmpty(backend))
        {
            if (!environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    $"{BackendKey} is required in the '{environment.EnvironmentName}' environment. " +
                    $"Set it to '{RetrievalBackends.Qdrant}' or '{RetrievalBackends.AzureSearch}'; " +
                    $"'{RetrievalBackends.InMemoryDemo}' is allowed in Development only.");
            }
            backend = RetrievalBackends.InMemoryDemo;
        }

        switch (backend)
        {
            case RetrievalBackends.InMemoryDemo:
                if (!environment.IsDevelopment())
                {
                    throw new InvalidOperationException(
                        $"{BackendKey} = '{RetrievalBackends.InMemoryDemo}' serves five seeded demo snippets from process memory " +
                        $"and is refused in the '{environment.EnvironmentName}' environment. " +
                        $"Select '{RetrievalBackends.Qdrant}' or '{RetrievalBackends.AzureSearch}'.");
                }
                services.AddSmartDocsInMemoryVectorStore(DemoCollectionName);
                ReplaceVectorStore(services, (inner, sp) => new DemoSeededVectorStore(
                    inner,
                    sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                    sp.GetRequiredService<IOptions<LlmClientOptions>>().Value.EmbeddingModel));
                break;

            case RetrievalBackends.Qdrant:
                AddQdrant(services, configuration);
                break;

            case RetrievalBackends.AzureSearch:
                AddAzureSearch(services, configuration);
                break;

            default:
                throw new InvalidOperationException(
                    $"{BackendKey} = '{backend}' is not a known backend. Expected '{RetrievalBackends.InMemoryDemo}', " +
                    $"'{RetrievalBackends.Qdrant}' or '{RetrievalBackends.AzureSearch}'.");
        }

        return backend;
    }

    private static void AddQdrant(IServiceCollection services, IConfiguration configuration)
    {
        var vectorSize = RequiredVectorSize(configuration);
        var host = Required(configuration, $"{SectionName}:Qdrant:Host");
        var collection = Required(configuration, $"{SectionName}:Qdrant:Collection");
        var port = configuration.GetValue($"{SectionName}:Qdrant:Port", 6334);
        var https = configuration.GetValue($"{SectionName}:Qdrant:Https", false);
        var apiKey = configuration[$"{SectionName}:Qdrant:ApiKey"];

        if (string.IsNullOrWhiteSpace(apiKey) && !https)
        {
            services.AddSmartDocsQdrantVectorStore(collection, vectorSize, host, port);
            return;
        }

        // The registration extension builds a plain-text, keyless client; a secured
        // Qdrant needs the API key (and usually TLS) on the client itself.
        services.AddSingleton<IVectorStore>(_ => new QdrantVectorStore(
            new QdrantClient(host, port, https, string.IsNullOrWhiteSpace(apiKey) ? null : apiKey),
            collection,
            vectorSize));
    }

    private static void AddAzureSearch(IServiceCollection services, IConfiguration configuration)
    {
        var vectorSize = RequiredVectorSize(configuration);
        var endpointKey = $"{SectionName}:AzureSearch:Endpoint";
        var endpointValue = Required(configuration, endpointKey);
        if (!Uri.TryCreate(endpointValue, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException($"{endpointKey} = '{endpointValue}' is not an absolute https URI.");
        }
        var indexName = Required(configuration, $"{SectionName}:AzureSearch:IndexName");

        // deploy/modules/azureSearch.bicep sets disableLocalAuth: the service accepts
        // Entra ID tokens only, so the store authenticates with the site's managed identity.
        var clientId = configuration[$"{SectionName}:AzureSearch:ManagedIdentityClientId"];
        var credential = string.IsNullOrWhiteSpace(clientId)
            ? new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)
            : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));

        services.AddSmartDocsAzureAiSearchVectorStore(endpoint, indexName, vectorSize, credential);
    }

    private static int RequiredVectorSize(IConfiguration configuration)
    {
        var key = $"{SectionName}:VectorSize";
        var raw = Required(configuration, key);
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) || size <= 0)
        {
            throw new InvalidOperationException($"{key} = '{raw}' is not a positive integer.");
        }
        return size;
    }

    private static string Required(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} is required by {BackendKey} = '{configuration[BackendKey]}'.");
        }
        return value.Trim();
    }

    // Wrap the last IVectorStore registration (singleton) in a decorator.
    private static void ReplaceVectorStore(
        IServiceCollection services,
        Func<IVectorStore, IServiceProvider, IVectorStore> decorate)
    {
        var descriptor = services.Last(d => d.ServiceType == typeof(IVectorStore) && !d.IsKeyedService);
        services.Remove(descriptor);
        var factory = descriptor.ImplementationFactory
            ?? throw new InvalidOperationException("The vector-store registration is expected to be a factory.");
        services.AddSingleton<IVectorStore>(sp => decorate((IVectorStore)factory(sp), sp));
    }
}
