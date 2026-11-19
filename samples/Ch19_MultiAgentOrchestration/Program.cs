// Ch 19 — Multi-agent orchestration with the MAF Workflows graph API
//
// A Researcher → Analyst → FactChecker → Writer graph, wired with the real
// WorkflowBuilder edge API and AI-agents-as-executors, run end-to-end against an
// offline ~150-chunk SmartDocs corpus that two tenants share. The four agents reuse
// the specialist instructions from SmartDocs.Agents.MultiAgentWorkflow; here the
// framework owns the topology (an explicit typed graph) instead of an LLM manager.
//
// What the sample adds on top of the graph:
//   1. Authorization: the corpus is read through AuthorizedVectorStore, and the
//      researcher's vector_search tool runs behind UseRetrievalToolGuard. Each run
//      carries the caller's RetrievalContext; with none, the search is refused.
//   2. Reuse: ReusableResearchWorkflow builds one workflow per run, so the same agents
//      serve two tenants concurrently without leaking evidence between them.
//   3. Sessions: a research assistant's session is saved per (tenant, subject) with
//      SmartDocsSessionKeys + InMemoryPartitionedAgentSessionStore, and erased by subject.
//   4. Compaction: SmartDocsCompaction keeps a 24-turn conversation inside the window.
//   5. Telemetry: every agent reports to OpenTelemetry under "SmartDocs.Agents".
//
// Fully offline and deterministic: a bag-of-words FNV embedder + the in-memory
// vector store + a role-scripted chat client. No model, no API key.
//
// Run: dotnet run --project samples/Ch19_MultiAgentOrchestration

using System.Collections.Concurrent;
using System.Diagnostics;
using RagInDotNet.Samples.Ch19_MultiAgentOrchestration;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Agents.Telemetry;
using SmartDocs.Agents.Workflows;

Console.WriteLine("=== Ch19: Multi-agent orchestration — Researcher → Analyst → FactChecker → Writer ===");
Console.WriteLine();

// --- Telemetry: listen to the SmartDocs agents' activity source. ---------------
var activities = new ConcurrentQueue<Activity>();
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == SmartDocsAgentTelemetry.SourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    ActivityStopped = activities.Enqueue,
};
ActivitySource.AddActivityListener(listener);

// --- Offline corpus + dense retriever over the authorized store. -------------
var index = await OfflineIndex.BuildAsync().ConfigureAwait(false);
Console.WriteLine(
    $"Corpus: {index.ChunkCount} chunks across {index.DocumentCount} documents, {index.TenantCount} tenants, one index.");
Console.WriteLine();

// --- Build the agents and the workflow graph. ---------------------------------
var audit = new ConcurrentQueue<AgentToolAuditRecord>();
var chat = new RoleScriptedChatClient();
var agents = Orchestration.BuildAgents(chat, index.Retriever, (record, _) =>
{
    audit.Enqueue(record);
    return ValueTask.CompletedTask;
});
var workflow = Orchestration.BuildWorkflow(agents);

Console.WriteLine($"Graph start executor: {workflow.StartExecutorId}");
Console.WriteLine($"Executors: {string.Join(" -> ", workflow.ReflectExecutors().Keys.Select(ShortId))}");
Console.WriteLine();

// --- 1. Run one question end-to-end as a Contoso caller. ----------------------
var question = args.Length > 0 ? string.Join(' ', args) : "How many days a week can I work from home?";
Console.WriteLine($"Question: {question}");
Console.WriteLine();
Console.WriteLine("Agent steps (contoso/ana):");

var finalAnswer = await Orchestration.RunAsync(
    workflow,
    question,
    Callers.For(Callers.Contoso, "ana", "req-ch19-1"),
    onStep: (step, text) => Console.WriteLine($"  [{step}] {Truncate(text)}"))
    .ConfigureAwait(false);

Console.WriteLine();
Console.WriteLine("Final answer:");
Console.WriteLine($"  {finalAnswer}");
Console.WriteLine();

// --- The same graph with no context: the guard refuses the search. ------------
var refused = await Orchestration.RunAsync(workflow, question, context: null).ConfigureAwait(false);
Console.WriteLine("Same question with no RetrievalContext:");
Console.WriteLine($"  {refused}");
Console.WriteLine();

Console.WriteLine("Guarded searches (audit):");
foreach (var record in audit)
{
    var outcome = record.Allowed ? "allowed" : "denied ";
    Console.WriteLine($"  {record.ToolName,-14} {outcome} request={record.RequestId ?? "-"} tenant={record.TenantId ?? "-"} generation={record.IndexGeneration ?? "-"}");
}
Console.WriteLine();

