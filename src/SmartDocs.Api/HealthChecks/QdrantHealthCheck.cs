using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace SmartDocs.Api.HealthChecks;

/// <summary>
/// Readiness probe for the Qdrant vector store (Ch 25). Hits Qdrant's
/// <c>/healthz</c> liveness endpoint on <c>SmartDocs:Retrieval:Qdrant:Host</c> and the
/// REST port <c>SmartDocs:Retrieval:Qdrant:HttpPort</c> (default 6333). Reports <c>Healthy</c> when it answers 200,
/// <c>Unhealthy</c> when the configured endpoint is unreachable or erroring, and
/// <c>Degraded</c> when no Qdrant endpoint is configured (the in-memory store is
/// in use) — so the probe is safe to run offline.
/// </summary>
public sealed class QdrantHealthCheck : IHealthCheck
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DependencyEndpointOptions _options;

    /// <summary>Create the probe.</summary>
    /// <param name="httpClientFactory">Factory for the named short-timeout probe client.</param>
    /// <param name="options">The configured dependency endpoints.</param>
    public QdrantHealthCheck(IHttpClientFactory httpClientFactory, IOptions<DependencyEndpointOptions> options)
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
        var qdrant = _options.Retrieval.Qdrant;
        var endpoint = string.IsNullOrWhiteSpace(qdrant.Host)
            ? null
            : new UriBuilder(qdrant.Https ? Uri.UriSchemeHttps : Uri.UriSchemeHttp, qdrant.Host.Trim(), qdrant.HttpPort).Uri.ToString();
        var probeUrl = endpoint is null ? string.Empty : new Uri(new Uri(endpoint), "healthz").ToString();

        return HttpProbe.ProbeAsync(
            _httpClientFactory.CreateClient(SmartDocsHealthChecks.ProbeClientName),
            endpoint,
            probeUrl,
            "Qdrant",
            treatUnauthorizedAsReachable: false,
            cancellationToken);
    }
}
