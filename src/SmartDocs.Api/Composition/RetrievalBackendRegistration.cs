using System.Globalization;
using Azure.Core;
using Azure.Identity;
using Azure.Search.Documents.Indexes;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qdrant.Client;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;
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
    /// <summary>The seeded in-memory demo corpus (<see cref="DemoCorpus"/>). Development only (OfflineDemo).</summary>
    public const string InMemoryDemo = "in-memory-demo";

    /// <summary>One Qdrant collection per generation, over gRPC (<see cref="QdrantGenerationIndexProvisioner"/>).</summary>
    public const string Qdrant = "qdrant";

    /// <summary>One Azure AI Search index per generation, keyless through managed identity (<see cref="AzureSearchGenerationIndexProvisioner"/>).</summary>
    public const string AzureSearch = "azure-search";
}

/// <summary>
/// Registers the backend the API reads its index generations from, and fails at startup,
/// never on the first request, when the selection is unsafe or incomplete.
/// <para>
/// Each backend is registered as an <see cref="IGenerationIndexProvisioner"/>: the reader
/// path (<c>AddSmartDocsAuthorizedRetrieval</c>) opens the physical index the request was
/// pinned to through it, and never the alias name. The shared client is registered too
/// (<see cref="QdrantClient"/> or <see cref="SearchIndexClient"/>), so the alias pointer of
/// the same backend reuses it.
/// </para>
/// <para>
/// Settings (all under <c>SmartDocs:Retrieval</c>):
/// <list type="bullet">
///   <item><description><c>Backend</c>: <c>in-memory-demo</c>, <c>qdrant</c> or <c>azure-search</c>. Defaults to <c>in-memory-demo</c> in the Development environment only; required everywhere else.</description></item>
///   <item><description><c>VectorSize</c>: embedding width of the index (required for <c>qdrant</c> and <c>azure-search</c>).</description></item>
///   <item><description><c>Qdrant:Host</c>, <c>Qdrant:Collection</c> (required; the alias), <c>Qdrant:Port</c> (gRPC, default 6334), <c>Qdrant:Https</c> (default false), <c>Qdrant:ApiKey</c> (optional).</description></item>
///   <item><description><c>AzureSearch:Endpoint</c>, <c>AzureSearch:IndexName</c> (required; the alias), <c>AzureSearch:ManagedIdentityClientId</c> (optional; system-assigned identity when absent).</description></item>
/// </list>
/// </para>
/// </summary>
public static class RetrievalBackendRegistration
{
    /// <summary>The configuration section of the retrieval settings.</summary>
    public const string SectionName = "SmartDocs:Retrieval";

    /// <summary>The configuration key that selects the backend.</summary>
    public const string BackendKey = SectionName + ":Backend";

    /// <summary>The logical (alias) name of the seeded demo index.</summary>
    public const string DemoCollectionName = "smartdocs-api-demo";

    /// <summary>
    /// Register the <see cref="IGenerationIndexProvisioner"/> of the backend selected by
    /// <see cref="BackendKey"/>.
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

