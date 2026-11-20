// Ch 26 — Human-in-the-loop tool approval as testable permissions.
//
// Three document tools, one permission table (SmartDocs.Agents.Approvals):
//   • read_document   — ToolRisk.ReadOnly:    runs without approval.
//   • tag_document    — ToolRisk.Write:       auto-approved for the 'editors' group,
//                                             a person approves it for anyone else.
//   • delete_document — ToolRisk.Destructive: a person approves every call.
//
// Composition (DocOps.cs):
//   new ChatClientAgent(model, tools: policy.Apply(tools))      // Write/Destructive → ApprovalRequiredAIFunction
//       .AsBuilder()
//       .UseToolPermissions(policy)                             // MAF ToolApprovalAgent + the policy's rule,
//                                                               // and no standing "always approve" on a Destructive tool
//       .UseRetrievalToolGuard()
//       .Build();
//
// The caller's RetrievalContext rides on AgentRunOptions (RetrievalContextRunOptions.With);
// the policy's auto-approval rule reads its groups from ToolAutoApprovalRuleContext.RunOptions.
// The agent surfaces a ToolApprovalRequestContent; the host answers with
// request.CreateResponse(approved, reason) on the same session.
//
// The run checks its own outcome (which tools ran, how often) and exits 1 on a mismatch.
// Runs fully offline with a scripted IChatClient — no model or network.
//
// Run: dotnet run --project samples/HumanInTheLoopApproval

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using RagInDotNet.Samples.HumanInTheLoopApproval;

var docOps = new DocOps(new ScriptedToolCallChatClient());
var agent = docOps.Agent;
var failures = new List<string>();

var editor = DocOps.OptionsFor("alice", DocOps.EditorsGroup);
var reader = DocOps.OptionsFor("bob", "readers");

Console.WriteLine("=== Human-in-the-loop tool approval (ToolApprovalAgent + ToolPermissionPolicy, offline) ===");
Console.WriteLine();

// 1. A read-only tool runs straight through.
await TurnAsync("1. alice (editors) reads", "Read document fin-q3.", editor, expectedRequests: 0, approve: null);

// 2. A write tool is auto-approved for a granted group: no prompt.
await TurnAsync("2. alice (editors) tags", "Tag document fin-q3.", editor, expectedRequests: 0, approve: null);

// 3. The same write tool asks a person when the caller is not in the group.
await TurnAsync("3. bob (readers) tags", "Tag document fin-q3.", reader, expectedRequests: 1, approve: true);

// 4. A destructive tool always asks, even for an editor; the person denies it.
await TurnAsync("4. alice (editors) deletes", "Delete document fin-q3.", editor, expectedRequests: 1, approve: false);

// 5. A stuck approval: the request is ignored and a new message is sent. The
//    framework rejects the pending call; it never runs.
Console.WriteLine("5. alice (editors) deletes, then ignores the approval request");
var stuck = await agent.CreateSessionAsync();
var pending = await agent.RunAsync("Delete document fin-q3.", stuck, editor);
Console.WriteLine($"   approval requests: {DocOps.PendingApprovals(pending).Count} (left unanswered)");
var next = await agent.RunAsync("What changed today?", stuck, editor);
Console.WriteLine($"   next message answered: {next.Text}");
Console.WriteLine();

Console.WriteLine("Tool executions:");
foreach (var (tool, count) in docOps.Executions)
{
    Console.WriteLine($"   {tool,-16} {count}");
}
Check(docOps.Executions[DocOps.ReadTool] == 1, "read_document should run once");
Check(docOps.Executions[DocOps.TagTool] == 2, "tag_document should run twice (auto-approved, then approved by a person)");
Check(docOps.Executions[DocOps.DeleteTool] == 0, "delete_document should never run (denied, then left unanswered)");

Console.WriteLine();
if (failures.Count > 0)
{
    Console.WriteLine("FAILED:");
    failures.ForEach(f => Console.WriteLine($"   {f}"));
    return 1;
}
Console.WriteLine("All approval outcomes as expected.");
return 0;

// Runs one request. When the agent surfaces approval requests, a person answers
// them (approve or deny) on the same session and the agent continues.
async Task TurnAsync(string title, string message, AgentRunOptions options, int expectedRequests, bool? approve)
{
    Console.WriteLine(title);
    var session = await agent.CreateSessionAsync();
    var response = await agent.RunAsync(message, session, options);
    var requests = DocOps.PendingApprovals(response);
    Check(requests.Count == expectedRequests, $"{title}: expected {expectedRequests} approval request(s), got {requests.Count}");

    if (requests.Count == 0)
    {
        Console.WriteLine($"   no approval needed -> {response.Text}");
        Console.WriteLine();
        return;
    }

    var answers = new List<AIContent>();
    foreach (var request in requests)
    {
        var tool = (request.ToolCall as FunctionCallContent)?.Name ?? "<tool>";
        var approved = approve ?? false;
        Console.WriteLine($"   approval requested for {tool} -> {(approved ? "APPROVED" : "DENIED")} by a person");
        answers.Add(request.CreateResponse(approved, approved ? "Reviewed and fine." : "Deletion is not allowed here."));
    }
    var followUp = await agent.RunAsync(new ChatMessage(ChatRole.User, answers), session, options);
    Console.WriteLine($"   agent: {followUp.Text}");
    Console.WriteLine();
}

void Check(bool condition, string failure)
{
    if (!condition)
    {
        failures.Add(failure);
    }
}
