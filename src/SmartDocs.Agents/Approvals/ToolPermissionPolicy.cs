using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Agents.Guardrails;

namespace SmartDocs.Agents.Approvals;

/// <summary>How much harm a tool call can do.</summary>
public enum ToolRisk
{
    /// <summary>Reads only; never needs approval.</summary>
    ReadOnly,

    /// <summary>Changes state; needs approval unless the caller holds an auto-approving group.</summary>
    Write,

    /// <summary>Destroys or discloses irreversibly; a person approves every call.</summary>
    Destructive,
}

/// <summary>The approval rule for one tool.</summary>
/// <param name="ToolName">The function name the model calls.</param>
/// <param name="Risk">The tool's risk.</param>
/// <param name="AutoApproveForGroups">
/// ACL groups (from the caller's <c>RetrievalContext.Groups</c>) whose members get a
/// <see cref="ToolRisk.Write"/> call approved without a prompt. Ignored for the other risks.
/// </param>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "ToolPermission is the book's name for one row of the tool permission table, not a CAS permission type.")]
public sealed record ToolPermission(string ToolName, ToolRisk Risk, IReadOnlySet<string> AutoApproveForGroups);

/// <summary>
/// Turns a table of <see cref="ToolPermission"/>s into MAF tool approval: which tools need
/// approval (<see cref="Apply"/>) and which approvals the agent may grant on the caller's
/// behalf (<see cref="CreateApprovalOptions"/>).
/// </summary>
/// <remarks>
/// <para>
/// Composition: <c>chatClientAgent.AsBuilder().UseToolPermissions(policy).UseRetrievalToolGuard(audit, loggerFactory).Build()</c>,
/// over an agent whose tools came from <see cref="Apply"/>.
/// <see cref="ToolPermissionAgentBuilderExtensions.UseToolPermissions"/> is
/// <see cref="DowngradeStandingApprovals"/> followed by
/// <c>UseToolApproval(policy.CreateApprovalOptions())</c>.
/// </para>
/// <para>
/// A tool that is not in the table is treated as <see cref="ToolRisk.Destructive"/>: an
/// unknown tool always asks a person (deny by default).
/// </para>
/// <para>
/// Standing approvals. <see cref="ToolApprovalAgent"/> also honours a caller's "always
/// approve" answer (<see cref="AlwaysApproveToolApprovalResponseContent"/>). Such a rule is
/// kept in that session's state only, so it never applies to another user's session, but
/// within the session it is evaluated before this policy's rules. So the policy never lets
/// one reach <see cref="ToolApprovalAgent"/> for a <see cref="ToolRisk.Destructive"/> or
/// unknown tool: <see cref="DowngradeStandingApprovals"/> replaces such an answer with its
/// one-time <see cref="AlwaysApproveToolApprovalResponseContent.InnerResponse"/>, so that call
/// runs once and the next one asks again. Hosts should still not offer "always approve" there.
/// </para>
/// <para>
/// The risk is read from the request the agent issued, never from the answer. The framework
/// binds an answer to its pending request by <c>RequestId</c> and records the standing rule
/// for that request's tool, whatever tool name the caller writes into the answer's
/// <c>ToolCall</c>. So <see cref="RecordIssuedRequests"/> keeps each outbound
/// <see cref="ToolApprovalRequestContent"/> (request id and tool name) in the session's
/// <see cref="AgentSession.StateBag"/>, and an "always approve" answer whose request id the
/// session did not issue, or issued for a tool that is not <see cref="ToolRisk.Write"/>, is
/// downgraded. Once an answer for a request id has been judged, the pipeline forgets that
/// request, so the session state does not grow with every approval and a replayed "always
/// approve" answer for the same id is downgraded.
/// </para>
/// </remarks>
public sealed class ToolPermissionPolicy
{
    private readonly FrozenDictionary<string, ToolPermission> _permissions;

    /// <summary>Create a policy over <paramref name="permissions"/> (one entry per tool name).</summary>
    public ToolPermissionPolicy(IReadOnlyList<ToolPermission> permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        _permissions = permissions.ToFrozenDictionary(p => p.ToolName, StringComparer.Ordinal);
    }

