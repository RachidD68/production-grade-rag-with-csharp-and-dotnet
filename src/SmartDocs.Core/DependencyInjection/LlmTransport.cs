namespace SmartDocs.Core.DependencyInjection;

/// <summary>
/// Marks a named <see cref="System.Net.Http.HttpClient"/> as the resilient transport
/// for one of the provider clients <see cref="ServiceCollectionExtensions.AddSmartDocsCore"/>
/// builds. A helper that attaches a resilience pipeline to a named client (for example
/// <c>SmartDocs.Performance.ResilienceWiring.AddResilientLlmHttpClient</c>) registers
/// one of these; <c>AddSmartDocsCore</c> then sends that provider's traffic through the
/// client and turns the provider SDK's own retries off, so there is exactly one retry
/// layer. Without a registration the SDKs keep their default transport and retries.
/// </summary>
/// <param name="ClientName">
/// The named client: <see cref="ChatClientName"/> for chat completions,
/// <see cref="EmbeddingClientName"/> for embeddings.
/// </param>
public sealed record LlmTransportRegistration(string ClientName)
{
    /// <summary>The named HttpClient used for chat completions.</summary>
    public const string ChatClientName = "llm";

    /// <summary>The named HttpClient used for embedding calls.</summary>
    public const string EmbeddingClientName = "embeddings";
}
