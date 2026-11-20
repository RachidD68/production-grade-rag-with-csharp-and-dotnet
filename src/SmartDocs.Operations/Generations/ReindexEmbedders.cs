using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAI;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.DependencyInjection;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Ingestion.Embeddings;

namespace SmartDocs.Operations.Generations;

/// <summary>
/// Reference: the embedder of a <c>build</c>, selected by <see cref="ReindexHostOptions.Embedder"/>.
/// Ollama and Azure OpenAI go through the same factory as the API
/// (<see cref="ServiceCollectionExtensions.AddSmartDocsCore"/>), so a generation is
/// embedded by the client the API will query it with. The offline kind is the
/// deterministic <see cref="HashingEmbeddingGenerator"/> (<c>bag-of-words-256/256</c>).
/// </summary>
/// <remarks>
/// <para>
/// The model and dimensions default to the generation spec's, and
/// <see cref="ReindexCommands"/> refuses a build whose embedder does not match the spec,
/// so <c>--model</c> and <c>--dimensions</c> only matter to name an Azure OpenAI
/// deployment whose name differs from the model id (which is then refused) or to catch a
/// typo. <c>--dimensions</c> declares the model's native width: the tool never asks a
/// model to shorten its vectors, because the API's query embedder does not either.
/// </para>
/// <para>
/// Keys are read from the environment, never from the command line:
/// <see cref="OpenAIKeyVariable"/> and <see cref="AzureOpenAIKeyVariable"/>; a variable that is
/// set but empty or blank counts as unset. Without an Azure key, a token provider (for example <c>DefaultAzureCredential</c>) is used when the
/// host supplies one.
/// </para>
/// </remarks>
public static class ReindexEmbedders
{
    /// <summary>The deterministic offline embedder (the default).</summary>
    public const string Offline = "offline";

    /// <summary>A local Ollama server.</summary>
    public const string Ollama = "ollama";

    /// <summary>The OpenAI API (or an OpenAI-compatible endpoint).</summary>
    public const string OpenAI = "openai";

    /// <summary>An Azure OpenAI resource, on its <c>/openai/v1/</c> endpoint.</summary>
    public const string AzureOpenAI = "azure-openai";

    /// <summary>The environment variable that holds the OpenAI API key.</summary>
    public const string OpenAIKeyVariable = "OPENAI_API_KEY";

    /// <summary>The environment variable that holds the Azure OpenAI API key.</summary>
    public const string AzureOpenAIKeyVariable = "AZURE_OPENAI_API_KEY";

    /// <summary>The environment variable read for the Azure OpenAI endpoint when <c>--endpoint</c> is not given.</summary>
    public const string AzureOpenAIEndpointVariable = "AZURE_OPENAI_ENDPOINT";

    /// <summary>The Ollama endpoint when <c>--endpoint</c> is not given.</summary>
    public const string DefaultOllamaEndpoint = "http://localhost:11434";

    /// <summary>Every embedder kind.</summary>
    public static readonly IReadOnlyList<string> Kinds = [Offline, Ollama, OpenAI, AzureOpenAI];

    /// <summary>The embedder of each generation a build runs over.</summary>
    /// <param name="host">The host options.</param>
    /// <param name="environment">Reads an environment variable (the keys, the Azure endpoint).</param>
    /// <param name="azureCredential">The Entra ID token provider for Azure OpenAI without a key.</param>
    public static Func<IndexGeneration, IEmbeddingService> For(
        ReindexHostOptions host, Func<string, string?> environment, AuthenticationTokenProvider? azureCredential = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(environment);
        return generation =>
        {
            ArgumentNullException.ThrowIfNull(generation);
            if (host.Embedder == Offline)
            {
                return new EmbeddingService(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId,
                    HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);
            }
            var model = host.Model ?? generation.Spec.Embedding.ModelId;
            var dimensions = host.Dimensions ?? generation.Spec.Embedding.Dimensions;
            return new EmbeddingService(CreateGenerator(host, model, environment, azureCredential), model, dimensions,
                NullLogger<EmbeddingService>.Instance);
        };
    }

