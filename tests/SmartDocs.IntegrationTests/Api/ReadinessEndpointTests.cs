using System.Net;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Api.HealthChecks;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// <c>/health/ready</c> end to end (Ch 25): the App Service health probe targets it,
/// so it must answer 503 when a dependency the composed configuration requires is
/// missing or unreachable, and 200 when every required dependency answers, even
/// with optional ones absent (Degraded). The probe client is routed to a stub
/// handler: hosts listed as reachable answer, every other host fails to connect.
/// The dependency cases run the LocalReference composition (Ollama + Qdrant) in
/// Staging; OfflineDemo needs no network at all.
/// </summary>
public sealed class ReadinessEndpointTests : IDisposable
{
    private readonly CompositionFixture _files = new();

    public void Dispose() => _files.Dispose();

    private Dictionary<string, string?> LocalSettings() => _files.Local();

    private static ApiTestHost Host(
        string environment,
        Dictionary<string, string?> settings,
        params string[] reachableHosts) =>
        new(environment, settings, services =>
            services.AddHttpClient(SmartDocsHealthChecks.ProbeClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubProbeHandler(reachableHosts)),
            headerAuth: false);

    private static async Task<HttpStatusCode> ReadinessAsync(ApiTestHost host)
    {
        using var client = host.CreateClient();
        using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative));
        return response.StatusCode;
    }

    [Fact]
    public async Task Ready_is_200_when_the_required_dependencies_answer_and_optional_ones_are_absent()
    {
        // LLM + Qdrant (the selected backend) answer; Redis, Cosmos, Neo4j, App
        // Configuration and blob storage are not configured, so they are Degraded.
        using var host = Host("Staging", LocalSettings(), "llm.test", "qdrant.test");

        Assert.Equal(HttpStatusCode.OK, await ReadinessAsync(host));
    }

    [Fact]
    public async Task Ready_is_503_when_the_selected_vector_backend_is_unreachable()
    {
        using var host = Host("Staging", LocalSettings(), "llm.test");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await ReadinessAsync(host));
    }

    [Fact]
    public async Task Ready_is_503_when_the_llm_is_unreachable()
    {
        using var host = Host("Staging", LocalSettings(), "qdrant.test");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await ReadinessAsync(host));
    }

    [Fact]
    public async Task Ready_is_503_when_a_configured_redis_cannot_round_trip()
    {
        var settings = LocalSettings();
        // Nothing listens on port 9: the configured Redis is the composed cache, and its
        // round-trip fails (abortConnect=false keeps startup alive).
        settings["SmartDocs:Cache:Redis:Host"] = "127.0.0.1:9";
        using var host = Host("Staging", settings, "llm.test", "qdrant.test");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await ReadinessAsync(host));
    }

    [Fact]
    public async Task Ready_stays_200_when_an_optional_dependency_is_configured_but_unreachable()
    {
        var settings = LocalSettings();
        settings["SmartDocs:Audit:Cosmos:Endpoint"] = "https://cosmos.test/";
        settings["SmartDocs:AppConfig:Endpoint"] = "https://appcs.test/";
        settings["SmartDocs:Storage:BlobEndpoint"] = "https://blob.test/";
        settings["SmartDocs:Graph:Neo4j:Uri"] = "bolt://127.0.0.1:9";
        using var host = Host("Staging", settings, "llm.test", "qdrant.test");

        Assert.Equal(HttpStatusCode.OK, await ReadinessAsync(host));
    }

    [Fact]
    public async Task OfflineDemo_is_ready_with_no_network_at_all()
    {
        // The offline clients run in process and the demo store is in memory: nothing to probe.
        using var host = Host("Development", []);

        Assert.Equal(HttpStatusCode.OK, await ReadinessAsync(host));
    }

    /// <summary>Answers 200 for the listed hosts; any other host fails like a refused connection.</summary>
    private sealed class StubProbeHandler(IReadOnlyCollection<string> reachableHosts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            if (reachableHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            throw new HttpRequestException($"No route to {host} (test stub).");
        }
    }
}
