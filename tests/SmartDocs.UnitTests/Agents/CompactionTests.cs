// CompactionProvider and SmartDocsCompaction are [Experimental("MAAI001")]; this file tests the SmartDocs wrapper.
#pragma warning disable MAAI001

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Agents.Context;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// <see cref="SmartDocsCompaction"/> keeps a long conversation inside the context window
/// and never separates a tool call from its result.
/// </summary>
public sealed class CompactionTests
{
    private const int MaxContextWindowTokens = 4_000;
    private const int MaxOutputTokens = 500;

    [Fact]
    public async Task A_long_conversation_stays_under_budget_and_keeps_tool_pairs_together()
    {
        var chat = new ScriptedToolCallingChatClient { ToolName = "lookup" };
        chat.ToolArguments.Clear();
        chat.ToolArguments["topic"] = "policy";
        var lookup = AIFunctionFactory.Create((string topic) => Words("evidence", 300), name: "lookup");
        var agent = new ChatClientAgent(chat, new ChatClientAgentOptions
        {
            ChatOptions = new ChatOptions { Tools = [lookup] },
            AIContextProviders = [SmartDocsCompaction.Create(MaxContextWindowTokens, MaxOutputTokens)],
        });
        var session = await agent.CreateSessionAsync();

        const int turns = 20;
        for (var turn = 0; turn < turns; turn++)
        {
            await agent.RunAsync($"Question {turn}: " + Words("context", 250), session);
        }

        var last = chat.Requests.Last();
        // Without compaction the last request would carry all 20 turns (user, call, result, answer each).
        Assert.True(last.Count < turns * 4, $"expected compaction, got {last.Count} messages");
        Assert.True(EstimatedTokens(last) <= MaxContextWindowTokens - MaxOutputTokens,
            $"estimated {EstimatedTokens(last)} tokens forwarded");
        foreach (var request in chat.Requests)
        {
            var calls = request.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);
            var results = request.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);
            Assert.True(calls.SetEquals(results), "a tool call and its result are kept or dropped together");
        }
        Assert.Contains($"Question {turns - 1}:", last.Last(m => m.Role == ChatRole.User).Text, StringComparison.Ordinal);
    }

    private static string Words(string word, int count) => string.Join(' ', Enumerable.Repeat(word, count));

    // A deliberately generous estimate (4 characters per token, plus a per-message overhead).
    private static int EstimatedTokens(IEnumerable<ChatMessage> messages) =>
        messages.Sum(m => 4 + m.Contents.Sum(c => c switch
        {
            TextContent t => t.Text.Length,
            FunctionResultContent r => r.Result?.ToString()?.Length ?? 0,
            FunctionCallContent f => f.Name.Length + 32,
            _ => 0,
        }) / 4);
}
