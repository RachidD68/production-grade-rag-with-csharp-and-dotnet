using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using SmartDocs.Agents;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Agents.Telemetry;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;

namespace RagInDotNet.Samples.Ch19_MultiAgentOrchestration;

/// <summary>
/// Builds and runs the Chapter-19 multi-agent research graph with MAF Workflows:
/// Researcher → Analyst → FactChecker → Writer, wired as a typed graph of
/// agents-as-executors. The four agents reuse the same specialist instructions as
/// <c>SmartDocs.Agents.MultiAgentWorkflow</c>; here the framework owns the topology
/// (an explicit graph) rather than an LLM manager.
/// </summary>
public static class Orchestration
{
    /// <summary>The ordered pipeline steps, with the friendly event phrase each emits.</summary>
    public static readonly IReadOnlyList<(string AgentName, string StepEvent)> Steps =
    [
        ("researcher", "researcher.searching"),
        ("analyst", "analyst.extracting"),
        ("fact-checker", "fact-checker.verifying"),
        ("writer", "writer.composing"),
    ];

    /// <summary>
    /// Creates the four specialist agents, reusing the specialist instructions from
    /// <c>SmartDocs.Agents.MultiAgentWorkflow</c>. Each agent's instructions begin
    /// with a <c>ROLE:</c> marker so the offline scripted chat client can route
    /// deterministically.
    /// </summary>
    /// <remarks>
    /// The researcher holds the <see cref="SmartDocsAgentTools.VectorSearch"/> tool over
    /// <paramref name="retriever"/> and runs behind
    /// <see cref="RetrievalToolGuardExtensions.UseRetrievalToolGuard"/>: a search runs only
    /// under the caller's <see cref="RetrievalContext"/>, and each one is audited through
    /// <paramref name="audit"/>. Every agent reports to OpenTelemetry under
    /// <see cref="SmartDocsAgentTelemetry.SourceName"/>, without message content.
    /// </remarks>
    public static IReadOnlyList<AIAgent> BuildAgents(
        IChatClient chat,
        IRetriever retriever,
        Func<AgentToolAuditRecord, CancellationToken, ValueTask>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(retriever);

        var researcher = new ChatClientAgent(chat,
            name: "researcher",
            description: "Finds relevant source material.",
            instructions:
                "ROLE:researcher You retrieve evidence from the SmartDocs knowledge base with the " +
                $"{SmartDocsAgentTools.VectorSearch} tool and output a bullet list of source quotes with [Source N] markers.",
            tools: [VectorSearchTool(retriever)])
            .AsBuilder()
            .UseRetrievalToolGuard(audit)
            .UseSmartDocsTelemetry()
            .Build();

        var analyst = Traced(new ChatClientAgent(chat,
            name: "analyst",
            description: "Synthesizes findings into a draft answer.",
            instructions:
                "ROLE:analyst Given the Researcher's quotes, write a draft answer with " +
                "[Source N] inline citations."));

        var factChecker = Traced(new ChatClientAgent(chat,
            name: "fact-checker",
            description: "Validates each claim against the sources.",
            instructions:
                "ROLE:fact-checker For each sentence in the draft, reply SUPPORTED, " +
                "PARTIALLY_SUPPORTED, or NOT_SUPPORTED with a one-line justification."));

        var writer = Traced(new ChatClientAgent(chat,
            name: "writer",
            description: "Polishes the final answer.",
            instructions:
                "ROLE:writer Polish the draft into a concise, well-formatted final answer. " +
                "Preserve all [Source N] citations."));

        return [researcher, analyst, factChecker, writer];
    }

    /// <summary>
    /// The <see cref="SmartDocsAgentTools.VectorSearch"/> tool: it returns only
    /// <c>[Source N] {text}</c> lines, so no tenant id or access group reaches the prompt.
    /// It runs inside the guard's ambient scope, so the retriever's authorized store
    /// reads the caller's context.
    /// </summary>
    public static AIFunction VectorSearchTool(IRetriever retriever)
    {
        ArgumentNullException.ThrowIfNull(retriever);
        return AIFunctionFactory.Create(
            async (string query, int topK) =>
            {
                var hits = await retriever.RetrieveAsync(query, Math.Clamp(topK, 1, 10)).ConfigureAwait(false);
                return string.Join("\n", hits.Select((h, i) => $"[Source {i + 1}] {h.Chunk.Text}"));
            },
            name: SmartDocsAgentTools.VectorSearch,
            description: "Dense vector search over the SmartDocs knowledge base.");
    }

