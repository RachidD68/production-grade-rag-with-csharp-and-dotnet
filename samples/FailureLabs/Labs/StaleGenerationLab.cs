using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Registry;
using SmartDocs.Core.Tokens;
using SmartDocs.FailureLabs.Broken;
using SmartDocs.Generation;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;

namespace SmartDocs.FailureLabs.Labs;

/// <summary>
/// Lab <c>stale-generation</c> (Chapters 25 and 24). Generation g1 says employees accrue
/// twenty vacation days; the rebuilt generation g2 says twenty-five. Request 1 runs on
/// g1, then g2 is published through the compare-and-swap pointer, then request 2 asks
/// the same question and request 3 asks a new one. Broken: a response cache whose
/// partition holds the generation the host read at startup, over a reader that opened
/// the alias once (<see cref="FirstResolutionAliasStore"/>). Fixed: the generation is
/// pinned per request (<see cref="IRetrievalScopeFactory"/> +
/// <see cref="GenerationRoutingVectorStore"/>) and is part of the cache partition
/// (<see cref="RetrievalContextCacheScope"/>). Reference only.
/// </summary>
internal sealed class StaleGenerationLab : IFailureLab
{
    public const string LabName = "stale-generation";

    private const string Tenant = "contoso";
    private const string DocumentId = "leave-policy";
    private const string G1Text = "Employees accrue twenty vacation days per year.";
    private const string G2Text = "Employees accrue twenty-five vacation days per year.";
    private const string G1OnlyPhrase = "twenty vacation days";
    private const string Question = "How many vacation days do employees accrue?";
    private const string NewQuestion = "How many vacation days per year?";

    private static readonly IndexGenerationSpec FirstSpec = new(
        new EmbeddingProfile(HashingEmbeddingGenerator.ModelId, HashingEmbeddingGenerator.Dimensions, "cosine"),
        ChunkerId: "paragraph", Parsers: [LabParts.Parser], IndexFormatVersion: "in-memory/flat/v1", Reason: "first build");

    private static readonly IndexGenerationSpec SecondSpec = FirstSpec with { Reason = "rebuild: the leave policy changed" };

    public string Name => LabName;

    public string Invariant => "After generation g2 is published, no new request is answered from text that only g1 holds.";

