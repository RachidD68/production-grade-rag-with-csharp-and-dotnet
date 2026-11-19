using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Registry;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;
using SmartDocs.Generation.Citations;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Reranking.Authorization;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;

namespace RagInDotNet.Samples.AuthorizationBoundaries;

/// <summary>One call to the disclosure guard, as the sample prints it.</summary>
/// <param name="Boundary">The trust crossing the call guards.</param>
/// <param name="Tenant">The caller's tenant.</param>
/// <param name="Subject">The caller (the OIDC <c>sub</c>).</param>
/// <param name="Permitted">Storage keys of the evidence that crossed.</param>
/// <param name="Denied">Storage keys of the evidence withheld, each with its reason.</param>
/// <param name="EntitlementsChanged">The caller's entitlements changed since the request began.</param>
internal sealed record BoundaryCrossing(
    DisclosureBoundary Boundary,
    string Tenant,
    string Subject,
    IReadOnlyList<string> Permitted,
    IReadOnlyList<(string Evidence, DenialReason Reason)> Denied,
    bool EntitlementsChanged);

/// <summary>What one sample run observed.</summary>
internal sealed record BoundariesReport(
    IReadOnlyList<string> Lines,
    IReadOnlyList<BoundaryCrossing> Crossings,
    StorageKey ContosoDocOne,
    StorageKey FabrikamDocOne,
    string ContosoAnswerSource,
    string FabrikamAnswerSource,
    IReadOnlyList<string> SentToExternalReranker,
    int BudgetHitsBeforeRevocation,
    int BudgetHitsInsideTtl,
    int BudgetHitsAfterTtl,
    int BudgetHitsInNewRequest,
    bool ReplayAfterRevocationWithheld,
    bool CrossTenantReplayWithheld,
    IReadOnlyList<string> Incidents);

/// <summary>
/// The Chapter 13 walk-through. Two tenants both own a document <c>doc-1</c>; Contoso
/// also owns a finance-only budget (<c>doc-2</c>) and a confidential plan
/// (<c>doc-3</c>). Every request begins an ambient <see cref="RetrievalContext"/> from
/// a claims principal; every trust crossing calls the one <see cref="DisclosureGuard"/>,
/// and each call is printed with its boundary.
/// </summary>
/// <remarks>
/// The composition is the smallest that crosses four boundaries for real:
/// <c>CitationGroundingPipeline</c> → <c>RagPipeline</c> → <see cref="RetrievalCache"/>
/// (<c>RetrievalCache</c>) → <see cref="DenseRetriever"/> → <see cref="AuthorizedVectorStore"/>
/// (<c>VectorSearch</c>) → the pinned physical index, plus an
/// <see cref="AuthorizingReranker"/> in front of a hosted reranker (<c>ExternalReranker</c>)
/// and a <see cref="CitationReauthorizer"/> for answer replay (<c>Citation</c>). The other
/// boundaries (MCP tools, agent tools, graph summaries, memory, the response cache) call
/// the same guard from their own hosts. The entitlement cache TTL is 30 s: the
/// revocation SLA. The clock is moved by hand.
/// </remarks>
internal static class BoundariesDemo
{
    public const string Generation = "g-20261119-001";
    public const string PhysicalIndex = "smartdocs__" + Generation;
    public static readonly TimeSpan EntitlementTtl = TimeSpan.FromSeconds(30);

    private const string TravelQuestion = "What does the travel policy say about flights?";
    private const string BudgetQuestion = "What is the travel budget for 2027?";
    private static readonly ParserIdentity Parser = new("markdown-frontmatter", "2.0.0");
    private static readonly DateTimeOffset Start = new(2026, 11, 19, 9, 0, 0, TimeSpan.Zero);

