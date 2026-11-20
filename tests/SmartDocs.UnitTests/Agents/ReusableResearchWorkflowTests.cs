using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using SmartDocs.Agents.Workflows;
using SmartDocs.Core.Authorization;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// <see cref="ReusableResearchWorkflow"/> builds one workflow per run. These tests check
/// sequential and concurrent reuse of the class, and record what one SHARED workflow
/// instance does under two concurrent runs, the approach the class does not take.
/// </summary>
public sealed class ReusableResearchWorkflowTests
{
    [Fact]
    public async Task Sequential_runs_on_one_instance_do_not_share_questions()
    {
        var workflow = new ReusableResearchWorkflow(Agents());

        var alpha = await workflow.RunAsync("question alpha", AgentFixtures.Context(requestId: "req-alpha"));
        var beta = await workflow.RunAsync("question beta", AgentFixtures.Context(requestId: "req-beta"));

        Assert.Contains("question alpha", alpha, StringComparison.Ordinal);
        Assert.DoesNotContain("question beta", alpha, StringComparison.Ordinal);
        Assert.Contains("question beta", beta, StringComparison.Ordinal);
        Assert.DoesNotContain("question alpha", beta, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_runs_on_one_instance_do_not_leak_and_each_sees_its_own_context()
    {
        var seen = new System.Collections.Concurrent.ConcurrentBag<(string Question, string? RequestId)>();
        var workflow = new ReusableResearchWorkflow(Agents(seen));

        var runs = Enumerable.Range(0, 8)
            .Select(i => workflow.RunAsync($"question {i}", AgentFixtures.Context(requestId: $"req-{i}")))
            .ToArray();
        var answers = await Task.WhenAll(runs);

        for (var i = 0; i < answers.Length; i++)
        {
            Assert.Contains($"question {i}", answers[i], StringComparison.Ordinal);
            for (var j = 0; j < answers.Length; j++)
            {
                if (j != i)
                {
                    Assert.DoesNotContain($"question {j}", answers[i], StringComparison.Ordinal);
                }
            }
        }
        Assert.All(seen, s => Assert.Equal("req-" + s.Question["question ".Length..], s.RequestId));
        Assert.Null(new AmbientRetrievalContextAccessor().Current);
    }

    [Fact]
    public async Task TwoConcurrentRunsOnOneWorkflowInstance()
    {
        // The shared-instance approach, checked before it is promised. Every binding reports
        // SupportsConcurrentSharedExecution, yet a Workflow object is owned by one run until
        // that run is disposed: a second, overlapping run on the same instance throws. So the
        // per-run build of ReusableResearchWorkflow is final, and this test documents why.
        var workflow = AgentWorkflowBuilder.BuildSequential(Agents());
        Assert.All(workflow.ReflectExecutors().Values, binding => Assert.True(binding.SupportsConcurrentSharedExecution));

        List<ChatMessage> alpha = [new(ChatRole.User, "question alpha")];
        var runA = await InProcessExecution.RunStreamingAsync(workflow, alpha);
        // The exact exception type is the contract; its message text is not (it may change in a MAF bump).
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await InProcessExecution.RunStreamingAsync(workflow, new List<ChatMessage> { new(ChatRole.User, "question beta") }));
        await runA.DisposeAsync();

        // Once run A is disposed, the same instance can run again (sequential reuse).
        var beta = await RunOnceAsync(workflow, "question beta");
        Assert.Contains("question beta", beta, StringComparison.Ordinal);
        Assert.DoesNotContain("question alpha", beta, StringComparison.Ordinal);
    }

    private static async Task<string> RunOnceAsync(Workflow workflow, string question)
    {
        List<ChatMessage> input = [new(ChatRole.User, question)];
        await using var run = await InProcessExecution.RunStreamingAsync(workflow, input);
        await run.TrySendMessageAsync(new TurnToken(emitEvents: false));
        var answer = string.Empty;
        await foreach (var evt in run.WatchStreamAsync())
        {
            if (evt is WorkflowOutputEvent output && output.Is<List<ChatMessage>>(out var messages))
            {
                answer = messages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.Text ?? answer;
            }
        }
        return answer;
    }

    private static List<AIAgent> Agents(System.Collections.Concurrent.ConcurrentBag<(string, string?)>? seen = null) =>
    [
        Agent("researcher", seen),
        Agent("writer", seen),
    ];

    private static ChatClientAgent Agent(string role, System.Collections.Concurrent.ConcurrentBag<(string, string?)>? seen) =>
        new(new ScriptedToolCallingChatClient
        {
            Answer = messages =>
            {
                var question = messages.First(m => m.Role == ChatRole.User).Text;
                seen?.Add((question, new AmbientRetrievalContextAccessor().Current?.RequestId));
                return $"{role} notes on {question}";
            },
        }, name: role);
}
