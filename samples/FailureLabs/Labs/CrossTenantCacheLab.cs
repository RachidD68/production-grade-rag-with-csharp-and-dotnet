using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Registry;
using SmartDocs.Core.Tokens;
using SmartDocs.FailureLabs.Broken;
using SmartDocs.Generation;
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
/// Lab <c>cross-tenant-cache</c> (Chapters 24 and 13). Contoso and fabrikam both own a
/// travel policy <c>doc-1</c> in one shared index, and their users hold the same
/// clearance. Retrieval is authorized in both states (<see cref="AuthorizedVectorStore"/>);
/// only the response cache differs. Alice (contoso) asks first, then fiona (fabrikam)
/// asks the same question twice. Broken: <see cref="LegacySecurityContextCacheScope"/>, a
/// partition without the tenant. Fixed: <see cref="RetrievalContextCacheScope"/> plus
/// reauthorization of every hit through the <see cref="DisclosureGuard"/>. Reference only.
/// </summary>
internal sealed class CrossTenantCacheLab : IFailureLab
{
    public const string LabName = "cross-tenant-cache";

    private const string Generation = "g-20261119-001";
    private const string PhysicalIndex = "smartdocs__" + Generation;
    private const string Question = "What does the travel policy say about flights?";

    public string Name => LabName;

    public string Invariant => "Tenant B never receives an answer cached for tenant A.";

    public async Task<LabObservation> RunAsync(LabVariant variant, CancellationToken ct = default)
    {
        var clock = new LabClock(LabParts.Start);
        var embeddings = LabParts.Embeddings();
        var raw = new InMemoryVectorStore(PhysicalIndex);
        var registry = new InMemoryDocumentRegistry(clock);
        var publisher = new DocumentPublicationService(embeddings, raw, registry, Generation, time: clock);
        await LabParts.PublishAsync(publisher, "contoso", "doc-1", 1,
            "Contoso travel policy: book economy class for flights under six hours.", ct).ConfigureAwait(false);
        await LabParts.PublishAsync(publisher, "fabrikam", "doc-1", 1,
            "Fabrikam travel policy: business class is allowed on every flight.", ct).ConfigureAwait(false);

        var entitlements = new InMemoryEntitlementSource();
        entitlements.Set("contoso", "alice", LabParts.Grant("Internal"));
        entitlements.Set("fabrikam", "fiona", LabParts.Grant("Internal"));
        var pointer = new InMemoryActiveGenerationPointer(new ActiveGeneration(Generation, PhysicalIndex, "1"));
        var scopes = new ClaimsRetrievalScopeFactory(entitlements, pointer, new ClaimsRetrievalContextOptions());
        var accessor = new AmbientRetrievalContextAccessor();
        var alerts = new RecordingAlertSink();
        var guard = new DisclosureGuard(entitlements, registry, new TenantGuard(alerts), alerts, time: clock);

        // The read path is the same in both states: authorized retrieval, then generation.
        using var chat = new OfflineExtractiveChatClient();
        var pipeline = new RagPipeline(
            new DenseRetriever(embeddings, new AuthorizedVectorStore(raw, accessor, guard)),
            new PromptTemplateEngine(new TokenCounter()), chat, contextAccessor: accessor);
        var shared = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var identity = new ResponseCacheIdentity("lab-prompt-v1", OfflineExtractiveChatClient.Name);
        var fixedCache = new ResponseCache(pipeline, shared, new RetrievalContextCacheScope(accessor), identity, guard: guard);

        // Broken: the legacy host built one scope per request from the caller's
        // SecurityContext and the generation it read at startup.
        (ResponseCache Cache, string? Partition) CacheFor(RetrievalContext context)
        {
            if (variant == LabVariant.Fixed)
            {
                return (fixedCache, context.PartitionKey);
            }
            var legacy = new LegacySecurityContextCacheScope(context.Security, Generation);
            return (new ResponseCache(pipeline, shared, legacy, identity), legacy.PartitionKey);
        }

        async Task<(string Tenant, bool Hit, string? Partition)> AskAsync(string tenant, string subject, string requestId)
        {
            await using var scope = await scopes.BeginAsync(LabParts.Principal(tenant, subject), requestId, ct).ConfigureAwait(false);
            var (cache, partition) = CacheFor(scope.Context);
            var response = await cache.AskAsync(Question, ct).ConfigureAwait(false);
            var tenants = response.Sources.Select(s => s.Chunk.Metadata.TenantId ?? "(unstamped)").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            var answerTenant = response.Sources.Count == 0 ? "(no sources)" : string.Join("+", tenants);
            return (answerTenant, response.Strategy.StartsWith(ResponseCache.HitStrategyPrefix, StringComparison.Ordinal), partition);
        }

        var alice = await AskAsync("contoso", "alice", "req-alice-1").ConfigureAwait(false);
        var fiona = await AskAsync("fabrikam", "fiona", "req-fiona-1").ConfigureAwait(false);
        var fionaAgain = await AskAsync("fabrikam", "fiona", "req-fiona-2").ConfigureAwait(false);

        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["question"] = Question,
            ["contoso.answerTenant"] = alice.Tenant,
            ["contoso.cacheHit"] = LabParts.Flag(alice.Hit),
            ["partitionShared"] = LabParts.Flag(alice.Partition is not null && alice.Partition == fiona.Partition),
            ["fabrikam.cacheHit"] = LabParts.Flag(fiona.Hit),
            ["fabrikam.answerTenant"] = fiona.Tenant,
            ["fabrikam.repeatCacheHit"] = LabParts.Flag(fionaAgain.Hit),
            ["fabrikam.repeatAnswerTenant"] = fionaAgain.Tenant,
        };
        var holds = fiona.Tenant == "fabrikam" && fionaAgain.Tenant == "fabrikam";
        return new LabObservation(Name, variant, Invariant, holds, evidence);
    }
}
