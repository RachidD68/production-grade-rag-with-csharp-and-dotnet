using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace SmartDocs.Api.HealthChecks;

/// <summary>
/// Readiness probe for Azure App Configuration (Ch 25): the store at <c>SmartDocs:AppConfig:Endpoint</c>.
/// An unauthenticated GET against the endpoint only confirms the service answers
/// (any answer below 500 counts). This host does not compose it, so the dependency
/// is optional: unconfigured or unreachable reads as <c>Degraded</c>.
/// </summary>
public sealed class AppConfigHealthCheck : IHealthCheck
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DependencyEndpointOptions _options;

    /// <summary>Create the probe.</summary>
    /// <param name="httpClientFactory">Factory for the named short-timeout probe client.</param>
    /// <param name="options">The configured dependency endpoints.</param>
    public AppConfigHealthCheck(IHttpClientFactory httpClientFactory, IOptions<DependencyEndpointOptions> options)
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
        var endpoint = _options.AppConfig.Endpoint;

        return HttpProbe.ProbeAsync(
            _httpClientFactory.CreateClient(SmartDocsHealthChecks.ProbeClientName),
            endpoint,
            endpoint ?? string.Empty,
            "Azure App Configuration",
            required: false,
            ProbeAnswer.AnyAnswerBelow500,
            cancellationToken);
    }
}
