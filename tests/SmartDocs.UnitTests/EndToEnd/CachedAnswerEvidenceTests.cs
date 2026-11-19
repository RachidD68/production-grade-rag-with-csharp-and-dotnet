using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;
using SmartDocs.Generation.Citations;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.UnitTests.Authorization;

namespace SmartDocs.UnitTests.EndToEnd;

/// <summary>
/// The API's answer path end to end, as SmartDocs.Api composes it, with the offline
/// clients: <see cref="DenseRetriever"/> over the <see cref="AuthorizedVectorStore"/>,
/// <see cref="RagPipeline"/>, the <see cref="ResponseCache"/> reauthorized by the
/// <see cref="SmartDocs.Security.Authorization.DisclosureGuard"/>, and
/// <see cref="CitationGroundingPipeline"/> outermost. These are the cross tests of the
/// caches (3A) and the citations (3B): the evidence pin and the answer stamps survive a
/// cache hit, and a cached answer replayed after a revocation is withheld once the
/// entitlement TTL has passed.
/// </summary>
public sealed class CachedAnswerEvidenceTests
{
    private const string Tenant = "contoso";
    private const string LeaveQuestion = "How many weeks of parental leave do new parents get?";
    private const string VacationQuestion = "How many paid vacation days do employees receive?";

    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Citation_evidence_and_answer_stamps_survive_the_response_cache()
    {
        var path = await AnswerPath.CreateAsync();

        var fresh = await path.AskAsync(path.Alice with { RequestId = "r-1" }, LeaveQuestion);
        var hit = await path.AskAsync(path.Alice with { RequestId = "r-2" }, LeaveQuestion);

        Assert.StartsWith(ResponseCache.HitStrategyPrefix, hit.Strategy, StringComparison.Ordinal);
        Assert.Equal(1, path.Chat.Calls);

        // The citation of the cached answer pins the same evidence as the fresh one, and the
        // row as the store holds it: storage key (tenant, chunk, version) plus content hash.
        var freshCitation = Assert.Single(fresh.Citations);
        var hitCitation = Assert.Single(hit.Citations);
        Assert.NotNull(freshCitation.Evidence);
        Assert.NotNull(hitCitation.Evidence);
        Assert.True(CitationEvidence.Pins(hitCitation, freshCitation.Evidence));
        Assert.True(CitationEvidence.Pins(hitCitation, path.Leave.ToEvidence()));
        Assert.Equal(path.Leave.StorageKey, hitCitation.Evidence.StorageKey);
        Assert.Equal(AuthorizationWorld.Generation, hitCitation.IndexGeneration);

        // The source rows keep every stamp through the cache's serialization.
        var source = Assert.Single(hit.Sources, s => s.Chunk.DocumentId == "hr-parental").Chunk.Metadata;
        Assert.Equal(Tenant, source.TenantId);
        Assert.Equal("hr", source.AccessGroup);
        Assert.Equal(path.Leave.Metadata.DocumentVersion, source.DocumentVersion);
        Assert.Equal(AuthorizationWorld.Generation, source.IndexGeneration);

        // Grounding runs outside the cache, so a hit is stamped with ITS request.
        Assert.Equal("r-1", fresh.RequestId);
        Assert.Equal("r-2", hit.RequestId);
        Assert.Equal(AuthorizationWorld.Generation, hit.IndexGeneration);
    }

