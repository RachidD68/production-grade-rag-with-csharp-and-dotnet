using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Configuration;

namespace SmartDocs.Api.HealthChecks;

/// <summary>
/// Readiness probe for the LLM endpoint the chat and embedding clients use (Ch 25):
/// <c>SmartDocs:Llm:Endpoint</c>, the same value <see cref="LlmClientOptions"/> binds
/// (the <c>SmartDocs__Llm__Endpoint</c> app setting in Azure). It issues an
/// unauthenticated GET against the endpoint purely to confirm the service answers:
/// an Azure OpenAI 401/403 counts as reachable ("up, just wants a key"), and a local
/// Ollama answers 200 on its root. The probe never needs a credential.
/// </summary>
public sealed class LlmHealthCheck : IHealthCheck
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly LlmClientOptions _options;

    /// <summary>Create the probe.</summary>
    /// <param name="httpClientFactory">Factory for the named short-timeout probe client.</param>
    /// <param name="options">The bound LLM client settings.</param>
    public LlmHealthCheck(IHttpClientFactory httpClientFactory, IOptions<LlmClientOptions> options)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(options);
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
    }

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        // Probed for Azure OpenAI only; any other provider reads as not configured.
        var endpoint = _options.Provider == LlmProvider.AzureOpenAI ? _options.Endpoint : null;

        return HttpProbe.ProbeAsync(
            _httpClientFactory.CreateClient(SmartDocsHealthChecks.ProbeClientName),
            endpoint,
            endpoint ?? string.Empty,
            $"LLM ({_options.Provider})",
            treatUnauthorizedAsReachable: true,
            cancellationToken);
    }
}
