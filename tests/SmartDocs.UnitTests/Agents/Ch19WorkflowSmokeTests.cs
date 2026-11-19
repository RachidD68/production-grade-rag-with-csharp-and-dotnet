using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RagInDotNet.Samples.Ch19_MultiAgentOrchestration;
using SmartDocs.Agents;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Core.Authorization;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// Smoke test for the Chapter-19 multi-agent orchestration sample: the
/// <see cref="Orchestration"/> graph builds with the real MAF Workflows edge
/// API and runs one query end-to-end against the offline corpus, emitting the four
/// agent-step events in order. Fully offline (FNV embedder + in-memory store +
/// deterministic stub chat client).
/// </summary>
public sealed class Ch19WorkflowSmokeTests
{
    [Fact]
    public void Workflow_builds_with_the_four_agent_pipeline_shape()
    {
        var (_, retriever) = BuildOfflineStack();
        var chat = new RagInDotNet.Samples.Ch19_MultiAgentOrchestration.StubChatClient(retriever);
        var agents = Orchestration.BuildAgents(chat);
        var workflow = Orchestration.BuildWorkflow(agents);

        // Graph-shape assertion: exactly four executors, starting at the researcher.
        var executors = workflow.ReflectExecutors().Keys.ToList();
        Assert.Equal(4, executors.Count);
        Assert.StartsWith("researcher", workflow.StartExecutorId, StringComparison.Ordinal);
        Assert.Contains(executors, e => e.StartsWith("analyst", StringComparison.Ordinal));
        Assert.Contains(executors, e => e.StartsWith("fact_checker", StringComparison.Ordinal));
        Assert.Contains(executors, e => e.StartsWith("writer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Workflow_runs_one_query_end_to_end_and_emits_the_four_step_events()
    {
        var (_, retriever) = BuildOfflineStack();
        var chat = new RagInDotNet.Samples.Ch19_MultiAgentOrchestration.StubChatClient(retriever);
        var agents = Orchestration.BuildAgents(chat);
        var workflow = Orchestration.BuildWorkflow(agents);

        var steps = new List<string>();
        var answer = await Orchestration.RunAsync(
            workflow,
            "How many days a week can I work from home?",
            onStep: (step, _) => steps.Add(step));

        Assert.Equal(
            ["researcher.searching", "analyst.extracting", "fact-checker.verifying", "writer.composing"],
            steps);
        Assert.False(string.IsNullOrWhiteSpace(answer));
        Assert.Contains("[Source 1]", answer, StringComparison.Ordinal);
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
        var retriever = new ContextFilteringRetriever(TenantCorpus);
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
        var retriever = new ContextFilteringRetriever(TenantCorpus);
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var workflow = new MultiAgentWorkflow(chat, retriever, maxLoops: 1, audit: Record(audit));
        var context = AgentFixtures.Context(requestId: "req-seq");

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
        var retriever = new ContextFilteringRetriever(TenantCorpus);
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var workflow = new MultiAgentWorkflow(chat, retriever, audit: Record(audit));

        var answer = await workflow.RunAgentsAsToolsAsync("How much leave do I get?", AgentFixtures.Context(requestId: "req-manager"));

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

    private static (InMemoryVectorStore Store, DenseRetriever Retriever) BuildOfflineStack()
    {
        var chunks = Corpus.Build();
        IEmbeddingGenerator<string, Embedding<float>> embedder = new BagOfWordsEmbeddingGenerator();
        var embeddingService = new EmbeddingService(
            embedder, "bag-of-words-256", 256, NullLogger<EmbeddingService>.Instance);

        var store = new InMemoryVectorStore("ch19-smoke");
        store.EnsureCollectionExistsAsync().GetAwaiter().GetResult();
        foreach (var chunk in chunks)
        {
            var embedded = embeddingService.EmbedAsync(chunk).GetAwaiter().GetResult();
            store.UpsertAsync([embedded]).GetAwaiter().GetResult();
        }
        return (store, new DenseRetriever(embeddingService, store));
    }
}
