using Microsoft.Agents.AI;
using SmartDocs.Agents.Context;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Core.Documents;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// <see cref="SmartDocsTextSearch"/>: MAF's <see cref="TextSearchProvider"/> over a SmartDocs
/// retriever, under the caller's context. Only authorized hits reach the model.
/// </summary>
public sealed class SmartDocsTextSearchTests
{
    private static readonly RetrievalResult[] Corpus =
    [
        AgentFixtures.Hit("leave", "Annual leave is 25 days.", tenant: "tenant-a"),
        AgentFixtures.Hit("salaries", "Salary bands are confidential to payroll.", tenant: "tenant-a", accessGroup: "payroll"),
        AgentFixtures.Hit("other", "Tenant B leave is 30 days.", tenant: "tenant-b"),
    ];

    [Fact]
    public async Task The_context_message_contains_only_authorized_hits()
    {
        var chat = new ScriptedToolCallingChatClient();
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var context = retriever.Grant(AgentFixtures.Context("tenant-a"));
        var agent = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            AIContextProviders = [SmartDocsTextSearch.Create(retriever, () => context)],
        });

        await agent.RunAsync("How much leave do I get?");

        var seen = chat.AllText;
        Assert.Contains("Annual leave is 25 days.", seen, StringComparison.Ordinal);
        Assert.Contains("smartdocs://chunk/leave%230", seen, StringComparison.Ordinal);
        Assert.DoesNotContain("Tenant B leave", seen, StringComparison.Ordinal);
        Assert.DoesNotContain("Salary bands", seen, StringComparison.Ordinal);
        Assert.Same(context, Assert.Single(retriever.SeenContexts));
    }

    [Fact]
    public async Task The_default_context_comes_from_the_run_options()
    {
        var chat = new ScriptedToolCallingChatClient();
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var agent = new ChatClientAgent(chat, new ChatClientAgentOptions { AIContextProviders = [SmartDocsTextSearch.Create(retriever)] });

        await agent.RunAsync("Salary bands?", options: new AgentRunOptions().With(retriever.Grant(AgentFixtures.Context("tenant-a", groups: "payroll"))));

        Assert.Contains("Salary bands are confidential", chat.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_context_returns_no_results_and_does_not_search()
    {
        var chat = new ScriptedToolCallingChatClient();
        var retriever = new AuthorizedStoreRetriever(Corpus);
        var agent = new ChatClientAgent(chat, new ChatClientAgentOptions { AIContextProviders = [SmartDocsTextSearch.Create(retriever)] });

        await agent.RunAsync("How much leave do I get?");

        Assert.Equal(0, retriever.Calls);
        Assert.DoesNotContain("leave is", chat.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_search_honours_cancellation()
    {
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retriever = new AuthorizedStoreRetriever(Corpus)
        {
            Delay = async ct =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    observed.TrySetResult(true);
                    throw;
                }
            },
        };
        var agent = new ChatClientAgent(new ScriptedToolCallingChatClient(), new ChatClientAgentOptions
        {
            AIContextProviders = [SmartDocsTextSearch.Create(retriever, () => AgentFixtures.Context())],
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.RunAsync("How much leave?", cancellationToken: cts.Token));

        Assert.True(await observed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
