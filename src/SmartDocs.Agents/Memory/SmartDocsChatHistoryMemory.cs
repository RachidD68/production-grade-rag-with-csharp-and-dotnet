using CommunityToolkit.VectorData.InMemory;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Offline;

namespace SmartDocs.Agents.Memory;

/// <summary>
/// MAF's first-party conversation memory, <see cref="ChatHistoryMemoryProvider"/>, scoped
/// to the caller: memories are stored and searched under
/// <c>(ApplicationId = tenant, UserId = subject)</c>, so one subject's recall never surfaces
/// another subject's (or another tenant's) messages.
/// </summary>
/// <remarks>
/// The provider takes a Microsoft.Extensions.VectorData <see cref="VectorStore"/> that
/// carries its own embedding generator (not a SmartDocs <c>IVectorStore</c>).
/// <see cref="CreateOfflineVectorStore"/> builds the in-memory one used by the offline
/// tests and samples.
/// </remarks>
public static class SmartDocsChatHistoryMemory
{
    /// <summary>
    /// Creates the provider. <paramref name="contextOf"/> is called once per session, when
    /// the provider first needs the session's scope; the scope is then kept in the session
    /// state, so a session stays bound to the tenant and subject it started with.
    /// </summary>
    /// <param name="vectorStore">The MEVD store; it must carry an embedding generator.</param>
    /// <param name="collectionName">The collection that holds the memories.</param>
    /// <param name="vectorDimensions">The embedding dimensions of the store's generator.</param>
    /// <param name="contextOf">The authorized context of a session (trusted host code, never the model).</param>
    /// <param name="options">Optional provider options.</param>
    public static ChatHistoryMemoryProvider Create(
        VectorStore vectorStore,
        string collectionName,
        int vectorDimensions,
        Func<AgentSession, RetrievalContext> contextOf,
        ChatHistoryMemoryProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(vectorStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(vectorDimensions);
        ArgumentNullException.ThrowIfNull(contextOf);

        return new ChatHistoryMemoryProvider(
            vectorStore,
            collectionName,
            vectorDimensions,
            session =>
            {
                // No session means no caller to scope to: deny rather than share one scope.
                var context = (session is null ? null : contextOf(session))
                    ?? throw new RetrievalContextRequiredException(DisclosureBoundary.ConversationMemory);
                return new ChatHistoryMemoryProvider.State(storageScope: Scope(context), searchScope: Scope(context));
            },
            options);
    }

    /// <summary>The memory scope of <paramref name="context"/>: tenant as application, subject as user.</summary>
    public static ChatHistoryMemoryProviderScope Scope(RetrievalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new ChatHistoryMemoryProviderScope { ApplicationId = context.TenantId, UserId = context.SubjectId };
    }

    /// <summary>
    /// Reference: an in-memory MEVD <see cref="VectorStore"/> with an embedding generator,
    /// by default Core's offline <see cref="HashingEmbeddingGenerator"/>
    /// (<see cref="HashingEmbeddingGenerator.Dimensions"/> dimensions). For tests and the
    /// offline samples; nothing is persisted.
    /// </summary>
    public static VectorStore CreateOfflineVectorStore(IEmbeddingGenerator? embeddingGenerator = null) =>
        new InMemoryVectorStore(new InMemoryVectorStoreOptions
        {
            EmbeddingGenerator = embeddingGenerator ?? new HashingEmbeddingGenerator(),
        });
}