// --- 2. Reuse: one ReusableResearchWorkflow, two tenants at once. -------------
var research = new ReusableResearchWorkflow(agents);
var answers = await Task.WhenAll(
    research.RunAsync(question, Callers.For(Callers.Contoso, "ana", "req-ch19-c")),
    research.RunAsync(question, Callers.For(Callers.Fabrikam, "ben", "req-ch19-f"))).ConfigureAwait(false);
Console.WriteLine("ReusableResearchWorkflow, two concurrent runs:");
Console.WriteLine($"  contoso : {answers[0]}");
Console.WriteLine($"  fabrikam: {answers[1]}");
Console.WriteLine();

// --- 3. Sessions: partitioned by tenant and subject, erased by subject. -------
var assistantChat = new RoleScriptedChatClient();
var assistant = Conversation.BuildAssistant(assistantChat, index.Retriever);
var sessions = await Conversation.RunSessionsAsync(
    assistant,
    assistantChat,
    owner: Callers.For(Callers.Contoso, "ana", "req-ch19-s1"),
    otherTenant: Callers.For(Callers.Fabrikam, "ana", "req-ch19-s2"),
    otherSubject: Callers.For(Callers.Contoso, "carl", "req-ch19-s3")).ConfigureAwait(false);
Console.WriteLine($"Sessions (key '{Conversation.SessionId}' partitioned by tenant + subject):");
Console.WriteLine($"  contoso/ana restores it: {sessions.RestoredForOwner} (history carried over: {sessions.HistoryCarriedOver})");
Console.WriteLine($"  fabrikam/ana, same id  : {sessions.OtherTenantSeesIt}");
Console.WriteLine($"  contoso/carl, same id  : {sessions.OtherSubjectSeesIt}");
Console.WriteLine($"  erase contoso/ana      : {sessions.ErasedForOwner} deleted, {sessions.RemainingForOwner} left");
Console.WriteLine();

// --- 4. Compaction: a long conversation stays inside the window. --------------
var compaction = await Conversation.RunLongConversationAsync(
    assistant, assistantChat, Callers.For(Callers.Contoso, "ana", "req-ch19-long"), turns: 24).ConfigureAwait(false);
Console.WriteLine($"Compaction (window {Conversation.MaxContextWindowTokens} tokens, output {Conversation.MaxOutputTokens}):");
Console.WriteLine($"  turn {compaction.Turns}: {compaction.LastRequestMessages} messages forwarded (≈{compaction.LastRequestEstimatedTokens} tokens), " +
    $"{compaction.UncompactedLastRequestMessages} without compaction; tool pairs intact: {compaction.ToolPairsIntact}");
Console.WriteLine();

// --- 5. Telemetry. -------------------------------------------------------------
// Span names are printed as observed, with the per-agent id suffix "(<32 hex>)" removed.
var names = activities
    .Select(a => WithoutAgentId(a.DisplayName))
    .Distinct(StringComparer.Ordinal)
    .Order(StringComparer.Ordinal)
    .ToList();
var contentInSpans = activities.Any(a =>
    a.TagObjects.Any(t => t.Value?.ToString()?.Contains(question, StringComparison.Ordinal) == true));
Console.WriteLine($"Telemetry: {activities.Count} activities from '{SmartDocsAgentTelemetry.SourceName}'; question text in span tags: {(contentInSpans ? "yes" : "no")}.");
foreach (var name in names)
{
    Console.WriteLine($"  {name}");
}
return 0;

static string ShortId(string id)
{
    // Executor ids are "<agent-name>_<guid>"; drop the trailing 32-hex-char suffix.
    var lastUnderscore = id.LastIndexOf('_');
    return lastUnderscore > 0 && id.Length - lastUnderscore - 1 == 32
        ? id[..lastUnderscore]
        : id;
}

static string Truncate(string text)
{
    var line = text.ReplaceLineEndings(" ").Trim();
    return line.Length > 120 ? line[..120] + "…" : line;
}

static string WithoutAgentId(string spanName)
{
    // Agent span names end in "(<32-hex-char agent id>)"; drop it.
    var open = spanName.LastIndexOf('(');
    return open > 0 && spanName.EndsWith(')') && spanName.Length - open - 2 == 32
        ? spanName[..open]
        : spanName;
}