    /// <summary>The provider client of <paramref name="host"/>'s embedder kind for <paramref name="model"/>.</summary>
    /// <param name="host">The host options.</param>
    /// <param name="model">The model id (an Azure OpenAI deployment name).</param>
    /// <param name="environment">Reads an environment variable (the keys, the Azure endpoint).</param>
    /// <param name="azureCredential">The Entra ID token provider for Azure OpenAI without a key.</param>
    /// <exception cref="InvalidOperationException">The kind is unknown, or a key or endpoint it needs is missing.</exception>
    public static IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(
        ReindexHostOptions host, string model, Func<string, string?> environment, AuthenticationTokenProvider? azureCredential = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(environment);
        switch (host.Embedder)
        {
            case Offline:
                return new HashingEmbeddingGenerator();

            case Ollama:
                return FromCoreFactory(new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Provider"] = "Ollama",
                    ["Endpoint"] = host.Endpoint ?? DefaultOllamaEndpoint,
                    ["EmbeddingModel"] = model,
                }, credential: null);

            case OpenAI:
                var openAIKey = KeyOf(environment, OpenAIKeyVariable)
                    ?? throw new InvalidOperationException($"--embedder openai needs the API key in the environment variable {OpenAIKeyVariable}.");
                var options = new OpenAIClientOptions();
                if (host.Endpoint is { } openAIEndpoint)
                {
                    options.Endpoint = new Uri(openAIEndpoint);
                }
                return new OpenAIClient(new ApiKeyCredential(openAIKey), options).GetEmbeddingClient(model).AsIEmbeddingGenerator();

            case AzureOpenAI:
                var endpoint = host.Endpoint ?? environment(AzureOpenAIEndpointVariable)
                    ?? throw new InvalidOperationException($"--embedder azure-openai needs --endpoint <resource url> (or {AzureOpenAIEndpointVariable}).");
                var azureKey = KeyOf(environment, AzureOpenAIKeyVariable);
                if (azureKey is null && azureCredential is null)
                {
                    throw new InvalidOperationException(
                        $"--embedder azure-openai needs the API key in the environment variable {AzureOpenAIKeyVariable}, or an Entra ID credential.");
                }
                return FromCoreFactory(new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Provider"] = "AzureOpenAI",
                    ["Endpoint"] = endpoint,
                    ["EmbeddingModel"] = model,
                    ["ApiKey"] = azureKey,
                    ["UseEntraId"] = azureKey is null ? "true" : "false",
                }, azureKey is null ? azureCredential : null);

            default:
                throw new InvalidOperationException($"Unknown embedder '{host.Embedder}': use one of {string.Join(", ", Kinds)}.");
        }
    }

    /// <summary>
    /// The key in <paramref name="variable"/>, or <see langword="null"/> when it is unset, empty
    /// or blank: a blank key is no key, so it neither reaches the SDK nor disables Entra ID.
    /// </summary>
    private static string? KeyOf(Func<string, string?> environment, string variable) =>
        environment(variable) is { } key && !string.IsNullOrWhiteSpace(key) ? key : null;

    /// <summary>The embedding generator <see cref="ServiceCollectionExtensions.AddSmartDocsCore"/> builds for these settings.</summary>
    private static ProviderOwnedGenerator FromCoreFactory(
        Dictionary<string, string?> llm, AuthenticationTokenProvider? credential)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(llm.Select(p => new KeyValuePair<string, string?>("SmartDocs:Llm:" + p.Key, p.Value)))
            .Build();
        var services = new ServiceCollection().AddSmartDocsCore(configuration);
        if (credential is not null)
        {
            services.AddSingleton(credential);
        }
        var provider = services.BuildServiceProvider();
        return new ProviderOwnedGenerator(provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(), provider);
    }

    /// <summary>The generator a private container built; disposing it disposes the container.</summary>
    private sealed class ProviderOwnedGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, ServiceProvider owner)
        : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                owner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
