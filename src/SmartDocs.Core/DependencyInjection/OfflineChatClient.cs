using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Offline;

namespace SmartDocs.Core.DependencyInjection;

/// <summary>
/// The <see cref="Configuration.LlmProvider.Offline"/> chat client: the extractive
/// <see cref="OfflineExtractiveChatClient"/>, which answers in one piece, made streamable
/// by replaying that answer as <see cref="ChatResponseUpdate"/>s
/// (<see cref="ChatResponse.ToChatResponseUpdates"/>), so a host's streaming endpoint
/// works offline too.
/// </summary>
internal sealed class OfflineChatClient() : DelegatingChatClient(new OfflineExtractiveChatClient())
{
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToChatResponseUpdates())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return update;
        }
    }
}
