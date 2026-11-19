using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using SmartDocs.Api;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// Boots SmartDocs.Api via <see cref="WebApplicationFactory{TEntryPoint}"/> and
/// exercises the Ch 25 liveness / readiness split end to end. No external service
/// answers, so liveness is healthy (200) and readiness, which needs the LLM, is a
/// 503: the platform keeps the instance running but routes no traffic to it.
/// <see cref="ReadinessEndpointTests"/> covers the 200 and the other 503 cases.
/// </summary>
public sealed class HealthEndpointMappingTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public HealthEndpointMappingTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Liveness_is_healthy_with_no_dependencies()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(new Uri("/health/live", UriKind.Relative));

        // The self check has no dependency, so liveness is 200 even offline.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Readiness_is_503_not_500_when_the_required_llm_is_down()
    {
        // Nothing listens on port 9. The LLM is required by every composition, so
        // readiness is Unhealthy -> 503; the optional probes (all unconfigured here)
        // degrade. The probes map the failure instead of throwing (which would be a 500).
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["SmartDocs:Llm:Endpoint"] = "http://127.0.0.1:9/",
        });
        using var client = host.CreateClient();

        var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Diagnostic_health_endpoint_still_reports_ok()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(new Uri("/health", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