        var problems = SettingProblems(configuration, backend);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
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
                // One in-memory store per generation; OfflineDemo seeds the first one at startup.
                services.TryAddSingleton<IGenerationIndexProvisioner>(_ =>
                    new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name)));
                break;

            case RetrievalBackends.Qdrant:
                AddQdrant(services, configuration);
                break;

            case RetrievalBackends.AzureSearch:
                AddAzureSearch(services, configuration);
                break;
        }

        return backend;
    }

    /// <summary>
    /// What is missing or invalid for <paramref name="backend"/>: one sentence per problem,
    /// each naming its configuration key. Empty when the backend can be composed.
    /// </summary>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="backend">The selected backend.</param>
    public static IReadOnlyList<string> SettingProblems(IConfiguration configuration, string backend)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(backend);
        var problems = new List<string>();
        switch (backend)
        {
            case RetrievalBackends.InMemoryDemo:
                break;

            case RetrievalBackends.Qdrant:
                VectorSize(configuration, backend, problems);
                Required(configuration, backend, $"{SectionName}:Qdrant:Host", problems);
                Required(configuration, backend, $"{SectionName}:Qdrant:Collection", problems);
                break;

            case RetrievalBackends.AzureSearch:
                VectorSize(configuration, backend, problems);
                var endpointKey = $"{SectionName}:AzureSearch:Endpoint";
                if (Required(configuration, backend, endpointKey, problems) is { } value
                    && (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps))
                {
                    problems.Add($"{endpointKey} = '{value}' is not an absolute https URI.");
                }
                Required(configuration, backend, $"{SectionName}:AzureSearch:IndexName", problems);
                break;

            default:
                problems.Add(
                    $"{BackendKey} = '{backend}' is not a known backend. Expected '{RetrievalBackends.InMemoryDemo}', " +
                    $"'{RetrievalBackends.Qdrant}' or '{RetrievalBackends.AzureSearch}'.");
                break;
        }
        return problems;
    }

    private static void AddQdrant(IServiceCollection services, IConfiguration configuration)
    {
        var host = configuration[$"{SectionName}:Qdrant:Host"]!.Trim();
        var port = configuration.GetValue($"{SectionName}:Qdrant:Port", 6334);
        var https = configuration.GetValue($"{SectionName}:Qdrant:Https", false);
        var apiKey = configuration[$"{SectionName}:Qdrant:ApiKey"];

        // A secured Qdrant needs the API key (and usually TLS) on the client itself. The
        // client connects lazily, so startup never waits for (or fails on) the server.
        services.TryAddSingleton(_ => new QdrantClient(host, port, https, string.IsNullOrWhiteSpace(apiKey) ? null : apiKey));
        // Hybrid-aware, like AddSmartDocsQdrantGenerations: when the Qdrant hybrid retriever
        // registered its QdrantHybridVectors, every generation is created with the named dense
        // and sparse vectors that retriever queries. Looked up at resolve time, so the order
        // of the registrations does not matter.
        services.TryAddSingleton<IGenerationIndexProvisioner>(sp =>
            sp.GetService<QdrantHybridVectors>() is { } hybrid
                ? new QdrantGenerationIndexProvisioner(sp.GetRequiredService<QdrantClient>(), hybrid)
                : new QdrantGenerationIndexProvisioner(sp.GetRequiredService<QdrantClient>()));
    }

    private static void AddAzureSearch(IServiceCollection services, IConfiguration configuration)
    {
        var endpoint = new Uri(configuration[$"{SectionName}:AzureSearch:Endpoint"]!.Trim());

        // deploy/modules/azureSearch.bicep sets disableLocalAuth: the service accepts
        // Entra ID tokens only, so the client authenticates with the site's managed identity.
        var clientId = configuration[$"{SectionName}:AzureSearch:ManagedIdentityClientId"];
        TokenCredential credential = string.IsNullOrWhiteSpace(clientId)
            ? new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)
            : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));

        services.TryAddSingleton(_ => new SearchIndexClient(endpoint, credential));
        services.TryAddSingleton<IGenerationIndexProvisioner>(sp =>
            new AzureSearchGenerationIndexProvisioner(sp.GetRequiredService<SearchIndexClient>()));
    }

    private static void VectorSize(IConfiguration configuration, string backend, List<string> problems)
    {
        var key = $"{SectionName}:VectorSize";
        if (Required(configuration, backend, key, problems) is { } raw
            && (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) || size <= 0))
        {
            problems.Add($"{key} = '{raw}' is not a positive integer.");
        }
    }

    private static string? Required(IConfiguration configuration, string backend, string key, List<string> problems)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            problems.Add($"{key} is required by {BackendKey} = '{backend}'.");
            return null;
        }
        return value.Trim();
    }
}
