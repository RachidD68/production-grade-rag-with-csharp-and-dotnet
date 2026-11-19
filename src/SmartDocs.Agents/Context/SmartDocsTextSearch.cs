using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Agents.Context;

/// <summary>
/// MAF's official RAG pattern, <see cref="TextSearchProvider"/>, over a SmartDocs
/// <see cref="IRetriever"/>, under the caller's <see cref="RetrievalContext"/>.
/// </summary>
/// <remarks>
/// Attach the provider with <see cref="ChatClientAgentOptions.AIContextProviders"/>.
/// Beside <see cref="RetrievedChunksContextProvider"/> (chunks retrieved upstream of the
/// agent), this provider searches on every invocation (or on demand, as a tool).
/// </remarks>
public static class SmartDocsTextSearch
{
    /// <summary>
    /// Creates a <see cref="TextSearchProvider"/> whose search reads the context with
    /// <paramref name="contextProvider"/> (by default the ambient context, then the one
    /// carried on <see cref="AIAgent.CurrentRunContext"/>'s run options), begins the ambient
    /// scope, runs <paramref name="retriever"/> and maps each hit to a
    /// <see cref="TextSearchProvider.TextSearchResult"/> with <c>Text</c>,
    /// <c>SourceName = Title</c> and <c>SourceLink = "smartdocs://chunk/{ChunkId}"</c>.
    /// With no context the search returns no results (deny by default).
    /// </summary>
    /// <param name="retriever">The retriever; it reads through the authorized store under the ambient context.</param>
    /// <param name="contextProvider">Where the context comes from; the ambient / run-options context by default.</param>
    /// <param name="topK">How many hits to inject.</param>
    /// <param name="behavior">Search before every invocation, or expose a search tool.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public static TextSearchProvider Create(
        IRetriever retriever,
        Func<RetrievalContext?>? contextProvider = null,
        int topK = 5,
        TextSearchProviderOptions.TextSearchBehavior behavior = TextSearchProviderOptions.TextSearchBehavior.BeforeAIInvoke,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(retriever);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);
        var resolve = contextProvider ?? AgentRetrievalContext.Current;

        async Task<IEnumerable<TextSearchProvider.TextSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resolve() is not { } context)
            {
                return [];
            }

            using var scope = AmbientRetrievalContextAccessor.Begin(context);
            var hits = await retriever.RetrieveAsync(query, topK, cancellationToken).ConfigureAwait(false);
            return
            [
                .. hits.Select(hit => new TextSearchProvider.TextSearchResult
                {
                    Text = hit.Chunk.Text,
                    SourceName = hit.Chunk.Metadata.Title,
                    SourceLink = "smartdocs://chunk/" + Uri.EscapeDataString(hit.Chunk.ChunkId),
                }),
            ];
        }

        return new TextSearchProvider(SearchAsync, new TextSearchProviderOptions { SearchTime = behavior }, loggerFactory);
    }
}
