using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Agents.AI;
using SmartDocs.Agents.Telemetry;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// <see cref="SmartDocsAgentTelemetry"/>: one run emits activities from
/// <see cref="SmartDocsAgentTelemetry.SourceName"/>, with no message content unless
/// sensitive data is enabled. Span names are not asserted (they are captured from a live trace).
/// </summary>
[Collection(AgentTelemetrySerial.Name)]
public sealed class AgentTelemetryTests
{
    private const string Question = "what-is-the-secret-question-zebra";

    [Fact]
    public async Task One_run_emits_an_activity_without_message_content()
    {
        var activities = await RunAsync(enableSensitiveData: false);

        Assert.NotEmpty(activities);
        Assert.All(activities, a => Assert.Equal(SmartDocsAgentTelemetry.SourceName, a.Source.Name));
        Assert.DoesNotContain(activities, a => Mentions(a, Question));
    }

    [Fact]
    public async Task Sensitive_data_on_includes_message_content()
    {
        // Control for the test above: the content check can see content when it is there.
        var activities = await RunAsync(enableSensitiveData: true);

        Assert.Contains(activities, a => Mentions(a, Question));
    }

    private static async Task<List<Activity>> RunAsync(bool enableSensitiveData)
    {
        var captured = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SmartDocsAgentTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        var agent = new ChatClientAgent(new ScriptedToolCallingChatClient { Answer = _ => "an answer" }, name: "telemetry-test")
            .AsBuilder()
            .UseSmartDocsTelemetry(enableSensitiveData)
            .Build();
        await agent.RunAsync(Question);

        return [.. captured];
    }

    private static bool Mentions(Activity activity, string text) =>
        activity.TagObjects.Any(t => t.Value?.ToString()?.Contains(text, StringComparison.Ordinal) == true) ||
        activity.Events.Any(e => e.Tags.Any(t => t.Value?.ToString()?.Contains(text, StringComparison.Ordinal) == true));
}

/// <summary>Runs the telemetry tests one at a time: activity listeners are process-wide.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AgentTelemetrySerial
{
    public const string Name = "agent-telemetry";
}