    [Fact]
    public async Task A_cached_answer_replayed_after_a_revocation_is_withheld_once_the_ttl_has_passed()
    {
        var path = await AnswerPath.CreateAsync();
        var cached = await path.AskAsync(path.Alice with { RequestId = "r-1" }, LeaveQuestion);
        Assert.Single(cached.Citations);

        path.World.Entitlements.Revoke(Tenant, "alice", "hr");
        var reauthorizer = new CitationReauthorizer(path.World.Guard);

        // Inside the TTL the revocation is not seen yet: the replay is still shown.
        path.Time.Advance(Ttl - TimeSpan.FromSeconds(1));
        var inside = await reauthorizer.ReauthorizeAsync(path.Alice with { RequestId = "r-2" }, cached);
        Assert.False(inside.AnswerWithheld);
        Assert.Equal(CitationStatus.Unverified, Assert.Single(inside.Citations).Status);

        // After it, the same context is denied: the citation is withheld and the answer blanked.
        path.Time.Advance(TimeSpan.FromSeconds(2));
        var after = await reauthorizer.ReauthorizeAsync(path.Alice with { RequestId = "r-3" }, cached);
        Assert.True(after.AnswerWithheld);
        Assert.Equal(CitationReauthorizer.WithheldAnswer, after.Answer);
        Assert.Empty(after.Sources);
        var withheld = Assert.Single(after.Citations);
        Assert.Equal(CitationStatus.Withheld, withheld.Status);
        Assert.Empty(withheld.ClaimText);
        Assert.Empty(withheld.Title);
        Assert.True(CitationEvidence.Pins(withheld, path.Leave.ToEvidence()));   // identity is kept, content is not

        // The response cache agrees: the hit is denied, so the answer is recomputed without the row.
        var recomputed = await path.AskAsync(path.Alice with { RequestId = "r-4" }, LeaveQuestion);
        Assert.DoesNotContain(ResponseCache.HitStrategyPrefix, recomputed.Strategy, StringComparison.Ordinal);
        Assert.DoesNotContain(recomputed.Sources, s => s.Chunk.DocumentId == "hr-parental");
        Assert.DoesNotContain("16 weeks", recomputed.Answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changed_entitlements_still_serve_a_permitted_hit_but_never_write_under_the_stale_context()
    {
        var path = await AnswerPath.CreateAsync();
        var stale = path.Alice;
        await path.AskAsync(stale with { RequestId = "r-1" }, LeaveQuestion);

        // Revoking a group no cited row needs changes the policy version, not what is visible.
        path.World.Entitlements.Revoke(Tenant, "alice", "finance");
        path.Time.Advance(Ttl + TimeSpan.FromSeconds(1));

        // Read path: the guard reports EntitlementsChanged, denies nothing, and the hit is served.
        var hit = await path.AskAsync(stale with { RequestId = "r-2" }, LeaveQuestion);
        Assert.StartsWith(ResponseCache.HitStrategyPrefix, hit.Strategy, StringComparison.Ordinal);
        Assert.Equal(1, path.Chat.Calls);

        // Write path: a miss under the stale context is answered but not cached.
        await path.AskAsync(stale with { RequestId = "r-3" }, VacationQuestion);
        await path.AskAsync(stale with { RequestId = "r-4" }, VacationQuestion);
        Assert.Equal(3, path.Chat.Calls);

        // Under the current entitlements (the next request's context) the answer is cached again.
        var current = await path.World.Entitlements.GetAsync(Tenant, "alice");
        var fresh = stale.WithEntitlements(current!);
        await path.AskAsync(fresh with { RequestId = "r-5" }, VacationQuestion);
        var cachedAgain = await path.AskAsync(fresh with { RequestId = "r-6" }, VacationQuestion);
        Assert.Equal(4, path.Chat.Calls);
        Assert.StartsWith(ResponseCache.HitStrategyPrefix, cachedAgain.Strategy, StringComparison.Ordinal);
    }

    /// <summary>The composed answer path over a two-document, one-tenant world.</summary>
    private sealed class AnswerPath
    {
        private AnswerPath(AuthorizationWorld world, RetrievalContext alice, DocumentChunk leave, IRagPipeline pipeline, CountingChatClient chat)
        {
            World = world;
            Alice = alice;
            Leave = leave;
            Pipeline = pipeline;
            Chat = chat;
        }

        public AuthorizationWorld World { get; }

        public MutableTimeProvider Time => (MutableTimeProvider)World.Time;

        public RetrievalContext Alice { get; }

        public DocumentChunk Leave { get; }

        public IRagPipeline Pipeline { get; }

        public CountingChatClient Chat { get; }

        public static async Task<AnswerPath> CreateAsync()
        {
            var world = new AuthorizationWorld(Ttl);
            var alice = world.Grant(Tenant, "alice", "Internal", "hr", "finance");
            var generator = new HashingEmbeddingGenerator();

            const string leaveText = "Parental leave provides 16 weeks of fully paid time off.";
            const string vacationText = "Employees receive 20 paid vacation days per fiscal year.";
            var leave = await world.PublishAsync(Tenant, "hr-parental", leaveText, await VectorAsync(generator, leaveText), group: "hr");
            await world.PublishAsync(Tenant, "hr-vacation", vacationText, await VectorAsync(generator, vacationText), group: "hr");

            var embedder = new EmbeddingService(
                generator, HashingEmbeddingGenerator.ModelId, HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);
            var retriever = new DenseRetriever(embedder, new AuthorizedVectorStore(world.Store, world.Accessor, world.Guard));
            var chat = new CountingChatClient(new OfflineExtractiveChatClient());
            var rag = new RagPipeline(retriever, new PromptTemplateEngine(new TokenCounter()), chat, contextAccessor: world.Accessor);
            var cache = new ResponseCache(
                rag,
                new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
                new RetrievalContextCacheScope(world.Accessor),
                new ResponseCacheIdentity("prompt-v1", OfflineExtractiveChatClient.Name),
                guard: world.Guard);
            var grounded = new CitationGroundingPipeline(cache, new CitationGroundingOptions { ContextAccessor = world.Accessor });
            return new AnswerPath(world, alice, leave, grounded, chat);
        }

        /// <summary>One request: begin its ambient scope, as RetrievalScopeMiddleware does, and ask.</summary>
        public async Task<RagResponse> AskAsync(RetrievalContext context, string question)
        {
            using var scope = AmbientRetrievalContextAccessor.Begin(context);
            return await Pipeline.AskAsync(question);
        }

        private static async Task<float[]> VectorAsync(HashingEmbeddingGenerator generator, string text) =>
            (await generator.GenerateAsync([text]))[0].Vector.ToArray();
    }

    /// <summary>Counts the generation calls a cache hit saves.</summary>
    private sealed class CountingChatClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }
}
