using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace SmartDocs.Api.HealthChecks;

/// <summary>
/// DI wiring for the SmartDocs health checks (Ch 25). Splits the two probe
/// classes Kubernetes / Azure Container Apps expect:
/// <list type="bullet">
///   <item><description>
///     a <c>self</c> liveness check tagged <c>live</c> — "the process is up and the
///     event loop is turning" — which must NOT depend on any external service, or a
///     dependency outage would get the pod killed and restarted pointlessly;
///   </description></item>
///   <item><description>
///     the dependency readiness checks tagged <c>ready</c> — "can this instance
///     actually serve traffic right now" — which the load balancer / ingress uses
///     to decide whether to route to the pod.
///   </description></item>
/// </list>
/// The Ch 25 Bicep points the App Service health probe at <c>/health/ready</c>; the two
/// endpoints are mapped in <c>Program.cs</c> by tag predicate.
/// <para>
/// Readiness follows the composed configuration. A dependency the host needs to serve
/// traffic is <em>required</em>: the LLM (always), the vector backend that
/// <c>SmartDocs:Retrieval:Backend</c> selects (<c>qdrant</c> or <c>azure-search</c>) and
/// Redis when <c>SmartDocs:Cache:Redis:Host</c> composes it. A required dependency that
/// is unconfigured or unreachable is <c>Unhealthy</c>, so <c>/health/ready</c> answers
/// 503. Every other probe (the unselected backend, Cosmos, Neo4j, App Configuration,
/// blob storage, an unconfigured Redis) is <em>optional</em> and reports
/// <c>Degraded</c>, which still answers 200.
/// </para>
/// </summary>
public static class SmartDocsHealthChecks
{
    /// <summary>The tag marking the liveness check(s).</summary>
    public const string LiveTag = "live";

    /// <summary>The tag marking the readiness (dependency) checks.</summary>
    public const string ReadyTag = "ready";

    /// <summary>The name of the short-timeout <see cref="HttpClient"/> the HTTP probes use.</summary>
    public const string ProbeClientName = "health-probe";

    // A deliberately short probe timeout: a readiness check must answer fast, and a
    // slow dependency should read as "not ready", not hang the probe.
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Register the dependency endpoint options, the probe <see cref="HttpClient"/>,
    /// and the live + ready health checks.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="configuration">Application configuration (binds <see cref="DependencyEndpointOptions"/>).</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddSmartDocsHealthChecks(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<DependencyEndpointOptions>()
            .Bind(configuration.GetSection(DependencyEndpointOptions.SectionName));

        // One short-timeout client shared by the HTTP probes.
        services.AddHttpClient(ProbeClientName, client => client.Timeout = ProbeTimeout);

        services.AddHealthChecks()
            // Liveness: a trivial always-healthy self check. No dependency touched.
            .AddCheck("self", () => HealthCheckResult.Healthy("Process is live."), tags: [LiveTag])
            // Readiness: Unhealthy for a required dependency that is missing or down,
            // Degraded for an optional one; no probe throws. The HTTP probes pull the
            // named short-timeout client from the factory; Redis uses the app's
            // IDistributedCache, capped at the probe timeout. The always-optional checks
            // also report Degraded if they ever throw.
            .AddCheck<LlmHealthCheck>("llm", tags: [ReadyTag])
            .AddCheck<QdrantHealthCheck>("qdrant", tags: [ReadyTag])
            .AddCheck<AzureSearchHealthCheck>("azure-search", tags: [ReadyTag])
            .AddCheck<RedisHealthCheck>("redis", tags: [ReadyTag])
            .AddCheck<CosmosHealthCheck>("cosmos", failureStatus: HealthStatus.Degraded, tags: [ReadyTag])
            .AddCheck<Neo4jHealthCheck>("neo4j", failureStatus: HealthStatus.Degraded, tags: [ReadyTag])
            .AddCheck<AppConfigHealthCheck>("app-config", failureStatus: HealthStatus.Degraded, tags: [ReadyTag])
            .AddCheck<BlobStorageHealthCheck>("blob-storage", failureStatus: HealthStatus.Degraded, tags: [ReadyTag]);

        return services;
    }
}
