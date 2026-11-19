using Microsoft.Agents.AI;

namespace SmartDocs.Agents.Telemetry;

/// <summary>OpenTelemetry for SmartDocs agents, under one activity source name.</summary>
public static class SmartDocsAgentTelemetry
{
    /// <summary>The activity source name; register it with <c>TracerProviderBuilder.AddSource</c>.</summary>
    public const string SourceName = "SmartDocs.Agents";

    /// <summary>
    /// <c>builder.UseOpenTelemetry(SourceName, a =&gt; a.EnableSensitiveData = enableSensitiveData)</c>.
    /// With <paramref name="enableSensitiveData"/> off (the default) spans carry metadata such
    /// as token counts, never message content.
    /// </summary>
    /// <remarks>
    /// <c>UseOpenTelemetry</c> is not experimental. <c>OpenTelemetryAgent</c>'s constructor
    /// and <c>OpenTelemetryAgent.DefaultSourceName</c> are (MAAI001), so they are not used.
    /// </remarks>
    public static AIAgentBuilder UseSmartDocsTelemetry(this AIAgentBuilder builder, bool enableSensitiveData = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseOpenTelemetry(SourceName, agent => agent.EnableSensitiveData = enableSensitiveData);
    }
}
