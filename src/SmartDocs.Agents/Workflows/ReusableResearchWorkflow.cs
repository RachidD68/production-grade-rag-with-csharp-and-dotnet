using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Agents.Workflows;

/// <summary>
/// A sequential research workflow that is safe to reuse across requests: it holds the
/// agents (stateless across runs) and builds one <see cref="Workflow"/> per run.
/// </summary>
/// <remarks>
/// <para>
/// Each <see cref="RunAsync"/> builds its workflow with
/// <see cref="AgentWorkflowBuilder.BuildSequential(IEnumerable{AIAgent})"/>, runs it under
/// the caller's ambient <see cref="RetrievalContext"/>, and disposes the run
/// (<c>await using</c>), because <see cref="IResettableExecutor"/> resets shared executors
/// only after a run is disposed. Only per-run input flows in; no per-request state lives in
/// executor fields.
/// </para>
/// <para>
/// Why not cache one <see cref="Workflow"/>: the shared-instance test
/// (<c>TwoConcurrentRunsOnOneWorkflowInstance</c>) shows what one shared instance does under
/// two concurrent runs; the per-run build is the design that test justifies.
/// </para>
/// </remarks>
public sealed class ReusableResearchWorkflow
{
    private readonly IReadOnlyList<AIAgent> _agents;

    /// <summary>Create the workflow over <paramref name="agents"/>, run in order.</summary>
    public ReusableResearchWorkflow(IEnumerable<AIAgent> agents)
    {
        ArgumentNullException.ThrowIfNull(agents);
        _agents = [.. agents];
        if (_agents.Count == 0)
        {
            throw new ArgumentException("At least one agent is required.", nameof(agents));
        }
    }

    /// <summary>
    /// Runs <paramref name="question"/> through the agents under <paramref name="context"/> and
    /// returns the text of the last message the workflow outputs.
    /// </summary>
    public async Task<string> RunAsync(string question, RetrievalContext context, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentNullException.ThrowIfNull(context);

        using var scope = AmbientRetrievalContextAccessor.Begin(context);
        var workflow = AgentWorkflowBuilder.BuildSequential(_agents);
        return await RunOnceAsync(workflow, question, ct).ConfigureAwait(false);
    }

    /// <summary>Runs one question on <paramref name="workflow"/> and returns the last output message's text.</summary>
    internal static async Task<string> RunOnceAsync(Workflow workflow, string question, CancellationToken ct)
    {
        List<ChatMessage> input = [new(ChatRole.User, question)];
        await using var run = await InProcessExecution
            .RunStreamingAsync(workflow, input, cancellationToken: ct)
            .ConfigureAwait(false);
        await run.TrySendMessageAsync(new TurnToken(emitEvents: false)).ConfigureAwait(false);

        var answer = string.Empty;
        await foreach (var evt in run.WatchStreamAsync(ct).ConfigureAwait(false))
        {
            if (evt is WorkflowOutputEvent output && output.Is<List<ChatMessage>>(out var messages))
            {
                answer = messages.LastOrDefault(m => m.Role == ChatRole.Assistant)?.Text ?? answer;
            }
            else if (evt is WorkflowErrorEvent error)
            {
                throw new InvalidOperationException("The research workflow failed.", error.Data as Exception);
            }
        }
        return answer;
    }
}
