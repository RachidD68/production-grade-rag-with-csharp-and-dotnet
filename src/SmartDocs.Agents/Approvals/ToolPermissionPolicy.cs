using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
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
/// Composition: <c>chatClientAgent.AsBuilder().UseToolApproval(policy.CreateApprovalOptions()).UseRetrievalToolGuard(audit, loggerFactory).Build()</c>,
/// over an agent whose tools came from <see cref="Apply"/>.
/// </para>
/// <para>
/// A tool that is not in the table is treated as <see cref="ToolRisk.Destructive"/>: an
/// unknown tool always asks a person (deny by default).
/// </para>
/// <para>
/// Standing approvals. <see cref="ToolApprovalAgent"/> also honours a caller's "always
/// approve" answer (<see cref="AlwaysApproveToolApprovalResponseContent"/>). Such a rule is
/// kept in that session's state only, so it never applies to another user's session, but
/// within the session it is evaluated before this policy's rules. Hosts must not offer
/// "always approve" for a <see cref="ToolRisk.Destructive"/> tool.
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
