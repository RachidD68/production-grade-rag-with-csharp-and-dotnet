using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Abstractions;

namespace SmartDocs.Agents.Memory;

/// <summary>
/// Configuration for building the long-term memory <see cref="AIContextProvider"/>.
/// Binds cleanly from <c>IConfiguration.GetSection("SmartDocs:Memory")</c>.
/// </summary>
public sealed class SmartDocsMemoryOptions
{
    /// <summary>How many memories the provider recalls per turn.</summary>
    public int RecallTopK { get; set; } = 3;
}

/// <summary>
/// Builds the long-term memory <see cref="AIContextProvider"/> the SmartDocs agent
/// attaches via <see cref="ChatClientAgentOptions.AIContextProviders"/>: the
/// self-hosted <see cref="SmartDocsMemoryProvider"/> over the Chapter-6
/// <see cref="IVectorStore"/> / <see cref="IEmbeddingService"/>.
///
/// <para>
/// The first edition also offered <c>Mem0Provider</c> from
/// <c>Microsoft.Agents.AI.Mem0</c>. That package was published once, as
/// 1.0.0-preview.251028.1, is not packable upstream any more and predates the GA
/// <see cref="AIContextProvider"/> contract, so it is no longer wired. MAF's
/// first-party managed-style option over the same vector abstractions is
/// <c>ChatHistoryMemoryProvider</c>; it plugs into the same
/// <see cref="ChatClientAgentOptions.AIContextProviders"/> slot.
/// </para>
/// </summary>
public static class SmartDocsMemoryRegistration
{
    /// <summary>
    /// Builds the self-hosted <see cref="SmartDocsMemoryProvider"/>. The active tenant
    /// is bound per session with
    /// <see cref="SmartDocsMemoryProvider.WithUserId(AgentSession, string)"/>, so the
    /// returned instance is safe to share across users.
    /// </summary>
    public static AIContextProvider CreateSelfHosted(
        IVectorStore store,
        IEmbeddingService embeddings,
        IChatClient summarizer,
        int recallTopK = 3)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentNullException.ThrowIfNull(summarizer);

        return new SmartDocsMemoryProvider(store, embeddings, summarizer, recallTopK);
    }

    /// <summary>
    /// Builds the memory provider for <paramref name="userId"/> and binds that tenant
    /// on <paramref name="session"/> before the first turn.
    /// </summary>
    public static AIContextProvider Create(
        SmartDocsMemoryOptions options,
        string userId,
        AgentSession session,
        IVectorStore store,
        IEmbeddingService embeddings,
        IChatClient summarizer)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(session);

        SmartDocsMemoryProvider.WithUserId(session, userId);
        return CreateSelfHosted(store, embeddings, summarizer, options.RecallTopK);
    }
}
