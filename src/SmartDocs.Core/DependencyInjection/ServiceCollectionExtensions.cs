using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OllamaSharp;
using OpenAI;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Tokens;

namespace SmartDocs.Core.DependencyInjection;

/// <summary>
/// DI registration extensions for SmartDocs.Core. The seed of the
/// <c>services.AddSmartDocsRagPipeline()</c> NuGet pattern that ships in
/// Chapter 25.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// The Microsoft Entra ID token scope for Azure OpenAI / Microsoft Foundry
    /// models on the <c>/openai/v1/</c> endpoint.
    /// </summary>
    public const string AzureOpenAITokenScope = "https://ai.azure.com/.default";

    /// <summary>
    /// Wire up the SmartDocs core services: <see cref="LlmClientOptions"/>,
    /// <see cref="IChatClient"/>, <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/>,
    /// and <see cref="ITokenCounter"/>.
    /// </summary>
    /// <param name="services">The DI container being built.</param>
    /// <param name="configuration">
    /// Application configuration. The <c>SmartDocs:Llm</c> section is bound
    /// to <see cref="LlmClientOptions"/>; the active provider determines
    /// which client implementation is registered (<see cref="LlmProvider.Offline"/>:
    /// the deterministic Core offline clients, no network).
    /// </param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    /// <remarks>
    /// Azure OpenAI is reached through the plain OpenAI SDK on the resource's
    /// <c>/openai/v1/</c> endpoint (no <c>api-version</c>, no Azure-specific client
    /// package), authenticated with an API key or, when
    /// <see cref="LlmClientOptions.UseEntraId"/> is set, with the
    /// <see cref="AuthenticationTokenProvider"/> registered in DI (for example
    /// <c>DefaultAzureCredential</c>). When a <see cref="LlmTransportRegistration"/>
    /// names a resilient <see cref="HttpClient"/>, provider traffic goes through it.
    /// </remarks>
    public static IServiceCollection AddSmartDocsCore(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<LlmClientOptions>()
            .Bind(configuration.GetSection(LlmClientOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                static opts => opts.Provider != LlmProvider.AzureOpenAI
                    || opts.UseEntraId
                    || !string.IsNullOrWhiteSpace(opts.ApiKey),
                "SmartDocs:Llm:ApiKey is required when Provider is AzureOpenAI, unless SmartDocs:Llm:UseEntraId is true.")
            .ValidateOnStart();

        services.AddSingleton<IChatClient>(BuildChatClient);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(BuildEmbeddingGenerator);
        services.AddSingleton<ITokenCounter>(_ => new TokenCounter());

        return services;
    }

    private static IChatClient BuildChatClient(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptions<LlmClientOptions>>().Value;
        var transport = ResolveTransport(sp, LlmTransportRegistration.ChatClientName);
        return options.Provider switch
        {
            LlmProvider.Ollama => CreateOllamaClient(options, options.ChatModel, transport),

            LlmProvider.AzureOpenAI => CreateAzureOpenAIClient(sp, options, transport)
                .GetChatClient(options.ChatModel)
                .AsIChatClient(),

            LlmProvider.Offline => new OfflineExtractiveChatClient(),

            _ => throw new InvalidOperationException($"Unsupported provider: {options.Provider}"),
        };
    }

    private static IEmbeddingGenerator<string, Embedding<float>> BuildEmbeddingGenerator(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptions<LlmClientOptions>>().Value;
        var transport = ResolveTransport(sp, LlmTransportRegistration.EmbeddingClientName);
        return options.Provider switch
        {
            LlmProvider.Ollama => CreateOllamaClient(options, options.EmbeddingModel, transport),

            LlmProvider.AzureOpenAI => CreateAzureOpenAIClient(sp, options, transport)
                .GetEmbeddingClient(options.EmbeddingModel)
                .AsIEmbeddingGenerator(),

            LlmProvider.Offline => new HashingEmbeddingGenerator(),

            _ => throw new InvalidOperationException($"Unsupported provider: {options.Provider}"),
        };
    }

    /// <summary>
    /// The resilient named client for <paramref name="clientName"/>, or <see langword="null"/>
    /// when no <see cref="LlmTransportRegistration"/> asks for one.
    /// </summary>
    private static HttpClient? ResolveTransport(IServiceProvider sp, string clientName)
    {
        var registered = sp.GetServices<LlmTransportRegistration>()
            .Any(r => string.Equals(r.ClientName, clientName, StringComparison.Ordinal));
        return registered
            ? sp.GetRequiredService<IHttpClientFactory>().CreateClient(clientName)
            : null;
    }

    private static OllamaApiClient CreateOllamaClient(LlmClientOptions options, string model, HttpClient? transport)
    {
        if (transport is null)
        {
            return new OllamaApiClient(new Uri(options.Endpoint), model);
        }

        transport.BaseAddress = new Uri(options.Endpoint);
        return new OllamaApiClient(transport, model);
    }

    /// <summary>
    /// Builds an <see cref="OpenAIClient"/> for an Azure OpenAI resource's v1 endpoint.
    /// </summary>
    private static OpenAIClient CreateAzureOpenAIClient(
        IServiceProvider sp, LlmClientOptions options, HttpClient? transport)
    {
        var clientOptions = new OpenAIClientOptions { Endpoint = ToV1Endpoint(options.Endpoint) };
        if (transport is not null)
        {
            // One retry layer: the resilience pipeline on the named client owns retries,
            // timeouts and the circuit breaker, so the SDK's own retry policy is disabled.
            clientOptions.Transport = new HttpClientPipelineTransport(transport);
            clientOptions.RetryPolicy = new ClientRetryPolicy(maxRetries: 0);
        }

        if (options.UseEntraId)
        {
            var tokenProvider = sp.GetService<AuthenticationTokenProvider>()
                ?? throw new InvalidOperationException(
                    "SmartDocs:Llm:UseEntraId is true but no AuthenticationTokenProvider is registered. " +
                    "Register one, for example services.AddSingleton<AuthenticationTokenProvider>(new DefaultAzureCredential()).");
            // The AuthenticationPolicy constructor is the documented keyless path for the
            // v1 endpoint, but OpenAI 2.14 still marks it [Experimental("OPENAI001")].
#pragma warning disable OPENAI001
            return new OpenAIClient(new BearerTokenPolicy(tokenProvider, AzureOpenAITokenScope), clientOptions);
#pragma warning restore OPENAI001
        }

        var apiKey = options.ApiKey
            ?? throw new InvalidOperationException("SmartDocs:Llm:ApiKey is required when Provider is AzureOpenAI.");
        return new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
    }

    /// <summary>
    /// Maps a resource endpoint (<c>https://my-aoai.openai.azure.com/</c>) to its
    /// OpenAI-compatible v1 base address (<c>https://my-aoai.openai.azure.com/openai/v1/</c>).
    /// An endpoint that already ends in <c>/openai/v1</c> is kept as is.
    /// </summary>
    public static Uri ToV1Endpoint(string endpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        var trimmed = endpoint.TrimEnd('/');
        if (!trimmed.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase))
        {
            trimmed += "/openai/v1";
        }

        return new Uri(trimmed + "/");
    }
}