    private static AIAgent Traced(AIAgent agent) => agent.AsBuilder().UseSmartDocsTelemetry().Build();

    /// <summary>
    /// Wires the four agents into a fixed Researcher → Analyst → FactChecker → Writer
    /// graph. Each agent becomes an executor via
    /// <c>AIAgent.BindAsExecutor(emitEvents: true)</c>; edges are typed references to
    /// those bindings (no string ids). The Writer's output is the workflow's output.
    /// </summary>
    public static Workflow BuildWorkflow(IReadOnlyList<AIAgent> agents)
    {
        ArgumentNullException.ThrowIfNull(agents);
        if (agents.Count != 4)
        {
            throw new ArgumentException("Expected exactly four agents (researcher, analyst, fact-checker, writer).", nameof(agents));
        }

        var researcher = agents[0].BindAsExecutor(emitEvents: true);
        var analyst = agents[1].BindAsExecutor(emitEvents: true);
        var factChecker = agents[2].BindAsExecutor(emitEvents: true);
        var writer = agents[3].BindAsExecutor(emitEvents: true);

        var builder = new WorkflowBuilder(researcher);
        builder.AddEdge(researcher, analyst);
        builder.AddEdge(analyst, factChecker);
        builder.AddEdge(factChecker, writer);
        builder.WithOutputFrom(writer);

        return builder.Build();
    }

    /// <summary>
    /// Runs <paramref name="question"/> through the graph end-to-end under
    /// <paramref name="context"/>, streaming the per-agent step events
    /// (<c>researcher.searching</c>, <c>analyst.extracting</c>,
    /// <c>fact-checker.verifying</c>, <c>writer.composing</c>) to
    /// <paramref name="onStep"/>. Returns the Writer's final answer.
    /// </summary>
    /// <remarks>
    /// The ambient scope is begun before the run starts, so it flows into every executor.
    /// With a <see langword="null"/> context the researcher's search is refused by the
    /// guard and the answer cites nothing (deny by default).
    /// </remarks>
    public static async Task<string> RunAsync(
        Workflow workflow,
        string question,
        RetrievalContext? context,
        Action<string, string>? onStep = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentException.ThrowIfNullOrWhiteSpace(question);

        using var scope = context is null ? null : AmbientRetrievalContextAccessor.Begin(context);

        var messages = new List<ChatMessage> { new(ChatRole.User, question) };

        await using var run = await InProcessExecution
            .RunStreamingAsync(workflow, messages, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        // Drive the turn: agents-as-executors invoke their agent on receipt of a
        // TurnToken, emitting AgentResponseUpdateEvents as they go.
        await run.TrySendMessageAsync(new TurnToken(emitEvents: true)).ConfigureAwait(false);

        // Accumulate the streamed text per executor (each agent may stream in chunks).
        var accumulated = new Dictionary<string, string>(StringComparer.Ordinal);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var lastWriterText = string.Empty;

        await foreach (var evt in run.WatchStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            if (evt is not AgentResponseUpdateEvent update)
            {
                continue;
            }

            var executorId = update.ExecutorId;
            accumulated[executorId] = (accumulated.TryGetValue(executorId, out var prior) ? prior : string.Empty)
                + (update.Update.Text ?? string.Empty);

            // A step is reported with the agent's first text; the researcher's first
            // update is its tool call, which carries none.
            var step = StepEventFor(executorId);
            if (step is not null && accumulated[executorId].Length > 0 && emitted.Add(step))
            {
                onStep?.Invoke(step, accumulated[executorId]);
            }

            if (executorId.StartsWith("writer", StringComparison.Ordinal))
            {
                lastWriterText = accumulated[executorId];
            }
        }

        return lastWriterText;
    }

    /// <summary>
    /// Maps a workflow executor id (e.g. <c>fact_checker_ab12…</c>) back to its
    /// friendly step phrase. Executor ids are the agent name (with non-identifier
    /// characters replaced) plus a unique suffix, so we match on the prefix.
    /// </summary>
    private static string? StepEventFor(string executorId)
    {
        foreach (var (agentName, stepEvent) in Steps)
        {
            var prefix = agentName.Replace('-', '_');
            if (executorId.StartsWith(prefix, StringComparison.Ordinal))
            {
                return stepEvent;
            }
        }
        return null;
    }
}
