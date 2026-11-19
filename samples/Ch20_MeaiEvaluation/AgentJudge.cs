// AIAgentExtensions.AsIChatClient is [Experimental("MAAI001")]; this sample shows a judge agent used through it.
#pragma warning disable MAAI001

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;

namespace RagInDotNet.Samples.Ch20_MeaiEvaluation;

/// <summary>
/// A faithfulness judge that is an agent: a <see cref="ChatClientAgent"/> with judge
/// instructions, handed to <see cref="GenerationEvaluator"/> through
/// <c>AIAgent.AsIChatClient()</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>AsIChatClient()</c> is called with no session, so the agent has nowhere to
/// accumulate history: every claim is graded on its own prompt, and one case can never
/// see another case's claims. Instructions, tools and middleware on the agent still apply
/// to every call.
/// </para>
/// <para>
/// The evaluator refuses a verdict it cannot parse (<see cref="FormatException"/>), so a
/// chatty judge shows up as a judge error, never as half credit.
/// </para>
/// </remarks>
public sealed class AgentJudge
{
    /// <summary>The judge agent's instructions.</summary>
    public const string Instructions =
        "You are a strict faithfulness judge. Grade the claim against the context only. " +
        "Reply with exactly one token: SUPPORTED, PARTIALLY_SUPPORTED or NOT_SUPPORTED.";

    /// <summary>A judge agent over <paramref name="model"/>, with <see cref="Instructions"/>.</summary>
    public AgentJudge(IChatClient model)
        : this(new ChatClientAgent(
            model ?? throw new ArgumentNullException(nameof(model)),
            name: "faithfulness-judge",
            description: "Grades each claim of an answer against its retrieved context.",
            instructions: Instructions))
    {
    }

    /// <summary>Use <paramref name="agent"/> as the judge.</summary>
    public AgentJudge(AIAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        Agent = agent;
        Evaluator = new GenerationEvaluator(agent.AsIChatClient()) { RejectUnparsableVerdicts = true };
    }

    /// <summary>The judge agent.</summary>
    public AIAgent Agent { get; }

    /// <summary>The evaluator that sends each claim to the agent.</summary>
    public GenerationEvaluator Evaluator { get; }

    /// <summary>Grade <paramref name="answer"/> against the retrieved <paramref name="context"/> texts.</summary>
    public Task<FaithfulnessAssessment> AssessAsync(
        string question,
        string answer,
        IReadOnlyList<string> context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Evaluator.AssessAsync(question, answer, Sources(context), cancellationToken);
    }

    private static List<RetrievalResult> Sources(IReadOnlyList<string> context)
    {
        var sources = new List<RetrievalResult>(context.Count);
        for (var i = 0; i < context.Count; i++)
        {
            var id = $"context-{i + 1}";
            var metadata = new DocumentMetadata(id, "hr-policies", "HR", "All", "Internal", "Policy",
                2026, "SmartDocs", new DateOnly(2026, 1, 1), id);
            sources.Add(new RetrievalResult(
                new DocumentChunk(id + "#0", id, 0, context[i], 0, context[i].Length, metadata), 1.0));
        }
        return sources;
    }
}
