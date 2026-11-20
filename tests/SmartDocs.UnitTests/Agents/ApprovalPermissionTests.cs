using System.Collections.Immutable;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Agents.Approvals;
using SmartDocs.Agents.Guardrails;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// Approvals as testable permissions: <see cref="ToolPermissionPolicy"/> over MAF's
/// <see cref="ToolApprovalAgent"/>, driven by a scripted model that emits function calls.
/// Every assertion is on observable output (surfaced requests, tool executions).
/// </summary>
public sealed class ApprovalPermissionTests
{
    private const string DeleteTool = "delete_document";
    private const string TagTool = "tag_document";
    private const string ReadTool = "read_document";
    private const string UnknownTool = "format_disk";

    private readonly Dictionary<string, int> _executions = new(StringComparer.Ordinal)
    {
        [DeleteTool] = 0,
        [TagTool] = 0,
        [ReadTool] = 0,
        [UnknownTool] = 0,
    };

    private static readonly ToolPermissionPolicy Policy = new(
    [
        new ToolPermission(DeleteTool, ToolRisk.Destructive, ImmutableHashSet.Create(StringComparer.Ordinal, "editors")),
        new ToolPermission(TagTool, ToolRisk.Write, ImmutableHashSet.Create(StringComparer.Ordinal, "editors")),
        new ToolPermission(ReadTool, ToolRisk.ReadOnly, ImmutableHashSet<string>.Empty),
    ]);

    [Fact]
    public async Task A_destructive_call_always_surfaces_an_approval_request()
    {
        var (agent, chat) = Build(DeleteTool);
        var session = await agent.CreateSessionAsync();

        var response = await agent.RunAsync("Delete doc-1", session, Options("editors"));

        Assert.Single(Requests(response));
        Assert.Equal(0, _executions[DeleteTool]);
        Assert.NotEmpty(chat.Requests);
    }