    /// <summary>The risk of <paramref name="toolName"/>; <see cref="ToolRisk.Destructive"/> for an unknown tool.</summary>
    public ToolRisk RiskOf(string toolName) =>
        _permissions.TryGetValue(toolName, out var permission) ? permission.Risk : ToolRisk.Destructive;

    /// <summary>
    /// Wraps every <see cref="ToolRisk.Write"/> and <see cref="ToolRisk.Destructive"/> tool in
    /// an <see cref="ApprovalRequiredAIFunction"/>; <see cref="ToolRisk.ReadOnly"/> tools are
    /// returned unchanged.
    /// </summary>
    public IReadOnlyList<AITool> Apply(IEnumerable<AIFunction> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return
        [
            .. tools.Select(tool => RiskOf(tool.Name) == ToolRisk.ReadOnly
                ? (AITool)tool
                : new ApprovalRequiredAIFunction(tool)),
        ];
    }

    /// <summary>
    /// <see cref="ToolApprovalAgentOptions"/> with one auto-approval rule: a call is approved
    /// without a prompt only when the tool is <see cref="ToolRisk.Write"/> and the
    /// <c>RetrievalContext</c> on the run's options
    /// (<see cref="RetrievalContextRunOptions.TryGet"/> over
    /// <see cref="ToolAutoApprovalRuleContext.RunOptions"/>) holds one of its
    /// <see cref="ToolPermission.AutoApproveForGroups"/>. A destructive or unknown tool is
    /// never auto-approved. <see cref="ToolApprovalAgentOptions.MaxAutoApprovalIterations"/>
    /// keeps the framework default.
    /// </summary>
    public ToolApprovalAgentOptions CreateApprovalOptions() => new()
    {
        AutoApprovalRules = [ruleContext => ValueTask.FromResult(IsAutoApproved(ruleContext))],
    };

    /// <summary>
    /// The messages with every "always approve" answer downgraded to its one-time approval
    /// unless it answers a request this <paramref name="session"/> issued
    /// (<see cref="RecordIssuedRequests"/>) for a <see cref="ToolRisk.Write"/> tool. So an
    /// answer for a <see cref="ToolRisk.Destructive"/>, unknown or read-only tool, for a request
    /// id the session never issued, or without a session records no standing rule. The tool
    /// name inside the answer is ignored. Messages without such an answer are returned as they
    /// are; the input is never modified.
    /// </summary>
    /// <param name="messages">The inbound messages.</param>
    /// <param name="session">The run's session; null downgrades every "always approve" answer.</param>
    public IEnumerable<ChatMessage> DowngradeStandingApprovals(IEnumerable<ChatMessage> messages, AgentSession? session)
    {
        ArgumentNullException.ThrowIfNull(messages);
        List<ChatMessage> result = [];
        foreach (var message in messages)
        {
            if (!message.Contents.Any(c => MustDowngrade(c, session)))
            {
                result.Add(message);
                continue;
            }
            var copy = message.Clone();
            copy.Contents = [.. message.Contents.Select(c => MustDowngrade(c, session) ? ((AlwaysApproveToolApprovalResponseContent)c).InnerResponse : c)];
            result.Add(copy);
        }
        return result;
    }

    /// <summary>
    /// Records, in <paramref name="session"/>'s state, the tool of every
    /// <see cref="ToolApprovalRequestContent"/> in <paramref name="contents"/> (the agent's
    /// output), keyed by its request id, for <see cref="DowngradeStandingApprovals"/>. Does
    /// nothing without a session.
    /// </summary>
    /// <param name="contents">Contents the agent returned to the caller.</param>
    /// <param name="session">The run's session.</param>
    public static void RecordIssuedRequests(IEnumerable<AIContent> contents, AgentSession? session)
    {
        ArgumentNullException.ThrowIfNull(contents);
        if (session is null)
        {
            return;
        }
        foreach (var request in contents.OfType<ToolApprovalRequestContent>())
        {
            if (request.ToolCall is FunctionCallContent call)
            {
                session.StateBag.SetValue(IssuedRequestKey(request.RequestId), call.Name);
            }
        }
    }