    public static async Task<BoundariesReport> RunAsync(CancellationToken cancellationToken = default)
    {
        var lines = new List<string>();
        var crossings = new List<BoundaryCrossing>();
        var clock = new SampleClock(Start);

        // Trusted host state: the entitlement source, the registry, the active pointer, the guard.
        var entitlements = new InMemoryEntitlementSource();
        entitlements.Set("contoso", "alice", Grant("Internal", "finance"));
        entitlements.Set("contoso", "bob", Grant("Internal"));
        entitlements.Set("fabrikam", "fiona", Grant("Internal"));
        var registry = new InMemoryDocumentRegistry();
        var pointer = new InMemoryActiveGenerationPointer(new ActiveGeneration(Generation, PhysicalIndex, "1"));
        var alerts = new RecordingAlertSink();
        var guard = new RecordingDisclosureGuard(
            new DisclosureGuard(entitlements, registry, new TenantGuard(alerts), alerts,
                new DisclosureGuardOptions { EntitlementCacheTtl = EntitlementTtl }, clock),
            crossing =>
            {
                crossings.Add(crossing);
                lines.Add(Describe(crossing));
            });
        var accessor = new AmbientRetrievalContextAccessor();
        var scopes = new ClaimsRetrievalScopeFactory(entitlements, pointer, new ClaimsRetrievalContextOptions());

        // Ingestion: both tenants publish doc-1 into the same physical index.
        var embeddings = new EmbeddingService(
            new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId, HashingEmbeddingGenerator.Dimensions,
            NullLogger<EmbeddingService>.Instance, EmbeddingPrompt.None);
        var physical = new InMemoryVectorStore(PhysicalIndex);
        var publisher = new DocumentPublicationService(embeddings, physical, registry, Generation, time: clock);
        lines.Add("== Ingestion: two tenants, one document id ==");
        var contosoTravel = await PublishAsync(publisher, "contoso", "doc-1",
            "Contoso travel policy: book economy class for flights under six hours.", null, "Internal", lines, cancellationToken).ConfigureAwait(false);
        var fabrikamTravel = await PublishAsync(publisher, "fabrikam", "doc-1",
            "Fabrikam travel policy: business class is allowed on every flight.", null, "Internal", lines, cancellationToken).ConfigureAwait(false);
        var budget = await PublishAsync(publisher, "contoso", "doc-2",
            "Contoso finance budget: the travel budget for 2027 is 1.2 million dollars.", "finance", "Internal", lines, cancellationToken).ConfigureAwait(false);
        var plan = await PublishAsync(publisher, "contoso", "doc-3",
            "Contoso merger plan: the acquisition closes in March.", null, "Confidential", lines, cancellationToken).ConfigureAwait(false);

        // The read path, composed once (singletons that read the ambient context).
        var store = new AuthorizedVectorStore(physical, accessor, guard);
        var cache = new RetrievalCache(
            new DenseRetriever(embeddings, store),
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            new RetrievalContextCacheScope(accessor),
            ttl: TimeSpan.FromMinutes(10),
            guard: guard);
        using var chat = new OfflineExtractiveChatClient();
        var pipeline = new CitationGroundingPipeline(
            new RagPipeline(cache, new PromptTemplateEngine(new TokenCounter()), chat, contextAccessor: accessor),
            new CitationGroundingOptions { ContextAccessor = accessor, TimeProvider = clock });
        var hosted = new HostedRerankerStandIn();
        var reranker = new AuthorizingReranker(hosted, accessor, guard);
        var replayer = new CitationReauthorizer(guard, accessor);

        // 1. VectorSearch: each tenant reads its own doc-1.
        lines.Add(string.Empty);
        lines.Add("== 1. VectorSearch: the same question from two tenants ==");
        string contosoSource;
        await using (await scopes.BeginAsync(Principal("contoso", "alice"), "req-alice-1", cancellationToken).ConfigureAwait(false))
        {
            contosoSource = (await pipeline.AskAsync(TravelQuestion, cancellationToken).ConfigureAwait(false)).Sources[0].Chunk.Text;
        }
        lines.Add($"alice (contoso) top source: \"{contosoSource}\"");
        string fabrikamSource;
        await using (await scopes.BeginAsync(Principal("fabrikam", "fiona"), "req-fiona-1", cancellationToken).ConfigureAwait(false))
        {
            fabrikamSource = (await pipeline.AskAsync(TravelQuestion, cancellationToken).ConfigureAwait(false)).Sources[0].Chunk.Text;
        }
        lines.Add($"fiona (fabrikam) top source: \"{fabrikamSource}\"");

        // 2. ExternalReranker: a candidate list that skipped the pre-filter (a misconfigured
        //    hybrid retriever, say) is cut down BEFORE any text leaves the process.
        lines.Add(string.Empty);
        lines.Add("== 2. ExternalReranker: bob's candidates before the hosted reranker ==");
        await using (await scopes.BeginAsync(Principal("contoso", "bob"), "req-bob-1", cancellationToken).ConfigureAwait(false))
        {
            await reranker.RerankAsync(TravelQuestion, [Hit(contosoTravel), Hit(fabrikamTravel), Hit(budget), Hit(plan)], 4, cancellationToken)
                .ConfigureAwait(false);
        }
        List<string> sent = [.. hosted.Received.Select(r => r.Chunk.StorageKey.ToString())];
        lines.Add($"sent to {hosted.Implementation}: {string.Join(", ", sent)}");

        // 3. Revocation within the TTL, inside one long-lived request (a chat or MCP session).
        lines.Add(string.Empty);
        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"== 3. Revocation: alice loses 'finance'; the entitlement cache TTL (the SLA) is {EntitlementTtl.TotalSeconds:0} s =="));
        RagResponse firstAnswer;
        int before, inside, after;
        await using (await scopes.BeginAsync(Principal("contoso", "alice"), "req-alice-session", cancellationToken).ConfigureAwait(false))
        {
            firstAnswer = await pipeline.AskAsync(BudgetQuestion, cancellationToken).ConfigureAwait(false);
            before = BudgetHits(firstAnswer);
            lines.Add($"t+0 s   budget sources: {before}");

            clock.Advance(TimeSpan.FromSeconds(5));
            entitlements.Revoke("contoso", "alice", "finance");
            lines.Add("t+5 s   the entitlement source revokes contoso/alice 'finance'");

            clock.Advance(TimeSpan.FromSeconds(15));
            inside = BudgetHits(await pipeline.AskAsync(BudgetQuestion, cancellationToken).ConfigureAwait(false));
            lines.Add($"t+20 s  budget sources: {inside} (inside the TTL: still served from the guard's entitlement cache)");

            clock.Advance(TimeSpan.FromSeconds(16));
            after = BudgetHits(await pipeline.AskAsync(BudgetQuestion, cancellationToken).ConfigureAwait(false));
            lines.Add($"t+36 s  budget sources: {after} (past the TTL: the cached hit is denied and evicted, and the store denies the row)");
        }
        int fresh;
        await using (await scopes.BeginAsync(Principal("contoso", "alice"), "req-alice-2", cancellationToken).ConfigureAwait(false))
        {
            fresh = BudgetHits(await pipeline.AskAsync(BudgetQuestion, cancellationToken).ConfigureAwait(false));
        }
        lines.Add($"a new request for alice: budget sources: {fresh} (its context is built without 'finance')");

        // 4. Citation: replaying the stored t+0 answer.
        lines.Add(string.Empty);
        lines.Add("== 4. Citation: replaying alice's t+0 answer ==");
        bool replayWithheld;
        await using (await scopes.BeginAsync(Principal("contoso", "alice"), "req-alice-replay", cancellationToken).ConfigureAwait(false))
        {
            var replay = await replayer.ReauthorizeAsync(firstAnswer, cancellationToken).ConfigureAwait(false);
            replayWithheld = replay.AnswerWithheld;
            lines.Add($"alice replays it: withheld={replay.AnswerWithheld}; citations: {Statuses(replay)}");
        }
        bool crossTenantWithheld;
        await using (await scopes.BeginAsync(Principal("fabrikam", "fiona"), "req-fiona-replay", cancellationToken).ConfigureAwait(false))
        {
            var replay = await replayer.ReauthorizeAsync(firstAnswer, cancellationToken).ConfigureAwait(false);
            crossTenantWithheld = replay.AnswerWithheld;
            lines.Add($"fiona (fabrikam) replays the same answer: withheld={replay.AnswerWithheld}; citations: {Statuses(replay)}");
        }

        List<string> incidents = [.. alerts.Incidents.Select(i => i.Kind)];
        lines.Add(string.Empty);
        lines.Add($"security incidents raised: {incidents.Count} ({string.Join(", ", incidents.Distinct())})");
        lines.Add($"guard calls by boundary: {string.Join(", ", crossings.GroupBy(c => c.Boundary).Select(g => $"{g.Key} {g.Count()}"))}");

        return new BoundariesReport(
            lines, crossings, contosoTravel.StorageKey, fabrikamTravel.StorageKey, contosoSource, fabrikamSource, sent,
            before, inside, after, fresh, replayWithheld, crossTenantWithheld, incidents);
    }

    private static Entitlements Grant(string clearance, params string[] groups) =>
        new(new SecurityContext(clearance), groups.ToImmutableHashSet(StringComparer.Ordinal));

    // What the host's authentication handler would produce from a validated token.
    private static ClaimsPrincipal Principal(string tenant, string subject) =>
        new(new ClaimsIdentity([new Claim("tid", tenant), new Claim(ClaimTypes.NameIdentifier, subject)], authenticationType: "sample"));

    private static RetrievalResult Hit(DocumentChunk chunk) => new(chunk, 0.9);

    private static int BudgetHits(RagResponse response) =>
        response.Sources.Count(s => s.Chunk.DocumentId == "doc-2");

    private static string Statuses(RagResponse replay) =>
        replay.Citations.Count == 0
            ? "(none)"
            : string.Join(", ", replay.Citations.Select(c => $"{c.DocumentId}:{c.Status}"));

    private static string Describe(BoundaryCrossing c)
    {
        var denied = c.Denied.Count == 0
            ? string.Empty
            : "; denied " + string.Join(", ", c.Denied.Select(d => $"{d.Evidence} ({d.Reason})"));
        var changed = c.EntitlementsChanged ? "; entitlements changed" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture,
            $"  [{c.Boundary}] {c.Tenant}/{c.Subject}: permitted {c.Permitted.Count}{denied}{changed}");
    }

    private static async Task<DocumentChunk> PublishAsync(
        DocumentPublicationService publisher, string tenant, string documentId, string text, string? group, string level,
        List<string> lines, CancellationToken cancellationToken)
    {
        var sha = ContentHash.Sha256Hex(text);
        var revision = new DocumentRevision(tenant, documentId, 1, RevisionFingerprint.VersionOf(sha, Parser, tenant, group, level),
            sha, $"{tenant}/{documentId}.md", Parser, group, level, Start);
        var metadata = new DocumentMetadata(documentId, "policies", "Operations", "Paris", level, "Policy", 2026, tenant,
            new DateOnly(2026, 11, 1), $"{tenant} {documentId}");
        var chunk = new DocumentChunk($"{documentId}#0", documentId, 0, text, 0, text.Length, metadata);
        var prepared = await publisher.PrepareAsync(revision, [chunk], cancellationToken).ConfigureAwait(false);
        await publisher.ValidateAsync(prepared, cancellationToken).ConfigureAwait(false);
        await publisher.PublishAsync(prepared, cancellationToken).ConfigureAwait(false);
        var stamped = prepared.Rows[0].Chunk;
        lines.Add($"published {stamped.StorageKey} (group {group ?? "(any)"}, {level})");
        return stamped;
    }
}
