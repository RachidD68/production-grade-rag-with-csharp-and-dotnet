using System.Diagnostics.Metrics;

namespace SmartDocs.Generation.Observability;

/// <summary>
/// The audit writer's lag, on the <c>SmartDocs.Audit</c> meter: <c>audit.writer.lag.seconds</c>
/// is the time from an audit row's <c>TimestampUtc</c> to the moment its sink finished
/// writing it. The audit-log-lag runbook reads it; a host exports it by adding the meter
/// (<c>SmartDocsTelemetry.AddSmartDocsTelemetry</c> does).
/// </summary>
public static class AuditMetrics
{
    /// <summary>The meter name.</summary>
    public const string MeterName = "SmartDocs.Audit";

    /// <summary>The histogram name.</summary>
    public const string WriterLagName = "audit.writer.lag.seconds";

    private static readonly Meter Meter = new(MeterName);

    /// <summary>Seconds from an audit row's timestamp to the end of its write.</summary>
    public static Histogram<double> WriterLag { get; } = Meter.CreateHistogram<double>(
        WriterLagName, unit: "s", description: "Time from an audit row's timestamp to the end of its write.");
}

/// <summary>
/// Online answer quality, on the <c>SmartDocs.Quality</c> meter: <c>rag.faithfulness.sample</c>
/// records each faithfulness score the production sampler's judge gives a sampled answer
/// (0 to 1), and <c>rag.faithfulness.alerts</c> counts the times the rolling average fell
/// below the threshold. The faithfulness-degraded runbook reads them.
/// </summary>
public static class FaithfulnessMetrics
{
    /// <summary>The meter name.</summary>
    public const string MeterName = "SmartDocs.Quality";

    /// <summary>The sample histogram name.</summary>
    public const string SampleName = "rag.faithfulness.sample";

    /// <summary>The alert counter name.</summary>
    public const string AlertsName = "rag.faithfulness.alerts";

    private static readonly Meter Meter = new(MeterName);

    /// <summary>One judged faithfulness score per sampled production answer.</summary>
    public static Histogram<double> Sample { get; } = Meter.CreateHistogram<double>(
        SampleName, unit: "1", description: "Faithfulness score of a sampled production answer (0 to 1).");

    /// <summary>Rolling-average threshold crossings.</summary>
    public static Counter<long> Alerts { get; } = Meter.CreateCounter<long>(
        AlertsName, description: "Times the rolling faithfulness average fell below the threshold.");
}
