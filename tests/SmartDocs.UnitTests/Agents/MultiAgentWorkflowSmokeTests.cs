using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using RagInDotNet.Samples.MultiAgentOrchestration;
using SmartDocs.Agents;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Agents.Telemetry;
using SmartDocs.Core.Authorization;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// Smoke tests for the Chapter-19 multi-agent orchestration sample: the
/// <see cref="Orchestration"/> graph builds with the real MAF Workflows edge API and runs
/// one query end-to-end, under the caller's <see cref="RetrievalContext"/>, against an
/// offline two-tenant corpus behind <c>AuthorizedVectorStore</c>; the researcher's search
/// is guarded; the reusable workflow serves two tenants at once; sessions are partitioned
/// and erasable; compaction keeps the assistant under budget. Also the
/// <see cref="MultiAgentWorkflow"/> guard tests. Fully offline.
/// </summary>
public sealed class MultiAgentWorkflowSmokeTests
{
    private const string Question = "How many days a week can I work from home?";

    [Fact]
    public async Task Workflow_builds_with_the_four_agent_pipeline_shape()
    {
        var index = await OfflineIndex.BuildAsync();
        var agents = Orchestration.BuildAgents(new RoleScriptedChatClient(), index.Retriever);
        var workflow = Orchestration.BuildWorkflow(agents);

        // Graph-shape assertion: exactly four executors, starting at the researcher.
        var executors = workflow.ReflectExecutors().Keys.ToList();
        Assert.Equal(4, executors.Count);
        Assert.StartsWith("researcher", workflow.StartExecutorId, StringComparison.Ordinal);
        Assert.Contains(executors, e => e.StartsWith("analyst", StringComparison.Ordinal));
        Assert.Contains(executors, e => e.StartsWith("fact_checker", StringComparison.Ordinal));
        Assert.Contains(executors, e => e.StartsWith("writer", StringComparison.Ordinal));
        Assert.Equal(2, index.TenantCount);
    }

