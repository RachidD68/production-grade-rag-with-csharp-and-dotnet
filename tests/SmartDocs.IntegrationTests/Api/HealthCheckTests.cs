using System.Net;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using SmartDocs.Api.HealthChecks;
using SmartDocs.Core.Configuration;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// Offline tests for the Ch 25 readiness probes. No dependency is reachable here.
/// A dependency the composed configuration requires (the LLM, the selected vector
/// backend, a configured Redis) must report <see cref="HealthStatus.Unhealthy"/>
/// when it is missing or unreachable; an optional one reports
/// <see cref="HealthStatus.Degraded"/>. No probe throws.
/// </summary>
public sealed class HealthCheckTests
{
    private static readonly HealthCheckContext Context = new();

    private static IHttpClientFactory HttpClientFactory()
    {
        var services = new ServiceCollection();
        services.AddHttpClient(SmartDocsHealthChecks.ProbeClientName);
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
    }

    private static IOptions<DependencyEndpointOptions> Options(DependencyEndpointOptions opts) =>
        Microsoft.Extensions.Options.Options.Create(opts);

    private static MemoryDistributedCache MemoryCache() =>
        new(Microsoft.Extensions.Options.Options.Create(new MemoryDistributedCacheOptions()));

    [Fact]
    public async Task Qdrant_unconfigured_endpoint_degrades()
    {
        var check = new QdrantHealthCheck(HttpClientFactory(), Options(new DependencyEndpointOptions()));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Theory]
    [InlineData(LlmProvider.Ollama)]
    [InlineData(LlmProvider.AzureOpenAI)]
    public async Task Llm_unreachable_endpoint_is_unhealthy_for_every_provider(LlmProvider provider)
    {
        // Every composition calls the LLM, so it is a required dependency.
        var check = new LlmHealthCheck(
            HttpClientFactory(),
            Microsoft.Extensions.Options.Options.Create(new LlmClientOptions { Provider = provider, Endpoint = "http://127.0.0.1:9/" }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task Llm_blank_endpoint_is_unhealthy()
    {
        var check = new LlmHealthCheck(
            HttpClientFactory(),
            Microsoft.Extensions.Options.Options.Create(new LlmClientOptions { Endpoint = " " }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task Cosmos_unconfigured_endpoint_degrades()
    {
        var check = new CosmosHealthCheck(HttpClientFactory(), Options(new DependencyEndpointOptions()));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task Redis_unconfigured_connection_degrades()
    {
        var check = new RedisHealthCheck(MemoryCache(), Options(new DependencyEndpointOptions()));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task Redis_configured_connection_round_trips_the_cache()
    {
        // SmartDocs:Cache:Redis:Host is set so the probe runs the real round-trip; the
        // in-memory distributed cache stands in for Redis here and the set/get
        // succeeds, so the probe reports Healthy.
        var check = new RedisHealthCheck(
            MemoryCache(),
            Options(new DependencyEndpointOptions { Cache = new() { Redis = new() { Host = "localhost:6379" } } }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Qdrant_unreachable_endpoint_is_unhealthy_when_it_is_the_backend()
    {
        // A configured but dead endpoint the composition requires: the probe maps the
        // connection failure to Unhealthy rather than throwing. Port 9 (discard) refuses fast.
        var check = new QdrantHealthCheck(
            HttpClientFactory(),
            Options(new DependencyEndpointOptions
            {
                Retrieval = new() { Backend = "qdrant", Qdrant = new() { Host = "127.0.0.1", HttpPort = 9 } },
            }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task Qdrant_unconfigured_host_is_unhealthy_when_it_is_the_backend()
    {
        var check = new QdrantHealthCheck(
            HttpClientFactory(),
            Options(new DependencyEndpointOptions { Retrieval = new() { Backend = "qdrant" } }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task Qdrant_unreachable_endpoint_degrades_when_another_backend_serves()
    {
        var check = new QdrantHealthCheck(
            HttpClientFactory(),
            Options(new DependencyEndpointOptions
            {
                Retrieval = new() { Backend = "azure-search", Qdrant = new() { Host = "127.0.0.1", HttpPort = 9 } },
            }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task Azure_search_unconfigured_endpoint_is_unhealthy_when_it_is_the_backend()
    {
        var check = new AzureSearchHealthCheck(
            HttpClientFactory(),
            Options(new DependencyEndpointOptions { Retrieval = new() { Backend = "azure-search" } }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task Azure_search_unconfigured_endpoint_degrades_when_another_backend_serves()
    {
        var check = new AzureSearchHealthCheck(
            HttpClientFactory(),
            Options(new DependencyEndpointOptions { Retrieval = new() { Backend = "in-memory-demo" } }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task Cosmos_unreachable_endpoint_degrades_because_this_host_does_not_compose_it()
    {
        var check = new CosmosHealthCheck(
            HttpClientFactory(),
            Options(new DependencyEndpointOptions { Audit = new() { Cosmos = new() { Endpoint = "http://127.0.0.1:9/" } } }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bolt://127.0.0.1:9")]
    public async Task Neo4j_unconfigured_or_unreachable_degrades_because_no_graph_retriever_is_composed(string? uri)
    {
        var check = new Neo4jHealthCheck(
            Options(new DependencyEndpointOptions { Graph = new() { Neo4j = new() { Uri = uri } } }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://127.0.0.1:9/")]
    public async Task App_configuration_and_blob_storage_unconfigured_or_unreachable_degrade(string? endpoint)
    {
        var options = Options(new DependencyEndpointOptions
        {
            AppConfig = new() { Endpoint = endpoint },
            Storage = new() { BlobEndpoint = endpoint },
        });

        var appConfig = await new AppConfigHealthCheck(HttpClientFactory(), options).CheckHealthAsync(Context);
        var blob = await new BlobStorageHealthCheck(HttpClientFactory(), options).CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, appConfig.Status);
        Assert.Equal(HealthStatus.Degraded, blob.Status);
    }

    [Fact]
    public async Task Redis_failing_round_trip_is_unhealthy_when_redis_is_configured()
    {
        // A configured Redis is the composed cache, so a failure must fail readiness.
        var check = new RedisHealthCheck(
            new ThrowingCache(),
            Options(new DependencyEndpointOptions { Cache = new() { Redis = new() { Host = "localhost:6379" } } }));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    private sealed class ThrowingCache : IDistributedCache
    {
        public byte[]? Get(string key) => throw new InvalidOperationException("down");

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => throw new InvalidOperationException("down");

        public void Refresh(string key) => throw new InvalidOperationException("down");

        public Task RefreshAsync(string key, CancellationToken token = default) => throw new InvalidOperationException("down");

        public void Remove(string key) => throw new InvalidOperationException("down");

        public Task RemoveAsync(string key, CancellationToken token = default) => throw new InvalidOperationException("down");

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw new InvalidOperationException("down");

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
            throw new InvalidOperationException("down");
    }
}
