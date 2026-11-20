using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Agents;
using SmartDocs.Agents.Guardrails;
using SmartDocs.Agents.Memory;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Offline;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// The <see cref="DisclosureBoundary.ConversationMemory"/> boundary: what one subject's
/// conversation stored is never recalled into another subject's (or tenant's) session.
/// </summary>
public sealed class MemoryBoundaryTests
{
    private const string Secret = "My locker code is 4711 and my locker is in building nine.";

    [Fact]
    public async Task ChatHistoryMemory_recalled_in_X_session_never_surfaces_Y_text()
    {
        var y = AgentFixtures.Context("tenant-a", "user-y");
        var x = AgentFixtures.Context("tenant-a", "user-x");
        var yInTenantB = AgentFixtures.Context("tenant-b", "user-y");
        var current = y;
        var memory = SmartDocsChatHistoryMemory.Create(
            SmartDocsChatHistoryMemory.CreateOfflineVectorStore(),
            "conversation-memory",
            HashingEmbeddingGenerator.Dimensions,
            _ => current);
        var chat = new ScriptedToolCallingChatClient();
        var agent = new ChatClientAgent(chat, new ChatClientAgentOptions { AIContextProviders = [memory] });

        await agent.RunAsync(Secret, await agent.CreateSessionAsync());

        current = x;
        var forX = await RecallAsync(agent, chat, "What is my locker code in building nine?");
        current = yInTenantB;
        var forYInB = await RecallAsync(agent, chat, "What is my locker code in building nine?");
        current = y;
        var forY = await RecallAsync(agent, chat, "What is my locker code in building nine?");

        Assert.DoesNotContain("4711", forX, StringComparison.Ordinal);
        Assert.DoesNotContain("4711", forYInB, StringComparison.Ordinal);
        Assert.Contains("4711", forY, StringComparison.Ordinal); // control: the memory exists and is recalled for its owner
    }

    [Fact]
    public void ChatHistoryMemory_scope_is_tenant_as_application_and_subject_as_user()
    {
        var scope = SmartDocsChatHistoryMemory.Scope(AgentFixtures.Context("tenant-a", "user-x"));

        Assert.Equal(("tenant-a", "user-x"), (scope.ApplicationId, scope.UserId));
        Assert.Null(scope.SessionId);
    }