    /// <summary>
    /// Removes from <paramref name="session"/>'s state every issued request that a
    /// <see cref="ToolApprovalResponseContent"/> in <paramref name="messages"/> answers (approved,
    /// denied or "always approve"), once <see cref="DowngradeStandingApprovals"/> has judged it.
    /// A later answer for the same request id is then treated as one the session never issued.
    /// </summary>
    internal static void ForgetAnsweredRequests(IEnumerable<ChatMessage> messages, AgentSession? session)
    {
        if (session is null)
        {
            return;
        }
        foreach (var content in messages.SelectMany(m => m.Contents))
        {
            var answer = content switch
            {
                AlwaysApproveToolApprovalResponseContent always => always.InnerResponse,
                ToolApprovalResponseContent response => response,
                _ => null,
            };
            if (answer is not null)
            {
                session.StateBag.TryRemoveValue(IssuedRequestKey(answer.RequestId));
            }
        }
    }

    private static string IssuedRequestKey(string requestId) => "SmartDocs.ToolPermissions.IssuedRequest:" + requestId;

    private bool MustDowngrade(AIContent content, AgentSession? session) =>
        content is AlwaysApproveToolApprovalResponseContent always &&
        (session is null ||
         !session.StateBag.TryGetValue<string>(IssuedRequestKey(always.InnerResponse.RequestId), out var issuedTool) ||
         issuedTool is null ||
         RiskOf(issuedTool) != ToolRisk.Write);

    private bool IsAutoApproved(ToolAutoApprovalRuleContext ruleContext)
    {
        if (!_permissions.TryGetValue(ruleContext.FunctionCallContent.Name, out var permission) ||
            permission.Risk != ToolRisk.Write)
        {
            return false;
        }

        var context = RetrievalContextRunOptions.TryGet(ruleContext.RunOptions);
        return context is not null && permission.AutoApproveForGroups.Overlaps(context.Groups);
    }
}

/// <summary>Adds a <see cref="ToolPermissionPolicy"/> to an agent pipeline.</summary>
public static class ToolPermissionAgentBuilderExtensions
{
    /// <summary>
    /// Adds MAF tool approval under <paramref name="policy"/>: an outer stage that records the
    /// approval requests the agent issues (<see cref="ToolPermissionPolicy.RecordIssuedRequests"/>)
    /// and downgrades "always approve" answers that do not answer an issued request for a
    /// <see cref="ToolRisk.Write"/> tool (<see cref="ToolPermissionPolicy.DowngradeStandingApprovals"/>),
    /// forgetting each request once its answer is judged, then <c>UseToolApproval(policy.CreateApprovalOptions())</c>.
    /// </summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="policy">The tool permission table.</param>
    public static AIAgentBuilder UseToolPermissions(this AIAgentBuilder builder, ToolPermissionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(policy);
        return builder
            .Use(
                async (messages, session, options, agent, cancellationToken) =>
                {
                    var judged = Judge(policy, messages, session);
                    var response = await agent
                        .RunAsync(judged, session, options, cancellationToken)
                        .ConfigureAwait(false);
                    ToolPermissionPolicy.RecordIssuedRequests(response.Messages.SelectMany(m => m.Contents), session);
                    return response;
                },
                (messages, session, options, agent, cancellationToken) =>
                    RecordStreamingAsync(
                        agent.RunStreamingAsync(Judge(policy, messages, session), session, options, cancellationToken),
                        session,
                        cancellationToken))
            .UseToolApproval(policy.CreateApprovalOptions());
    }

    /// <summary>Downgrades the inbound answers, then forgets the requests they answer.</summary>
    private static List<ChatMessage> Judge(ToolPermissionPolicy policy, IEnumerable<ChatMessage> messages, AgentSession? session)
    {
        List<ChatMessage> judged = [.. policy.DowngradeStandingApprovals(messages, session)];
        ToolPermissionPolicy.ForgetAnsweredRequests(judged, session);
        return judged;
    }

    private static async IAsyncEnumerable<AgentResponseUpdate> RecordStreamingAsync(
        IAsyncEnumerable<AgentResponseUpdate> updates,
        AgentSession? session,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var update in updates.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            ToolPermissionPolicy.RecordIssuedRequests(update.Contents, session);
            yield return update;
        }
    }
}