    [Fact]
    public async Task A_write_call_is_auto_approved_for_a_granted_group()
    {
        var (agent, _) = Build(TagTool);
        var session = await agent.CreateSessionAsync();

        var response = await agent.RunAsync("Tag doc-1", session, Options("editors"));

        Assert.Empty(Requests(response));
        Assert.Equal(1, _executions[TagTool]);
        Assert.Contains("tagged", response.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_write_call_is_surfaced_for_another_group_and_without_a_context()
    {
        var (agent, _) = Build(TagTool);

        var otherGroup = await agent.RunAsync("Tag doc-1", await agent.CreateSessionAsync(), Options("readers"));
        var noContext = await agent.RunAsync("Tag doc-1", await agent.CreateSessionAsync());

        Assert.Single(Requests(otherGroup));
        Assert.Single(Requests(noContext));
        Assert.Equal(0, _executions[TagTool]);
    }

    [Fact]
    public async Task A_read_only_tool_runs_without_approval()
    {
        var (agent, _) = Build(ReadTool);

        var response = await agent.RunAsync("Read doc-1", await agent.CreateSessionAsync());

        Assert.Empty(Requests(response));
        Assert.Equal(1, _executions[ReadTool]);
    }

    [Fact]
    public void An_unknown_tool_is_treated_as_destructive()
    {
        Assert.Equal(ToolRisk.Destructive, Policy.RiskOf("format_disk"));
        var wrapped = Policy.Apply([AIFunctionFactory.Create(() => "x", name: "format_disk")]);
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(wrapped));
    }

    [Fact]
    public async Task A_standing_approval_from_user_A_never_applies_in_user_B_session()
    {
        var (agent, _) = Build(TagTool);
        var sessionA = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Tag doc-1", sessionA, Options("readers", subject: "user-a"));
        var request = Assert.Single(Requests(first));

        // User A answers "always approve this tool": the call runs, and A's next call is auto-approved.
        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateAlwaysApproveToolResponse()]), sessionA, Options("readers", subject: "user-a"));
        var againA = await agent.RunAsync("Tag doc-2", sessionA, Options("readers", subject: "user-a"));
        Assert.Empty(Requests(againA));
        Assert.Equal(2, _executions[TagTool]);

        // User B, same agent, own session: the standing rule lives in A's session state only.
        var sessionB = await agent.CreateSessionAsync();
        var b = await agent.RunAsync("Tag doc-3", sessionB, Options("readers", subject: "user-b"));
        Assert.Single(Requests(b));
        Assert.Equal(2, _executions[TagTool]);
    }

    [Theory]
    [InlineData(DeleteTool, false)]
    [InlineData(DeleteTool, true)]
    [InlineData(UnknownTool, false)]
    [InlineData(UnknownTool, true)]
    public async Task An_always_approve_answer_for_a_destructive_or_unknown_tool_approves_that_call_only(string tool, bool withArguments)
    {
        var (agent, _) = Build(tool);
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Do it to doc-1", session, Options("editors"));
        var request = Assert.Single(Requests(first));

        // The caller answers "always approve": the pending call runs once ...
        var always = withArguments ? request.CreateAlwaysApproveToolWithArgumentsResponse() : request.CreateAlwaysApproveToolResponse();
        await agent.RunAsync(new ChatMessage(ChatRole.User, [always]), session, Options("editors"));
        Assert.Equal(1, _executions[tool]);

        // ... but no standing rule is kept: the same call (same tool, same arguments) asks again.
        var again = await agent.RunAsync("Do it to doc-1 again", session, Options("editors"));
        Assert.Single(Requests(again));
        Assert.Equal(1, _executions[tool]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_always_approve_answer_that_names_a_write_tool_for_a_destructive_request_approves_that_call_only(bool withArguments)
    {
        var (agent, _) = Build(DeleteTool);
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Delete doc-1", session, Options("editors"));
        var request = Assert.Single(Requests(first));
        var call = Assert.IsType<FunctionCallContent>(request.ToolCall);

        // The caller keeps the request id but claims the call was the Write tool tag_document.
        var spoofed = new ToolApprovalRequestContent(request.RequestId, new FunctionCallContent(call.CallId, TagTool, call.Arguments));
        var always = withArguments ? spoofed.CreateAlwaysApproveToolWithArgumentsResponse() : spoofed.CreateAlwaysApproveToolResponse();
        await agent.RunAsync(new ChatMessage(ChatRole.User, [always]), session, Options("editors"));
        Assert.Equal(1, _executions[DeleteTool]);

        // The risk is the issued request's tool (delete_document), so no standing rule is kept.
        var again = await agent.RunAsync("Delete doc-1 again", session, Options("editors"));
        Assert.Single(Requests(again));
        Assert.Equal(1, _executions[DeleteTool]);
    }

    [Fact]
    public async Task A_streamed_destructive_request_answered_as_a_write_tool_still_asks_again()
    {
        var (agent, _) = Build(DeleteTool);
        var session = await agent.CreateSessionAsync();
        List<ToolApprovalRequestContent> streamed = [];
        await foreach (var update in agent.RunStreamingAsync("Delete doc-1", session, Options("editors")))
        {
            streamed.AddRange(update.Contents.OfType<ToolApprovalRequestContent>());
        }
        var request = Assert.Single(streamed);
        var call = Assert.IsType<FunctionCallContent>(request.ToolCall);

        var spoofed = new ToolApprovalRequestContent(request.RequestId, new FunctionCallContent(call.CallId, TagTool, call.Arguments));
        await agent.RunAsync(new ChatMessage(ChatRole.User, [spoofed.CreateAlwaysApproveToolResponse()]), session, Options("editors"));
        Assert.Equal(1, _executions[DeleteTool]);

        var again = await agent.RunAsync("Delete doc-1 again", session, Options("editors"));
        Assert.Single(Requests(again));
        Assert.Equal(1, _executions[DeleteTool]);
    }

    [Fact]
    public async Task An_always_approve_answer_for_an_issued_write_request_is_kept()
    {
        var (agent, _) = Build(TagTool);
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Tag doc-1", session, Options("readers"));
        var always = Assert.Single(Requests(first)).CreateAlwaysApproveToolResponse();

        var kept = Policy.DowngradeStandingApprovals([new ChatMessage(ChatRole.User, [always])], session);

        Assert.Same(always, Assert.Single(Assert.Single(kept).Contents));
    }

    [Fact]
    public async Task An_always_approve_answer_for_a_request_the_agent_never_issued_is_downgraded()
    {
        var session = await Build(TagTool).Agent.CreateSessionAsync();
        var forged = new ToolApprovalRequestContent("never-issued", new FunctionCallContent("call-x", TagTool))
            .CreateAlwaysApproveToolResponse();

        var downgraded = Policy.DowngradeStandingApprovals([new ChatMessage(ChatRole.User, [forged])], session);

        var content = Assert.Single(Assert.Single(downgraded).Contents);
        Assert.IsNotType<AlwaysApproveToolApprovalResponseContent>(content);
        Assert.IsType<ToolApprovalResponseContent>(content);
    }

    [Theory]
    [InlineData(TagTool, "always")]
    [InlineData(DeleteTool, "always")]
    [InlineData(TagTool, "approve")]
    [InlineData(DeleteTool, "deny")]
    public async Task An_answered_request_is_forgotten_by_the_session(string tool, string answer)
    {
        var (agent, _) = Build(tool);
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Do it to doc-1", session, Options("readers"));
        var request = Assert.Single(Requests(first));
        Assert.True(session.StateBag.TryGetValue<string>(IssuedRequestKey(request.RequestId), out _));

        AIContent response = answer switch
        {
            "always" => request.CreateAlwaysApproveToolResponse(),
            "approve" => request.CreateResponse(approved: true),
            _ => request.CreateResponse(approved: false),
        };
        await agent.RunAsync(new ChatMessage(ChatRole.User, [response]), session, Options("readers"));

        // The answer has been judged: the session no longer holds the issued request.
        Assert.False(session.StateBag.TryGetValue<string>(IssuedRequestKey(request.RequestId), out _));
    }

    [Fact]
    public async Task A_replayed_always_approve_answer_for_a_judged_write_request_is_downgraded()
    {
        var (agent, _) = Build(TagTool);
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Tag doc-1", session, Options("readers"));
        var always = Assert.Single(Requests(first)).CreateAlwaysApproveToolResponse();
        await agent.RunAsync(new ChatMessage(ChatRole.User, [always]), session, Options("readers"));

        var replayed = Policy.DowngradeStandingApprovals([new ChatMessage(ChatRole.User, [always])], session);

        var content = Assert.Single(Assert.Single(replayed).Contents);
        Assert.IsNotType<AlwaysApproveToolApprovalResponseContent>(content);
        Assert.Same(always.InnerResponse, content);
    }

    [Fact]
    public async Task An_always_approve_answer_claiming_a_write_tool_for_an_issued_destructive_request_is_downgraded()
    {
        var (agent, _) = Build(DeleteTool);
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Delete doc-1", session, Options("editors"));
        var request = Assert.Single(Requests(first));
        var call = Assert.IsType<FunctionCallContent>(request.ToolCall);

        // The answer names the Write tool; the issued tool is read from the session, not the answer.
        var spoofed = new ToolApprovalRequestContent(request.RequestId, new FunctionCallContent(call.CallId, TagTool, call.Arguments))
            .CreateAlwaysApproveToolResponse();

        var judged = Policy.DowngradeStandingApprovals([new ChatMessage(ChatRole.User, [spoofed])], session);

        var content = Assert.Single(Assert.Single(judged).Contents);
        Assert.IsNotType<AlwaysApproveToolApprovalResponseContent>(content);
        Assert.Same(spoofed.InnerResponse, content);
    }

    [Fact]
    public async Task The_HumanInTheLoopApproval_sample_keeps_no_standing_approval_for_its_destructive_tool()
    {
        // DocOps and its scripted model are internal to the sample: reach them by name.
        var sample = System.Reflection.Assembly.Load("HumanInTheLoopApproval");
        var model = (IChatClient)Activator.CreateInstance(sample.GetType("RagInDotNet.Samples.HumanInTheLoopApproval.ScriptedToolCallChatClient", throwOnError: true)!, nonPublic: true)!;
        var docOpsType = sample.GetType("RagInDotNet.Samples.HumanInTheLoopApproval.DocOps", throwOnError: true)!;
        var docOps = Activator.CreateInstance(docOpsType, model)!;
        var agent = (AIAgent)docOpsType.GetProperty("Agent")!.GetValue(docOps)!;
        var session = await agent.CreateSessionAsync();

        var first = await agent.RunAsync("Delete document fin-q3.", session, Options("editors"));
        var request = Assert.Single(Requests(first));
        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateAlwaysApproveToolResponse()]), session, Options("editors"));

        // The "always approve" answer approved that call only: the next delete asks again.
        var again = await agent.RunAsync("Delete document fin-q3.", session, Options("editors"));
        Assert.Single(Requests(again));
    }

    [Fact]
    public async Task An_unanswered_approval_followed_by_a_new_message_is_rejected_not_executed()
    {
        var (agent, chat) = Build(DeleteTool);
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Delete doc-1", session, Options("editors"));
        Assert.Single(Requests(first));

        // The caller ignores the request and simply sends another message.
        await agent.RunAsync("Actually, what time is it?", session, Options("editors"));

        Assert.Equal(0, _executions[DeleteTool]);
        // The framework answers the pending call with a rejection, which the model is shown.
        var rejection = Assert.Single(chat.ToolResults);
        Assert.Contains("rejected", rejection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_duplicate_approval_id_is_rejected()
    {
        var (agent, _) = Build(DeleteTool);
        var session = await agent.CreateSessionAsync();
        var first = await agent.RunAsync("Delete doc-1", session, Options("editors"));
        var request = Assert.Single(Requests(first));

        // The same approval twice in one message runs the tool once.
        await agent.RunAsync(
            new ChatMessage(ChatRole.User, [request.CreateResponse(approved: true), request.CreateResponse(approved: true)]),
            session,
            Options("editors"));
        Assert.Equal(1, _executions[DeleteTool]);

        // Replaying the approval in a later message does not run it again.
        var replay = await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(approved: true)]), session, Options("editors"));
        Assert.Equal(1, _executions[DeleteTool]);
        Assert.DoesNotContain(replay.Messages.SelectMany(m => m.Contents), c => c is FunctionResultContent);
    }

    private (AIAgent Agent, ScriptedToolCallingChatClient Chat) Build(string toolName)
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = toolName };
        chat.ToolArguments.Clear();
        chat.ToolArguments["documentId"] = "doc-1";
        AIFunction[] tools =
        [
            AIFunctionFactory.Create((string documentId) => { _executions[DeleteTool]++; return "deleted " + documentId; }, name: DeleteTool),
            AIFunctionFactory.Create((string documentId) => { _executions[TagTool]++; return "tagged " + documentId; }, name: TagTool),
            AIFunctionFactory.Create((string documentId) => { _executions[ReadTool]++; return "read " + documentId; }, name: ReadTool),
            AIFunctionFactory.Create((string documentId) => { _executions[UnknownTool]++; return "formatted " + documentId; }, name: UnknownTool),
        ];
        var inner = new ChatClientAgent(chat, instructions: "You manage documents.", tools: [.. Policy.Apply(tools)]);
        var agent = inner.AsBuilder().UseToolPermissions(Policy).UseRetrievalToolGuard().Build();
        return (agent, chat);
    }

    private static string IssuedRequestKey(string requestId) => "SmartDocs.ToolPermissions.IssuedRequest:" + requestId;

    private static AgentRunOptions Options(string group, string subject = "user-x") =>
        new AgentRunOptions().With(AgentFixtures.Context(subject: subject, groups: group));

    private static List<ToolApprovalRequestContent> Requests(AgentResponse response) =>
        [.. response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>()];
}
