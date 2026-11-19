using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using SmartDocs.Agents;

namespace RagInDotNet.Samples.Ch19_MultiAgentOrchestration;

/// <summary>
/// Deterministic, offline <see cref="IChatClient"/> for the orchestration sample.
/// It routes on the <c>ROLE:</c> marker each agent puts at the front of its
/// instructions (delivered through <see cref="ChatOptions.Instructions"/>) so every
/// agent produces distinct, plausible output with no model or API key.
///
/// <para>
/// The researcher and the assistant do not retrieve by themselves: like a real model,
/// they ask for the <see cref="SmartDocsAgentTools.VectorSearch"/> tool, and the agent's
/// function-invocation pipeline runs it, through the retrieval tool guard and the
/// authorized store. Once the tool result comes back they quote it. The remaining
/// steps are pure string transforms over the upstream output.
/// </para>
/// </summary>
public sealed class RoleScriptedChatClient : IChatClient
{
    private int _callIds;

    /// <summary>Every request the assistant role received on a user turn, in order.</summary>
    public ConcurrentQueue<IReadOnlyList<ChatMessage>> AssistantRequests { get; } = new();

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var reply = Respond([.. messages], options);
        return Task.FromResult(new ChatResponse(reply));
    }

    /// <inheritdoc />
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

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to dispose.
    }

    private ChatMessage Respond(List<ChatMessage> list, ChatOptions? options)
    {
        // Instructions arrive via ChatOptions.Instructions (not as a system message);
        // fall back to any system message for robustness.
        var role = options?.Instructions ?? string.Empty;
        if (role.Length == 0)
        {
            role = string.Join("\n", list.Where(m => m.Role == ChatRole.System).Select(m => m.Text));
        }

        // The text messages of the conversation, oldest first. The most recent is the
        // immediate upstream output (or the question, for the first agent).
        var texts = list
            .Where(m => m.Role != ChatRole.System && m.Role != ChatRole.Tool)
            .Select(m => m.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        var inbound = texts.Count > 0 ? texts[^1] : string.Empty;
        var toolResult = list.Count > 0
            ? list[^1].Contents.OfType<FunctionResultContent>().LastOrDefault()
            : null;

        if (role.Contains("ROLE:researcher", StringComparison.Ordinal))
        {
            if (toolResult is not null)
            {
                var quotes = toolResult.Result?.ToString() ?? string.Empty;
                return Text(quotes.Contains("[Source", StringComparison.Ordinal) ? "Evidence:\n" + quotes : "No evidence found.");
            }
            return SearchCall(FirstLine(inbound));
        }

        if (role.Contains("ROLE:assistant", StringComparison.Ordinal))
        {
            if (toolResult is not null)
            {
                return Text("Answer: " + FirstSourceLine(toolResult.Result?.ToString() ?? string.Empty));
            }
            AssistantRequests.Enqueue(list);
            return SearchCall(FirstLine(inbound));
        }

        if (role.Contains("ROLE:analyst", StringComparison.Ordinal))
        {
            return Text(inbound.Contains("[Source", StringComparison.Ordinal)
                ? $"Draft answer: {FirstSourceLine(inbound)}"
                : "Draft answer: I don't know based on the available sources.");
        }

        if (role.Contains("ROLE:fact-checker", StringComparison.Ordinal))
        {
            return Text("Verification: every sentence SUPPORTED by [Source 1].");
        }

        if (role.Contains("ROLE:writer", StringComparison.Ordinal))
        {
            // The fact-checker's verdict is the most recent message; recover the
            // analyst's draft from earlier in the forwarded conversation.
            var draftLine = texts.LastOrDefault(t => t.Contains("Draft answer:", StringComparison.Ordinal)) ?? inbound;
            var draft = draftLine.Replace("Draft answer: ", string.Empty, StringComparison.Ordinal).Trim();
            return Text(draft.Length > 0 ? draft : "I don't know based on the available sources.");
        }

        return Text(FirstLine(inbound));
    }

    private ChatMessage SearchCall(string query) =>
        new(ChatRole.Assistant,
        [
            new FunctionCallContent(
                "search-" + Interlocked.Increment(ref _callIds),
                SmartDocsAgentTools.VectorSearch,
                new Dictionary<string, object?> { ["query"] = query, ["topK"] = 3 }),
        ]);

    private static ChatMessage Text(string text) => new(ChatRole.Assistant, text);

    private static string FirstSourceLine(string text)
    {
        var sourceLine = text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Contains("[Source", StringComparison.Ordinal));
        return sourceLine ?? FirstLine(text);
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "the question";
        }
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Length > 0) ?? text.Trim();
        return line.Length > 240 ? line[..240] : line;
    }
}
