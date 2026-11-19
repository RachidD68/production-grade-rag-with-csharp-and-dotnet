using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using SmartDocs.Api.Composition;

namespace SmartDocs.Api.HealthChecks;

/// <summary>
/// Readiness probe for Azure AI Search (Ch 25): the selected vector index when <c>SmartDocs:Retrieval:Backend</c> is <c>azure-search</c>, at <c>SmartDocs:Retrieval:AzureSearch:Endpoint</c>.
/// An unauthenticated GET against the endpoint only confirms the service answers
/// (any answer below 500 counts, since the service accepts Entra ID tokens only).
/// Required, so <c>Unhealthy</c> when missing or unreachable, under the
/// <c>azure-search</c> backend; <c>Degraded</c> under any other.
/// </summary>
public sealed class AzureSearchHealthCheck : IHealthCheck
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DependencyEndpointOptions _options;

    /// <summary>Create the probe.</summary>
    /// <param name="httpClientFactory">Factory for the named short-timeout probe client.</param>
    /// <param name="options">The configured dependency endpoints.</param>
    public AzureSearchHealthCheck(IHttpClientFactory httpClientFactory, IOptions<DependencyEndpointOptions> options)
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
        var endpoint = _options.Retrieval.AzureSearch.Endpoint;

        return HttpProbe.ProbeAsync(
            _httpClientFactory.CreateClient(SmartDocsHealthChecks.ProbeClientName),
            endpoint,
            endpoint ?? string.Empty,
            "Azure AI Search",
            required: string.Equals(_options.Retrieval.Backend?.Trim(), RetrievalBackends.AzureSearch, StringComparison.Ordinal),
            ProbeAnswer.AnyAnswerBelow500,
            cancellationToken);
    }
}
