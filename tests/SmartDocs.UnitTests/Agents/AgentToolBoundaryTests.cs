using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Agents;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.UnitTests.Authorization;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// The <see cref="DisclosureBoundary.AgentTool"/> boundary: the retrieval tool guard refuses a
/// retrieval call that has no authorized context, and a context reaches the store through the
/// ambient scope. Tools keep returning plain <c>[Source N] {text}</c> strings.
/// </summary>
public sealed class AgentToolBoundaryTests
{
    private static readonly RetrievalResult[] Corpus =
    [
        AgentFixtures.Hit("leave", "Annual leave is 25 days.", tenant: "tenant-a"),
        AgentFixtures.Hit("salaries", "Salary bands are confidential to payroll.", tenant: "tenant-a", accessGroup: "payroll"),
        AgentFixtures.Hit("other", "Tenant B leave is 30 days.", tenant: "tenant-b"),
    ];

    [Fact]
    public async Task No_context_refuses_and_the_tool_body_is_not_called()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.VectorSearch };
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var agent = Guarded(chat, retriever, audit);

        await agent.RunAsync("How much leave do I get?");

        Assert.Equal(0, retriever.Calls);
        Assert.Contains(RetrievalToolGuardExtensions.RefusalMessage, chat.ToolResults.Single(), StringComparison.Ordinal);
        var record = Assert.Single(audit);
        Assert.False(record.Allowed);
        Assert.Equal(SmartDocsAgentTools.VectorSearch, record.ToolName);
        Assert.Null(record.TenantId);
    }

    [Fact]
    public async Task A_context_from_AgentRunOptions_reaches_the_authorized_store()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.VectorSearch };
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var agent = Guarded(chat, retriever, audit);
        var context = retriever.Grant(AgentFixtures.Context(requestId: "req-run-options"));

        var response = await agent.RunAsync("How much leave do I get?", options: new AgentRunOptions().With(context));

        Assert.Equal(1, retriever.Calls);
        Assert.Same(context, Assert.Single(retriever.SeenContexts));
        var toolResult = chat.ToolResults.Single();
        Assert.Contains("Annual leave is 25 days.", toolResult, StringComparison.Ordinal);
        Assert.DoesNotContain("Tenant B", toolResult, StringComparison.Ordinal);
        Assert.DoesNotContain("Salary bands", toolResult, StringComparison.Ordinal);
        Assert.Contains("Annual leave", response.Text, StringComparison.Ordinal);
        var record = Assert.Single(audit);
        Assert.True(record.Allowed);
        Assert.Equal(("req-run-options", "tenant-a", "g-1"), (record.RequestId, record.TenantId, record.IndexGeneration));
        Assert.Null(new AmbientRetrievalContextAccessor().Current);
    }

    [Fact]
    public async Task The_ambient_context_is_used_when_the_host_already_began_a_scope()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.VectorSearch };
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var agent = Guarded(chat, retriever, new ConcurrentQueue<AgentToolAuditRecord>());
        var context = retriever.Grant(AgentFixtures.Context(requestId: "req-ambient", groups: "payroll"));

        using (AmbientRetrievalContextAccessor.Begin(context))
        {
            await agent.RunAsync("What are the salary bands?");
        }

        Assert.Same(context, Assert.Single(retriever.SeenContexts));
        Assert.Contains("Salary bands", chat.ToolResults.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_revoked_group_is_served_inside_the_TTL_denied_after_it_and_denied_at_once_on_a_new_request()
    {
        // The full DisclosureGuard caches entitlements for its TTL (the revocation SLA). A run
        // that still holds the pre-revocation context is served inside the TTL and denied after
        // it; a new request is built from the source by the scope factory and denied at once.
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var ttl = TimeSpan.FromSeconds(30);
        var world = new AuthorizationWorld(ttl, time);
        world.Entitlements.Set("contoso-demo", "demo-user",
            new Entitlements(new SecurityContext("Confidential"), ImmutableHashSet.Create(StringComparer.Ordinal, "payroll")));
        var scopes = new DemoRetrievalScopeFactory(world.Entitlements,
            new InMemoryActiveGenerationPointer(new ActiveGeneration(AuthorizationWorld.Generation, AuthorizationWorld.PhysicalIndex, "1")));
        var retriever = new AuthorizedStoreRetriever(world,
            AgentFixtures.Hit("salaries", "Salary bands are confidential to payroll.", tenant: "contoso-demo", accessGroup: "payroll"));
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.VectorSearch };
        var agent = Guarded(chat, retriever, new ConcurrentQueue<AgentToolAuditRecord>());

        await using (await scopes.BeginAsync(principal: null, "req-long"))
        {
            await agent.RunAsync("What are the salary bands?");
            world.Entitlements.Revoke("contoso-demo", "demo-user", "payroll");

            time.Advance(ttl - TimeSpan.FromSeconds(1));
            await agent.RunAsync("What are the salary bands?");   // inside the TTL: still served

            time.Advance(TimeSpan.FromSeconds(2));
            await agent.RunAsync("What are the salary bands?");   // past the TTL: denied
        }
        await using (await scopes.BeginAsync(principal: null, "req-new"))
        {
            await agent.RunAsync("What are the salary bands?");   // a new request: denied at once
        }

        var results = chat.ToolResults.ToList();
        Assert.Equal(4, results.Count);
        Assert.Contains("Salary bands", results[0], StringComparison.Ordinal);
        Assert.Contains("Salary bands", results[1], StringComparison.Ordinal);
        Assert.DoesNotContain("Salary bands", results[2], StringComparison.Ordinal);
        Assert.DoesNotContain("Salary bands", results[3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_tool_output_string_contains_no_tenant_id_or_access_group()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.VectorSearch };
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var agent = Guarded(chat, retriever, new ConcurrentQueue<AgentToolAuditRecord>());

        await agent.RunAsync("Salary bands?", options: new AgentRunOptions().With(retriever.Grant(AgentFixtures.Context(groups: "payroll"))));

        var toolResult = chat.ToolResults.Single();
        Assert.Contains("[Source 1]", toolResult, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-a", toolResult, StringComparison.Ordinal);
        Assert.DoesNotContain("payroll", toolResult.Replace("confidential to payroll", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-a", chat.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_guard_a_run_options_context_still_reaches_the_store()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.VectorSearch };
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var agent = SmartDocsAgent.Create(chat, retriever);

        await agent.RunAsync("How much leave?", options: new AgentRunOptions().With(retriever.Grant(AgentFixtures.Context())));

        Assert.Equal(1, retriever.Calls);
        Assert.Contains("Annual leave", chat.ToolResults.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_run_options_context_is_stripped_from_ChatOptions_before_the_provider_sees_it()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.VectorSearch };
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var agent = Guarded(chat, retriever, new ConcurrentQueue<AgentToolAuditRecord>());
        var options = new AgentRunOptions { AdditionalProperties = new() { ["host.trace"] = "t-1" } }.With(retriever.Grant(AgentFixtures.Context()));

        await agent.RunAsync("How much leave?", options: options);

        // The tool still ran under the context, but no request carried it to the model provider.
        Assert.Equal(1, retriever.Calls);
        Assert.Equal(2, chat.Options.Count);
        Assert.All(chat.Options, o =>
        {
            Assert.False(o?.AdditionalProperties?.ContainsKey(RetrievalContextRunOptions.Key) ?? false);
            Assert.DoesNotContain(o?.AdditionalProperties?.Values ?? [], v => v is RetrievalContext);
        });
        Assert.NotNull(RetrievalContextRunOptions.TryGet(options));
    }

    [Fact]
    public async Task A_hand_built_agent_strips_the_context_with_UseRetrievalContextStripping()
    {
        var chat = new ScriptedToolCallingChatClient();
        var agent = new ChatClientAgent(chat.AsBuilder().UseRetrievalContextStripping().Build(), instructions: "test");
        var chatOptions = new ChatOptions { AdditionalProperties = new() { [RetrievalContextRunOptions.Key] = AgentFixtures.Context(), ["keep"] = 1 } };

        await agent.RunAsync("hello", options: new ChatClientAgentRunOptions(chatOptions));

        var seen = Assert.Single(chat.Options);
        Assert.False(seen!.AdditionalProperties!.ContainsKey(RetrievalContextRunOptions.Key));
        Assert.Equal(1, seen.AdditionalProperties["keep"]);
        Assert.True(chatOptions.AdditionalProperties.ContainsKey(RetrievalContextRunOptions.Key), "the caller's options are never modified");
    }

    [Fact]
    public async Task RunWithInjectedChunksAsync_with_a_context_preloads_and_searches_as_that_caller()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.VectorSearch };
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var agent = SmartDocsAgent.Create(chat, retriever);
        var context = retriever.Grant(AgentFixtures.Context(requestId: "req-injected"));

        var answer = await SmartDocsAgent.RunWithInjectedChunksAsync(
            agent, "How much leave do I get?", new ChunkInjectorOptions(retriever, TopK: 3), context);

        // Once for the preamble, once for the model's tool call: both under the caller's context.
        Assert.Equal([context, context], retriever.SeenContexts);
        Assert.Contains("Annual leave is 25 days.", chat.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Tenant B", chat.AllText, StringComparison.Ordinal);
        Assert.Contains("Annual leave", answer, StringComparison.Ordinal);
        Assert.Null(new AmbientRetrievalContextAccessor().Current);
    }

    [Fact]
    public async Task A_non_retrieval_tool_is_not_guarded()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = SmartDocsAgentTools.WebSearch };
        chat.ToolArguments.Remove("topK");
        var web = new AuthorizedStoreRetriever();
        var audit = new ConcurrentQueue<AgentToolAuditRecord>();
        var agent = SmartDocsAgent.Create(chat, new AuthorizedStoreRetriever(Corpus), webRetriever: new PublicWeb())
            .AsBuilder().UseRetrievalToolGuard((r, _) => { audit.Enqueue(r); return ValueTask.CompletedTask; }).Build();

        await agent.RunAsync("Any news?");

        Assert.Empty(audit);
        Assert.Contains("[Web 1] public page", chat.ToolResults.Single(), StringComparison.Ordinal);
        Assert.Equal(0, web.Calls);
    }

    [Fact]
    public void RunOptions_With_copies_and_TryGet_reads_the_context()
    {
        var original = new AgentRunOptions();
        var context = AgentFixtures.Context();

        var copy = original.With(context);

        Assert.NotSame(original, copy);
        Assert.Null(RetrievalContextRunOptions.TryGet(original));
        Assert.Same(context, RetrievalContextRunOptions.TryGet(copy));
        Assert.Null(RetrievalContextRunOptions.TryGet(null));
    }

    private static AIAgent Guarded(ScriptedToolCallingChatClient chat, AuthorizedStoreRetriever retriever, ConcurrentQueue<AgentToolAuditRecord> audit) =>
        SmartDocsAgent.Create(chat, retriever)
            .AsBuilder()
            .UseRetrievalToolGuard((record, _) =>
            {
                audit.Enqueue(record);
                return ValueTask.CompletedTask;
            })
            .Build();

    private sealed class PublicWeb : SmartDocs.Core.Abstractions.IRetriever
    {
        public string Strategy => "web";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([AgentFixtures.Hit("web", "public page", tenant: null)]);
    }
}