    [Fact]
    public async Task SmartDocsMemory_partitions_by_the_run_context_not_only_by_the_bound_user_id()
    {
        // Two tenants each have a subject called "user-u"; the session state bag carries the
        // same user id. The RetrievalContext on the run decides the partition.
        var store = new InMemoryVectorStore("mem-context");
        await store.EnsureCollectionExistsAsync();
        var embeddings = new EmbeddingService(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId,
            HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);
        var summarizer = new ScriptedToolCallingChatClient { Answer = _ => "The user's locker code is 4711." };
        var provider = new SmartDocsMemoryProvider(store, embeddings, summarizer);
        var chat = new ScriptedToolCallingChatClient();
        var agent = SmartDocsAgent.CreateWithMemory(chat, provider, new AuthorizedStoreRetriever());

        var a = await agent.CreateSessionAsync();
        SmartDocsMemoryProvider.WithUserId(a, "user-u");
        await agent.RunAsync("Where is my locker?", a, new AgentRunOptions().With(AgentFixtures.Context("tenant-a", "user-u")));

        var forB = await RecallWithUserIdAsync(agent, chat, AgentFixtures.Context("tenant-b", "user-u"));
        var forA = await RecallWithUserIdAsync(agent, chat, AgentFixtures.Context("tenant-a", "user-u"));

        Assert.DoesNotContain("4711", forB, StringComparison.Ordinal);
        Assert.Contains("4711", forA, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SmartDocsMemory_a_subject_id_containing_a_slash_cannot_collide_with_a_bound_user_id(bool storedUnderContext)
    {
        // Tenant "acme" / subject "x/y" has the partition marker "acme/x/y", which is also a
        // valid user id to bind on a session that runs without a RetrievalContext. Recall must
        // match the stamped tenant too, in both directions.
        var store = new InMemoryVectorStore("mem-slash");
        await store.EnsureCollectionExistsAsync();
        var embeddings = new EmbeddingService(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId,
            HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);
        var summarizer = new ScriptedToolCallingChatClient { Answer = _ => "The user's locker code is 4711." };
        var provider = new SmartDocsMemoryProvider(store, embeddings, summarizer);
        var chat = new ScriptedToolCallingChatClient();
        var agent = SmartDocsAgent.CreateWithMemory(chat, provider, new AuthorizedStoreRetriever());
        var context = AgentFixtures.Context("acme", "x/y");

        await RunAsync(agent, chat, storedUnderContext ? context : null, "Where is my locker?");
        var forOther = await RunAsync(agent, chat, storedUnderContext ? null : context, "What is my locker code?");
        var forOwner = await RunAsync(agent, chat, storedUnderContext ? context : null, "What is my locker code?");

        Assert.DoesNotContain("4711", forOther, StringComparison.Ordinal);
        Assert.Contains("4711", forOwner, StringComparison.Ordinal);

        static async Task<string> RunAsync(AIAgent agent, ScriptedToolCallingChatClient chat, RetrievalContext? context, string question)
        {
            var before = chat.Requests.Count;
            var session = SmartDocsMemoryProvider.WithUserId(await agent.CreateSessionAsync(), "acme/x/y");
            await agent.RunAsync(question, session, context is null ? null : new AgentRunOptions().With(context));
            return string.Join("\n", chat.Requests.Skip(before).SelectMany(r => r).Select(m => m.Text));
        }
    }

    [Fact]
    public async Task SmartDocsMemory_chunk_ids_keep_the_first_edition_format_and_never_collide_across_partitions()
    {
        // The same fact stored under five partitions (a tenant id never contains '/'). Plain ids keep the format a persistent
        // store already holds ("smartdocs-memory#{partition}#{hash}", so a re-stored fact is
        // upserted, not duplicated), and partitions that spell the same "a/b/c" get distinct ids.
        var store = new InMemoryVectorStore("mem-ids");
        await store.EnsureCollectionExistsAsync();
        var embeddings = new EmbeddingService(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId,
            HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);
        var summarizer = new ScriptedToolCallingChatClient { Answer = _ => "The user's locker code is 4711." };
        var provider = new SmartDocsMemoryProvider(store, embeddings, summarizer);
        var agent = SmartDocsAgent.CreateWithMemory(new ScriptedToolCallingChatClient(), provider, new AuthorizedStoreRetriever());

        await StoreAsync("alice", context: null);
        await StoreAsync("ignored", AgentFixtures.Context("tenant-a", "bob"));
        await StoreAsync("acme/x/y", context: null);
        await StoreAsync("ignored", AgentFixtures.Context("acme", "x/y"));
        await StoreAsync("acme%2Fx%2Fy", context: null);

        var probe = await embeddings.EmbedQueryAsync("The user's locker code is 4711.");
        var ids = (await store.SearchAsync(probe, 50, filter: null)).Select(r => r.Chunk.ChunkId).ToList();

        Assert.Equal(5, ids.Count);
        Assert.Equal(5, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(ids, id => Regex.IsMatch(id, "^smartdocs-memory#alice#[0-9]+$"));
        Assert.Contains(ids, id => Regex.IsMatch(id, "^smartdocs-memory#tenant-a/bob#[0-9]+$"));

        async Task StoreAsync(string boundUserId, RetrievalContext? context)
        {
            var session = SmartDocsMemoryProvider.WithUserId(await agent.CreateSessionAsync(), boundUserId);
            await agent.RunAsync("Where is my locker?", session, context is null ? null : new AgentRunOptions().With(context));
        }
    }

    private static async Task<string> RecallAsync(AIAgent agent, ScriptedToolCallingChatClient chat, string question)
    {
        var before = chat.Requests.Count;
        await agent.RunAsync(question, await agent.CreateSessionAsync());
        return string.Join("\n", chat.Requests.Skip(before).SelectMany(r => r).Select(m => m.Text));
    }

    private static async Task<string> RecallWithUserIdAsync(AIAgent agent, ScriptedToolCallingChatClient chat, RetrievalContext context)
    {
        var before = chat.Requests.Count;
        var session = await agent.CreateSessionAsync();
        SmartDocsMemoryProvider.WithUserId(session, "user-u");
        await agent.RunAsync("What is my locker code?", session, new AgentRunOptions().With(context));
        return string.Join("\n", chat.Requests.Skip(before).SelectMany(r => r).Select(m => m.Text));
    }
}
