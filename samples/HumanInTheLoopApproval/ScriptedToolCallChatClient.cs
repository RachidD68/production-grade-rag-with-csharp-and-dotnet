using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace RagInDotNet.Samples.Ch23_HumanInTheLoopApproval;

/// <summary>
/// The offline model of the sample. On a user turn that starts with <c>Read</c>,
/// <c>Tag</c> or <c>Delete</c> it calls the matching tool on <c>fin-q3</c>; once the last
/// message carries a tool result it answers with that result. Any other turn gets a
/// plain answer. No network and no key.
/// </summary>
internal sealed class ScriptedToolCallChatClient : IChatClient
{
    private int _callIds;

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var last = messages.Last();
        if (last.Contents.OfType<FunctionResultContent>().LastOrDefault() is { } result)
        {
            return Reply(new ChatMessage(ChatRole.Assistant, result.Result?.ToString() ?? "Done."));
        }

        var tool = last.Role == ChatRole.User ? ToolFor(last.Text) : null;
        if (tool is null)
        {
            return Reply(new ChatMessage(ChatRole.Assistant, "I can read, tag or delete a document."));
        }

        var call = new FunctionCallContent(
            "call-" + Interlocked.Increment(ref _callIds),
            tool,
            new Dictionary<string, object?> { ["documentId"] = "fin-q3" });
        return Reply(new ChatMessage(ChatRole.Assistant, [call]));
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
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to dispose.
    }

    private static string? ToolFor(string text) =>
        text.StartsWith("Read", StringComparison.Ordinal) ? DocOps.ReadTool
        : text.StartsWith("Tag", StringComparison.Ordinal) ? DocOps.TagTool
        : text.StartsWith("Delete", StringComparison.Ordinal) ? DocOps.DeleteTool
        : null;

    private static Task<ChatResponse> Reply(ChatMessage message) => Task.FromResult(new ChatResponse(message));
}
