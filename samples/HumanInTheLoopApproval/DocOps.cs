using System.Collections.Immutable;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Agents.Approvals;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Core.Authorization;

namespace RagInDotNet.Samples.HumanInTheLoopApproval;

/// <summary>
/// The document-operations agent of the sample: three tools, one permission table, and
/// MAF's <see cref="ToolApprovalAgent"/> deciding which calls a person must approve.
/// </summary>
internal sealed class DocOps
{
    /// <summary>Reads a document. <see cref="ToolRisk.ReadOnly"/>: never asks.</summary>
    public const string ReadTool = "read_document";

    /// <summary>Adds a tag. <see cref="ToolRisk.Write"/>: auto-approved for editors, asked for anyone else.</summary>
    public const string TagTool = "tag_document";

    /// <summary>Deletes a document. <see cref="ToolRisk.Destructive"/>: a person approves every call.</summary>
    public const string DeleteTool = "delete_document";

    /// <summary>The ACL group whose members may tag without a prompt.</summary>
    public const string EditorsGroup = "editors";

    private readonly Dictionary<string, int> _executions = new(StringComparer.Ordinal)
    {
        [ReadTool] = 0,
        [TagTool] = 0,
        [DeleteTool] = 0,
    };

    /// <summary>Create the agent over <paramref name="model"/>.</summary>
    public DocOps(IChatClient model)
    {
        ArgumentNullException.ThrowIfNull(model);
        AIFunction[] tools =
        [
            AIFunctionFactory.Create(
                (string documentId) => Run(ReadTool, $"Document '{documentId}': Q3 financial summary."),
                name: ReadTool,
                description: "Reads a document by id."),
            AIFunctionFactory.Create(
                (string documentId) => Run(TagTool, $"Document '{documentId}' tagged 'reviewed'."),
                name: TagTool,
                description: "Adds the 'reviewed' tag to a document."),
            AIFunctionFactory.Create(
                (string documentId) => Run(DeleteTool, $"Document '{documentId}' permanently deleted."),
                name: DeleteTool,
                description: "Permanently deletes a document. Irreversible."),
        ];

        // Policy.Apply wraps the Write and Destructive tools in ApprovalRequiredAIFunction;
        // UseToolPermissions adds MAF tool approval under the policy's auto-approval rule,
        // and downgrades an "always approve" answer to a one-time approval unless it answers
        // a request this session issued for a Write tool, so a Destructive tool never gets a
        // standing rule.
        var inner = new ChatClientAgent(
            model,
            name: "DocOpsAgent",
            instructions: "Use read_document, tag_document and delete_document to manage documents.",
            tools: [.. Policy.Apply(tools)]);
        Agent = inner
            .AsBuilder()
            .UseToolPermissions(Policy)
            .UseRetrievalToolGuard()
            .Build();
    }

    /// <summary>The permission table: one row per tool.</summary>
    public static ToolPermissionPolicy Policy { get; } = new(
    [
        new ToolPermission(ReadTool, ToolRisk.ReadOnly, ImmutableHashSet<string>.Empty),
        new ToolPermission(TagTool, ToolRisk.Write, ImmutableHashSet.Create(StringComparer.Ordinal, EditorsGroup)),
        new ToolPermission(DeleteTool, ToolRisk.Destructive, ImmutableHashSet.Create(StringComparer.Ordinal, EditorsGroup)),
    ]);

    /// <summary>The composed agent: tool permissions over the chat agent, with the retrieval tool guard.</summary>
    public AIAgent Agent { get; }

    /// <summary>How many times each tool actually ran.</summary>
    public IReadOnlyDictionary<string, int> Executions => _executions;

    /// <summary>Run options that carry the caller's context; the approval rule reads its groups.</summary>
    public static AgentRunOptions OptionsFor(string subjectId, params string[] groups)
    {
        var granted = groups.ToImmutableHashSet(StringComparer.Ordinal);
        var security = new SecurityContext("Confidential");
        var context = new RetrievalContext
        {
            TenantId = "contoso",
            SubjectId = subjectId,
            Security = security,
            Groups = granted,
            AclPolicyVersion = new Entitlements(security, granted).PolicyVersion,
            IndexGeneration = "g-1",
            PhysicalIndexName = "smartdocs__g-1",
            RequestId = "req-" + subjectId,
        };
        return new AgentRunOptions().With(context);
    }

    /// <summary>The approval requests surfaced in <paramref name="response"/>.</summary>
    public static IReadOnlyList<ToolApprovalRequestContent> PendingApprovals(AgentResponse response) =>
        [.. response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>()];

    private string Run(string tool, string result)
    {
        _executions[tool]++;
        return result;
    }
}