    [Fact]
    public async Task Workflow_runs_one_query_end_to_end_under_the_callers_context_and_emits_the_four_step_events()
    {
        var index = await OfflineIndex.BuildAsync();
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var agents = Orchestration.BuildAgents(new RoleScriptedChatClient(), index.Retriever, Record(audit));
        var workflow = Orchestration.BuildWorkflow(agents);

        var steps = new List<string>();
        var answer = await Orchestration.RunAsync(
            workflow,
            Question,
            Callers.For(Callers.Contoso, "ana", "req-graph"),
            onStep: (step, _) => steps.Add(step));

        Assert.Equal(
            ["researcher.searching", "analyst.extracting", "fact-checker.verifying", "writer.composing"],
            steps);
        Assert.Contains("[Source 1]", answer, StringComparison.Ordinal);
        Assert.Contains("three days", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("Fabrikam", answer, StringComparison.Ordinal);
        var record = Assert.Single(audit);
        Assert.True(record.Allowed);
        Assert.Equal(("req-graph", Callers.Contoso), (record.RequestId, record.TenantId));
        Assert.Null(new AmbientRetrievalContextAccessor().Current);
    }

    [Fact]
    public async Task Workflow_without_a_context_has_its_search_refused_and_cites_nothing()
    {
        var index = await OfflineIndex.BuildAsync();
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var workflow = Orchestration.BuildWorkflow(Orchestration.BuildAgents(new RoleScriptedChatClient(), index.Retriever, Record(audit)));

        var answer = await Orchestration.RunAsync(workflow, Question, context: null);

        Assert.DoesNotContain("[Source", answer, StringComparison.Ordinal);
        Assert.False(Assert.Single(audit).Allowed);
    }

    [Fact]
    public async Task Reusable_workflow_serves_two_tenants_concurrently_without_leaking()
    {
        var index = await OfflineIndex.BuildAsync();
        var research = new SmartDocs.Agents.Workflows.ReusableResearchWorkflow(
            Orchestration.BuildAgents(new RoleScriptedChatClient(), index.Retriever));

        var answers = await Task.WhenAll(
            research.RunAsync(Question, Callers.For(Callers.Contoso, "ana", "req-c")),
            research.RunAsync(Question, Callers.For(Callers.Fabrikam, "ben", "req-f")));

        Assert.Contains("three days", answers[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Fabrikam", answers[0], StringComparison.Ordinal);
        Assert.Contains("Fabrikam", answers[1], StringComparison.Ordinal);
        Assert.DoesNotContain("three days", answers[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sessions_are_partitioned_by_tenant_and_subject_and_erased_by_subject()
    {
        var index = await OfflineIndex.BuildAsync();
        var chat = new RoleScriptedChatClient();
        var assistant = Conversation.BuildAssistant(chat, index.Retriever);

        var report = await Conversation.RunSessionsAsync(
            assistant,
            chat,
            owner: Callers.For(Callers.Contoso, "ana", "req-s1"),
            otherTenant: Callers.For(Callers.Fabrikam, "ana", "req-s2"),
            otherSubject: Callers.For(Callers.Contoso, "carl", "req-s3"));

        Assert.True(report.RestoredForOwner);
        Assert.True(report.HistoryCarriedOver);
        Assert.False(report.OtherTenantSeesIt);
        Assert.False(report.OtherSubjectSeesIt);
        Assert.Equal(1, report.ErasedForOwner);
        Assert.Equal(0, report.RemainingForOwner);
    }

    [Fact]
    public async Task Compaction_keeps_a_long_conversation_under_budget()
    {
        var index = await OfflineIndex.BuildAsync();
        var chat = new RoleScriptedChatClient();
        var assistant = Conversation.BuildAssistant(chat, index.Retriever);

        var report = await Conversation.RunLongConversationAsync(
            assistant, chat, Callers.For(Callers.Contoso, "ana", "req-long"), turns: 24);

        Assert.True(report.LastRequestMessages < report.UncompactedLastRequestMessages,
            $"expected compaction: {report.LastRequestMessages} of {report.UncompactedLastRequestMessages} messages forwarded");
        Assert.True(report.LastRequestEstimatedTokens <= Conversation.MaxContextWindowTokens - Conversation.MaxOutputTokens,
            $"estimated {report.LastRequestEstimatedTokens} tokens forwarded");
        Assert.True(report.ToolPairsIntact, "a tool call and its result are kept or dropped together");
    }

    private static readonly SmartDocs.Core.Documents.RetrievalResult[] TenantCorpus =
    [
        AgentFixtures.Hit("leave", "Annual leave is 25 days.", tenant: "tenant-a"),
        AgentFixtures.Hit("other", "Tenant B leave is 30 days.", tenant: "tenant-b"),
    ];

    [Fact]
    public async Task MultiAgentWorkflow_without_a_context_refuses_the_research_search()
    {
        var chat = new WorkerScriptChatClient();
        var retriever = new AuthorizedStoreRetriever(TenantCorpus);
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var workflow = new MultiAgentWorkflow(chat, retriever, maxLoops: 1, audit: Record(audit));

        await workflow.RunSequentialAsync("How much leave do I get?");

        Assert.Equal(0, retriever.Calls);
        Assert.Contains(RetrievalToolGuardExtensions.RefusalMessage, chat.ToolResults.Single(), StringComparison.Ordinal);
        var record = Assert.Single(audit);
        Assert.False(record.Allowed);
        Assert.Equal(SmartDocsAgentTools.VectorSearch, record.ToolName);
    }

    [Fact]
    public async Task MultiAgentWorkflow_sequential_searches_under_the_callers_context_and_audits_it()
    {
        var chat = new WorkerScriptChatClient();
        var retriever = new AuthorizedStoreRetriever(TenantCorpus);
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var workflow = new MultiAgentWorkflow(chat, retriever, maxLoops: 1, audit: Record(audit));
        var context = retriever.Grant(AgentFixtures.Context(requestId: "req-seq"));

        var answer = await workflow.RunSequentialAsync("How much leave do I get?", context);

        Assert.Same(context, Assert.Single(retriever.SeenContexts));
        Assert.Contains("Annual leave is 25 days.", chat.ToolResults.Single(), StringComparison.Ordinal);
        Assert.DoesNotContain("Tenant B", chat.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Tenant B", answer, StringComparison.Ordinal);
        var record = Assert.Single(audit);
        Assert.True(record.Allowed);
        Assert.Equal(("req-seq", "tenant-a", "g-1"), (record.RequestId, record.TenantId, record.IndexGeneration));
        Assert.Null(new AmbientRetrievalContextAccessor().Current);
    }

    [Fact]
    public async Task MultiAgentWorkflow_agents_as_tools_carries_the_context_into_the_nested_researcher()
    {
        var chat = new WorkerScriptChatClient();
        var retriever = new AuthorizedStoreRetriever(TenantCorpus);
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var workflow = new MultiAgentWorkflow(chat, retriever, audit: Record(audit));

        var answer = await workflow.RunAgentsAsToolsAsync("How much leave do I get?", retriever.Grant(AgentFixtures.Context(requestId: "req-manager")));

        Assert.Equal(1, retriever.Calls);
        Assert.Contains("Annual leave is 25 days.", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("Tenant B", answer, StringComparison.Ordinal);
        Assert.Equal("req-manager", Assert.Single(audit).RequestId);
    }

    private static Func<AgentToolAuditRecord, CancellationToken, ValueTask> Record(ConcurrentQueue<AgentToolAuditRecord> audit) =>
        (record, _) =>
        {
            audit.Enqueue(record);
            return ValueTask.CompletedTask;
        };

    /// <summary>
    /// A scripted model for <see cref="MultiAgentWorkflow"/>: an agent that holds
    /// <c>call_researcher</c> (the Manager) calls it, an agent that holds
    /// <see cref="SmartDocsAgentTools.VectorSearch"/> (the Researcher) calls it, and once a
    /// tool result is the last message the model answers <c>"answer: {result}"</c>.
    /// Agents without tools echo their input.
    /// </summary>
    private sealed class WorkerScriptChatClient : IChatClient
    {
        private int _callIds;

        public ConcurrentQueue<IReadOnlyList<ChatMessage>> Requests { get; } = new();

        public IEnumerable<string> ToolResults =>
            Requests.SelectMany(r => r).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .Where(r => r.CallId.StartsWith("search-", StringComparison.Ordinal))
                .Select(r => r.Result?.ToString() ?? string.Empty)
                .Distinct(StringComparer.Ordinal);

        public string AllText => string.Join("\n", Requests.SelectMany(r => r).Select(m => m.Text));

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            Requests.Enqueue(list);
            var last = list[^1];
            var tools = options?.Tools?.Select(t => t.Name).ToHashSet(StringComparer.Ordinal) ?? [];
            if (last.Contents.OfType<FunctionResultContent>().FirstOrDefault() is { } result)
            {
                return Answer("answer: " + result.Result);
            }
            if (tools.Contains("call_researcher"))
            {
                return Call("manager-", "call_researcher", new() { ["directive"] = last.Text });
            }
            if (tools.Contains(SmartDocsAgentTools.VectorSearch))
            {
                return Call("search-", SmartDocsAgentTools.VectorSearch, new() { ["query"] = last.Text, ["topK"] = 3 });
            }
            return Answer("ok: " + last.Text);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }

        private static Task<ChatResponse> Answer(string text) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        private Task<ChatResponse> Call(string prefix, string name, Dictionary<string, object?> arguments) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent(prefix + Interlocked.Increment(ref _callIds), name, arguments)])));
    }
}

/// <summary>
/// The MultiAgentOrchestration sample's agents emit activities under <see cref="SmartDocsAgentTelemetry.SourceName"/>.
/// Runs in the serial telemetry collection: activity listeners are process-wide.
/// </summary>
[Collection(AgentTelemetrySerial.Name)]
public sealed class MultiAgentTelemetryTests
{
    [Fact]
    public async Task A_workflow_run_emits_activities_from_the_SmartDocs_agents_source()
    {
        var index = await OfflineIndex.BuildAsync();
        var workflow = Orchestration.BuildWorkflow(Orchestration.BuildAgents(new RoleScriptedChatClient(), index.Retriever));
        var captured = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SmartDocsAgentTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        await Orchestration.RunAsync(workflow, "How many days a week can I work from home?", Callers.For(Callers.Contoso, "ana", "req-otel"));

        Assert.NotEmpty(captured);
        Assert.All(captured, a => Assert.Equal(SmartDocsAgentTelemetry.SourceName, a.Source.Name));
    }
}
