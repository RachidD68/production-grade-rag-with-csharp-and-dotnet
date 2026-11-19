using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using SmartDocs.Api.Composition;

namespace SmartDocs.Api.HealthChecks;

/// <summary>
/// Readiness probe for the Qdrant vector store (Ch 25). Hits Qdrant's
/// <c>/healthz</c> liveness endpoint on <c>SmartDocs:Retrieval:Qdrant:Host</c> and the
/// REST port <c>SmartDocs:Retrieval:Qdrant:HttpPort</c> (default 6333). Reports <c>Healthy</c>
/// when it answers 200. When <c>SmartDocs:Retrieval:Backend</c> is <c>qdrant</c> the store is
/// required, so a missing host or a failed probe is <c>Unhealthy</c> (503); under any
/// other backend Qdrant is optional and those cases are <c>Degraded</c>.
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
            required: string.Equals(_options.Retrieval.Backend?.Trim(), RetrievalBackends.Qdrant, StringComparison.Ordinal),
            ProbeAnswer.SuccessOnly,
            cancellationToken);
    }
}