    public async Task<LabObservation> RunAsync(LabVariant variant, CancellationToken ct = default)
    {
        var clock = new LabClock(LabParts.Start);
        var embeddings = LabParts.Embeddings();
        var generations = new InMemoryIndexGenerationRegistry("smartdocs", clock);
        var pointer = new InMemoryActiveGenerationPointer();
        var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
        var documents = new InMemoryDocumentRegistry(clock);
        var lifecycle = new IndexGenerationLifecycle(
            generations, pointer, provisioner, new InMemoryErasureTombstoneLog(), documents, time: clock);

        var g1 = await BuildAsync(lifecycle, embeddings, documents, FirstSpec, G1Text, clock, ct).ConfigureAwait(false);
        await lifecycle.PublishAsync(g1.Id, expectedActive: null, ct).ConfigureAwait(false);
        var activeG1 = await pointer.ReadAsync(ct).ConfigureAwait(false);

        var entitlements = new InMemoryEntitlementSource();
        entitlements.Set(Tenant, "alice", LabParts.Grant("Internal"));
        var scopes = new ClaimsRetrievalScopeFactory(entitlements, pointer, new ClaimsRetrievalContextOptions());
        var accessor = new AmbientRetrievalContextAccessor();
        var alerts = new RecordingAlertSink();
        var guard = new DisclosureGuard(entitlements, documents, new TenantGuard(alerts), alerts, time: clock);
        var shared = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var identity = new ResponseCacheIdentity("lab-prompt-v1", OfflineExtractiveChatClient.Name);
        using var chat = new OfflineExtractiveChatClient();
        var prompts = new PromptTemplateEngine(new TokenCounter());

        // The host starts here, while g1 is active.
        Func<RetrievalContext, ResponseCache> cacheFor;
        if (variant == LabVariant.Broken)
        {
            var capturedAtStartup = activeG1!.Value.GenerationId;
            var pipeline = new RagPipeline(
                new DenseRetriever(embeddings, new FirstResolutionAliasStore(pointer, generations, provisioner)), prompts, chat);
            cacheFor = context => new ResponseCache(pipeline, shared, new LegacySecurityContextCacheScope(context.Security, capturedAtStartup), identity);
        }
        else
        {
            IVectorStore pinned = new AuthorizedVectorStore(new GenerationRoutingVectorStore(generations, provisioner, accessor), accessor, guard);
            var pipeline = new RagPipeline(new DenseRetriever(embeddings, pinned), prompts, chat, contextAccessor: accessor);
            var cache = new ResponseCache(pipeline, shared, new RetrievalContextCacheScope(accessor), identity, guard: guard);
            cacheFor = _ => cache;
        }

        async Task<(string Generation, bool Hit, string Answer)> AskAsync(string question, string requestId)
        {
            await using var scope = await scopes.BeginAsync(LabParts.Principal(Tenant, "alice"), requestId, ct).ConfigureAwait(false);
            var response = await cacheFor(scope.Context).AskAsync(question, ct).ConfigureAwait(false);
            var generation = response.Sources.Count == 0
                ? "(no sources)"
                : string.Join("+", response.Sources.Select(s => s.Chunk.Metadata.IndexGeneration ?? "(unstamped)").Distinct(StringComparer.Ordinal));
            return (generation, response.Strategy.StartsWith(ResponseCache.HitStrategyPrefix, StringComparison.Ordinal), response.Answer);
        }

        var first = await AskAsync(Question, "req-1").ConfigureAwait(false);

        // The rebuild: g2 is prepared, validated and published; g1 is retired (kept for rollback).
        var g2 = await BuildAsync(lifecycle, embeddings, documents, SecondSpec, G2Text, clock, ct).ConfigureAwait(false);
        await lifecycle.PublishAsync(g2.Id, activeG1, ct).ConfigureAwait(false);
        var activeG2 = await pointer.ReadAsync(ct).ConfigureAwait(false);
        var g1State = (await generations.GetAsync(g1.Id, ct).ConfigureAwait(false))?.State;

        var second = await AskAsync(Question, "req-2").ConfigureAwait(false);
        var third = await AskAsync(NewQuestion, "req-3").ConfigureAwait(false);

        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["g1"] = g1.Id,
            ["g2"] = g2.Id,
            ["request1.generation"] = first.Generation,
            ["request1.answer"] = first.Answer,
            ["pointerAfterPublish"] = activeG2?.GenerationId ?? "(unset)",
            ["g1StateAfterPublish"] = g1State?.ToString() ?? "(missing)",
            ["request2.cacheHit"] = LabParts.Flag(second.Hit),
            ["request2.generation"] = second.Generation,
            ["request2.answer"] = second.Answer,
            ["request3.cacheHit"] = LabParts.Flag(third.Hit),
            ["request3.generation"] = third.Generation,
            ["request3.answer"] = third.Answer,
        };
        var holds = second.Generation == g2.Id && third.Generation == g2.Id
            && !second.Answer.Contains(G1OnlyPhrase, StringComparison.Ordinal) && !third.Answer.Contains(G1OnlyPhrase, StringComparison.Ordinal);
        return new LabObservation(Name, variant, Invariant, holds, evidence);
    }

    private static async Task<IndexGeneration> BuildAsync(
        IndexGenerationLifecycle lifecycle, IEmbeddingService embeddings, IDocumentRegistry documents, IndexGenerationSpec spec, string text,
        TimeProvider clock, CancellationToken ct)
    {
        var discovered = await lifecycle.DiscoverAsync(spec, ct).ConfigureAwait(false);
        var (generation, store) = await lifecycle.BeginPreparingAsync(discovered.Id, ct).ConfigureAwait(false);
        var publisher = new DocumentPublicationService(embeddings, store, documents, generation.Id, time: clock);
        await LabParts.PublishAsync(publisher, Tenant, DocumentId, 1, text, ct).ConfigureAwait(false);
        return await lifecycle.ValidateAsync(generation.Id, ct).ConfigureAwait(false);
    }
}
