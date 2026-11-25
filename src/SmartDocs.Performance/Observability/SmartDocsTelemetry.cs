using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using SmartDocs.Generation.Observability;
using SmartDocs.Performance.Cost;

namespace SmartDocs.Performance.Observability;

/// <summary>
/// OpenTelemetry wiring for the SmartDocs performance instrumentation (Ch 21).
/// Registers the pipeline <see cref="PipelineActivitySource"/> trace source and
/// the <see cref="CostMeter"/> cost-counter and <see cref="CacheMetrics"/> cache-lookup
/// meters so the per-stage spans, the per-tenant cost metric and the cache
/// hit/miss/bypass counts flow to whatever exporter the host configures (the
/// Aspire dashboard, an OTLP collector, …).
/// </summary>
public static class SmartDocsTelemetry
{
    /// <summary>
    /// Register the SmartDocs activity source, cost meter and cache meter on the OpenTelemetry
    /// trace and metric pipelines. Call after <c>AddOpenTelemetry()</c> or use it
    /// as the single entry point — it adds <c>AddOpenTelemetry()</c> itself, so it
    /// is safe to call standalone.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddSmartDocsTelemetry(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOpenTelemetry()
            .WithTracing(tracing => tracing.AddSource(PipelineActivitySource.SourceName))
            .WithMetrics(metrics => metrics.AddMeter(
                CostMeter.MeterName, CacheMetrics.MeterName, AuditMetrics.MeterName, FaithfulnessMetrics.MeterName));

        return services;
    }

    /// <summary>
    /// Every meter the SmartDocs hosts emit: cost (<c>smartdocs.cost.usd</c>), cache lookups,
    /// audit-writer lag (<c>audit.writer.lag.seconds</c>) and online faithfulness
    /// (<c>rag.faithfulness.sample</c>, <c>rag.faithfulness.alerts</c>).
    /// </summary>
    public static IReadOnlyList<string> MeterNames { get; } =
        [CostMeter.MeterName, CacheMetrics.MeterName, AuditMetrics.MeterName, FaithfulnessMetrics.MeterName];

    /// <summary>
    /// <see cref="AddSmartDocsTelemetry(IServiceCollection)"/>, plus the OTLP exporter for traces
    /// and metrics when an endpoint is configured (<c>OTEL_EXPORTER_OTLP_ENDPOINT</c>, from the
    /// environment or configuration). Without one, the meters are registered and nothing is
    /// exported. There is no Azure Monitor exporter in this repository's pinned packages, so
    /// reaching Azure Monitor needs an OTLP collector (or an added exporter) in front of it.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>Whether an exporter was configured.</returns>
    public static bool AddSmartDocsTelemetryWithExport(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddSmartDocsTelemetry();
        if (string.IsNullOrWhiteSpace(configuration[OtlpEndpointKey]))
        {
            return false;
        }
        services.AddOpenTelemetry().UseOtlpExporter();
        return true;
    }

    /// <summary>The standard OTLP endpoint setting.</summary>
    public const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
}
