// Chapter 24 — Trust by Design.
//
// End-to-end "trust by design" walkthrough wired to the real production types in
// src/SmartDocs.Operations/Compliance/*. The flow mirrors the chapter:
//
//   1. Ingest a small corpus (one tenant) that includes one user's content into two
//      index generations: g1 is published first and then retired by g2, which stays
//      queryable for rollback. Each chunk's provenance is signed with the Ch 23 HMAC
//      signer, and every row is stamped with tenant, document version and generation.
//   2. Run grounded queries and log them to the EU AI Act audit log with the full
//      audit fields: tenant, data subject, request id, ACL digest, pinned generation,
//      content hashes, and the evidence identity of every source.
//   3. Honor a GDPR Article 17 erasure request via the deletion pipeline: every
//      store in the inventory is erased (sources first), then verified. The index
//      generations are erased as a registry operation (GenerationAwareErasureStore),
//      and the subject's agent sessions through a sample-only adapter.
//   4. Roll back to the retired generation: the erased text does not come back.
//   5. Show the ECDSA-signed ErasureReceipt, with its per-generation counts, and
//      verify it from its JSON with the published public key only.
//   6. Replay an explanation and an audit row through CitationReauthorizer: the
//      erased evidence is withheld, the rest is shown.
//   7. Trace a historical answer back to its sources with CitationAuditor.
//   8. Render and sign the live model card.
//
// Runs fully offline and exits 0. There is no chat client call here: retrieval is
// real (in-memory generations + a deterministic toy embedder) but the answers are
// canned strings passed in alongside each query, so the compliance flow can be
// exercised without a model call.
//
// Run:
//   dotnet run --project samples/Ch24_TrustByDesign

// The agent-session store and its keys are [Experimental("MAAI001")] in the agent framework;
// this sample erases a subject's sessions through them.
#pragma warning disable MAAI001

using System.Collections.Immutable;
using System.Text;
using Microsoft.Agents.AI;
using SmartDocs.Agents.Sessions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Conversations;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Registry;
using SmartDocs.Generation.Citations;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security;
using SmartDocs.Security.Abstractions;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;

Console.WriteLine("=== Ch24: Trust by Design ===");
Console.WriteLine();

const string Tenant = "contoso";

// --- Shared keys / signers (would live in Key Vault in production) ---

var provenanceKey = Encoding.UTF8.GetBytes("ch24-provenance-key");
// Erasure receipts are signed with an asymmetric ECDSA P-256 key so the subject
// can verify them with the published public key alone. Generated per run here.
using var receiptSigner = EcdsaErasureReceiptSigner.Create("ch24-receipt-key-1");
var cardKey = Encoding.UTF8.GetBytes("ch24-model-card-key");

var signer = new HmacProvenanceSigner(provenanceKey);

// --- 1. Ingest the corpus into two index generations ---

var documents = new InMemoryDocumentRegistry();
var generations = new InMemoryIndexGenerationRegistry("hr-policies");
var pointer = new InMemoryActiveGenerationPointer();
var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
var erasureLog = new InMemoryErasureTombstoneLog();
var lifecycle = new IndexGenerationLifecycle(generations, pointer, provisioner, erasureLog, documents);
var spec = new IndexGenerationSpec(new EmbeddingProfile("toy-bag-of-chars-8", 8, "cosine"), "one-chunk-per-paragraph",
    [new ParserIdentity("docx", "1.0.0")], "in-memory/brute-force/v1");

DocumentMetadata Meta(string id, string title, string author, string version, string generationId, string? group) => new(
    Id: id,
    Silo: "hr-policies",
    Department: "HR",
    Office: "Head office",
    ConfidentialityLevel: "Internal",
    DocumentType: "Policy",
    FiscalYear: 2026,
    Author: author,
    LastModified: new DateOnly(2026, 5, 10),
    Title: title)
{
    TenantId = Tenant,
    AccessGroup = group,
    DocumentVersion = version,
    IndexGeneration = generationId,
};

DocumentChunk SignedChunk(string docId, int index, string text, DocumentMetadata meta)
{
    var chunk = new DocumentChunk(
        ChunkId: $"{docId}#{index}",
        DocumentId: docId,
        ChunkIndex: index,
        Text: text,
        StartCharOffset: 0,
        EndCharOffset: text.Length,
        Metadata: meta);
    return chunk with { Provenance = signer.Sign(chunk) };
}

// Embed with a trivial deterministic embedder so the store is searchable offline.
ReadOnlyMemory<float> Embed(string text)
{
    // 8-dim bag-of-chars hash; good enough to make cosine search deterministic.
    var v = new float[8];
    foreach (var ch in text)
    {
        v[ch % 8] += 1f;
    }
    var norm = MathF.Sqrt(v.Sum(x => x * x));
    if (norm > 0)
    {
        for (var i = 0; i < v.Length; i++)
        {
            v[i] /= norm;
        }
    }
    return v;
}

// Write one revision of a document into a generation's index and publish it in the
// registry (prepare, validate, publish), as DocumentPublicationService does.
async Task<IReadOnlyList<DocumentChunk>> IngestAsync(IVectorStore store, string generationId, string docId, string title, string author,
    long sequence, string? group, params string[] texts)
{
    var version = $"v{sequence}";
    var meta = Meta(docId, title, author, version, generationId, group);
    List<DocumentChunk> chunks = [.. texts.Select((t, i) => SignedChunk(docId, i, t, meta))];
    await store.UpsertAsync(chunks.Select(c => new EmbeddedChunk(c, Embed(c.Text), "toy-bag-of-chars-8")));

    var key = new DocumentKey(generationId, Tenant, docId);
    var existing = await documents.GetAsync(key);
    var revision = new DocumentRevision(Tenant, docId, sequence, version, ContentHash.Sha256Hex(string.Concat(texts)),
        $"sharepoint://hr/{docId}.docx", new ParserIdentity("docx", "1.0.0"), group, "Internal", DateTimeOffset.UtcNow);
    var manifest = chunks.Select(c => new ChunkManifestEntry(c.ChunkId, c.StorageKey, ContentHash.Sha256Hex(c.Text),
        new EvidenceLocator(c.StartCharOffset, c.EndCharOffset))).ToList();
    var prepared = await documents.RecordPreparedAsync(key, new RevisionEntry(revision, PublicationState.Prepared, manifest, DateTimeOffset.UtcNow),
        existing?.Revision ?? 0);
    var validated = await documents.SetStateAsync(key, version, PublicationState.Validated, prepared.Revision);
    await documents.PublishAsync(key, version, validated.Revision);
    return chunks;
}

const string Vacation0 = "Employees are entitled to 25 vacation days per year. Unused days carry over up to 5.";
const string Vacation1 = "Vacation requests must be submitted at least two weeks in advance.";
const string AliceV1 = "Alice requested a standing-desk accommodation effective March 2026.";
// Alice's case file is readable by the HR case team and by alice herself.
const string AliceGroup = "hr-case-usr-alice";
const string AliceV2 = "Alice requested a standing-desk accommodation effective March 2026, approved by HR.";

async Task<(IndexGeneration Generation, IReadOnlyList<DocumentChunk> Chunks)> BuildGenerationAsync(bool aliceUpdated)
{
    var discovered = await lifecycle.DiscoverAsync(spec);
    var (generation, store) = await lifecycle.BeginPreparingAsync(discovered.Id);
    List<DocumentChunk> chunks = [.. await IngestAsync(store, generation.Id, "hr-001", "Vacation Policy 2026", "HR Team", 1, null, Vacation0, Vacation1)];
    var alice = await IngestAsync(store, generation.Id, "usr-alice", "Alice — Accommodation Request", "alice@contoso.example", 1, AliceGroup, AliceV1);
    if (aliceUpdated)
    {
        // A re-ingest publishes v2; v1 is Superseded and its row stays until collect.
        alice = await IngestAsync(store, generation.Id, "usr-alice", "Alice — Accommodation Request", "alice@contoso.example", 2, AliceGroup, AliceV2);
    }
    chunks.AddRange(alice);
    await lifecycle.ValidateAsync(generation.Id);
    var published = await lifecycle.PublishAsync(generation.Id, await pointer.ReadAsync());
    return (published, chunks);
}

var (g1, _) = await BuildGenerationAsync(aliceUpdated: false);
var (g2, corpus) = await BuildGenerationAsync(aliceUpdated: true);
var store = provisioner.Open(g2);
Console.WriteLine($"Generation {g1.Id}: {(await generations.GetAsync(g1.Id))!.State} (kept for rollback).");
Console.WriteLine($"Generation {g2.Id}: {g2.State}, {corpus.Count} published chunks across 2 documents (alice's v1 superseded by v2; its row stays until collect).");

var lookup = new ErasableChunkLookup(corpus);
var docStore = new InMemoryDocumentMetadataStore();
docStore.Put(corpus.Last(c => c.DocumentId == "hr-001").Metadata);
docStore.Put(corpus.Last(c => c.DocumentId == "usr-alice").Metadata);

// The source repository the corpus was ingested from (SharePoint / blob in
// production). Erased first, so a re-ingest cannot bring alice's chunks back.
var sourceRepository = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["hr-001"] = "hr-001.docx",
    ["usr-alice"] = "usr-alice-accommodation.docx",
};

// Ingestion records where each subject's data lands, and the subject's tenant; the
// erasure reads it back.
var inventory = new InMemorySubjectDataInventory();
inventory.SetTenant("usr-alice", Tenant);
inventory.AddSourceDocument("usr-alice", "usr-alice");
foreach (var chunk in corpus.Where(c => c.DocumentId == "usr-alice"))
{
    inventory.AddChunk("usr-alice", chunk.ChunkId, chunk.DocumentId);
}

// Other places alice's data reached at runtime: a graph entity, a conversation and
// two agent sessions.
var graphEntities = new HashSet<string>(StringComparer.Ordinal) { "entity-alice", "entity-hr" };
inventory.AddGraphEntity("usr-alice", "entity-alice");
var conversations = new InMemoryConversationStateStore();
await conversations.SetAsync("conv-alice-1", """{"turns":2}""", TimeSpan.FromDays(30));
inventory.AddConversation("usr-alice", "conv-alice-1");
Console.WriteLine();

// --- Who is asking: retrieval contexts from the entitlement source ---

var entitlements = new InMemoryEntitlementSource();
var alerts = new ConsoleAlertSink();
var guard = new DisclosureGuard(entitlements, documents, new TenantGuard(alerts), alerts);

RetrievalContext ContextFor(string subjectId, params string[] groups)
{
    var grant = new Entitlements(new SecurityContext("Internal"), groups.ToImmutableHashSet(StringComparer.Ordinal));
    entitlements.Set(Tenant, subjectId, grant);
    return new RetrievalContext
    {
        TenantId = Tenant,
        SubjectId = subjectId,
        Security = grant.Security,
        Groups = grant.Groups,
        AclPolicyVersion = grant.PolicyVersion,
        IndexGeneration = g2.Id,
        PhysicalIndexName = g2.PhysicalIndexName,
        RequestId = "req-" + Guid.NewGuid().ToString("N")[..8],
    };
}

var agent = new ChatClientAgent(new OfflineExtractiveChatClient(), instructions: "Answer from the HR policies.");
var sessions = new InMemoryPartitionedAgentSessionStore();
var aliceContext = ContextFor("usr-alice", AliceGroup);
foreach (var sessionId in new[] { "s-1", "s-2" })
{
    await sessions.SaveSessionAsync(agent, SmartDocsSessionKeys.For(aliceContext, sessionId), await agent.CreateSessionAsync());
}
await sessions.SaveSessionAsync(agent, SmartDocsSessionKeys.For(ContextFor("user-42"), "s-1"), await agent.CreateSessionAsync());
Console.WriteLine($"Agent sessions: alice {sessions.CountFor(Tenant, "usr-alice")}, user-42 {sessions.CountFor(Tenant, "user-42")}.");
Console.WriteLine();

// --- 2. Run grounded queries and log them to the audit store ---

var auditStore = new InMemoryAuditRecordStore();
var answers = new Dictionary<string, (RetrievalContext Context, ExplanationContext Explanation)>(StringComparer.Ordinal);

async Task RunQueryAsync(string queryId, string query, string answer, string citedChunkId, string userId, params string[] groups)
{
    var context = ContextFor(userId, groups);
    var started = DateTimeOffset.UtcNow;
    // Store exit: the guard keeps only rows of the caller's tenant, at their published
    // version, that the caller may see (alice's superseded v1 row is dropped here).
    var raw = await store.SearchAsync(Embed(query), topK: 4, context.ToFilter());
    var hits = (await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, context, raw)).Permitted;
    var cited = corpus.Last(c => c.ChunkId == citedChunkId);
    // [Source 1] is the cited chunk; the other hits follow it in the prompt context.
    List<RetrievalResult> sources = [new(cited, 1.0), .. hits.Where(h => h.Chunk.StorageKey != cited.StorageKey)];
    var citations = CitationPipeline.ExtractCitations(answer, sources);

    var entry = new AuditEntry(
        TimestampUtc: DateTimeOffset.UtcNow,
        Query: query,
        RetrievedChunkIds: [.. sources.Select(s => s.Chunk.ChunkId)],
        Response: answer,
        Citations: citations,
        FaithfulnessScore: 0.95,
        UserId: context.SubjectId,
        QueryId: queryId,
        TenantId: context.TenantId,
        SubjectId: userId,   // the data subject of this question: here the asker themself
        ModelId: "gpt-4o-2024-11-20",
        Strategy: "dense",
        StartedUtc: started,
        LatencyMs: 12,
        QuerySha256: CitationEvidence.Sha256(query),
        ResponseSha256: CitationEvidence.Sha256(answer),
        RetrievedChunkSha256: [.. sources.Select(s => CitationEvidence.Sha256(s.Chunk.Text))],
        RequestId: context.RequestId,
        AclPolicyVersion: context.AclPolicyVersion,
        IndexGeneration: context.IndexGeneration,
        RetrievedEvidence: [.. sources.Select(s => s.ToEvidence())]);
    auditStore.Put(queryId, entry);
    answers[queryId] = (context, new ExplanationContext(answer, 0.95, citations, [$"retrieved {sources.Count} sources from {context.IndexGeneration}"],
        "gpt-4o", "2024-11-20"));
    Console.WriteLine($"  [{queryId}] \"{query}\" -> {sources.Count} sources, logged with {citations.Count} pinned citation(s).");
}

Console.WriteLine("--- Queries (logged to the EU AI Act audit store) ---");
await RunQueryAsync("q-1001", "How many vacation days do I get?",
    "You are entitled to 25 vacation days per year. [Source 1]", "hr-001#0", userId: "user-42");
await RunQueryAsync("q-1002", "How far in advance must I request vacation?",
    "Vacation requests must be submitted at least two weeks in advance. [Source 1]", "hr-001#1", userId: "user-42");
await RunQueryAsync("q-1003", "What accommodation did I request?",
    "You requested a standing desk from March 2026. [Source 1]", "usr-alice#0", userId: "usr-alice", AliceGroup);

var sample = (await auditStore.GetAsync("q-1003"))!;
var pin = sample.RetrievedEvidence![0];
Console.WriteLine($"  Audit row q-1003: tenant={sample.TenantId} subject={sample.SubjectId} request={sample.RequestId}");
Console.WriteLine($"    generation={sample.IndexGeneration} acl={sample.AclPolicyVersion![..12]}… query-sha256={sample.QuerySha256![..12]}…");
Console.WriteLine($"    evidence[0]={pin.StorageKey} sha256={pin.ContentSha256[..12]}… citation pins the same row: {CitationEvidence.Pins(sample.Citations[0], pin)}");
Console.WriteLine();

// --- 3. Honor a GDPR Article 17 erasure request for alice ---

Console.WriteLine("--- GDPR erasure (deletion pipeline) ---");
var request = new ErasureRequest(
    RequestId: "req-7788",
    SubjectId: "usr-alice",
    RequestedBy: "dpo@contoso.example",
    ReceivedAt: DateTimeOffset.UtcNow.AddMinutes(-5));

var pipeline = new GdprDeletionPipeline(
    [
        new KeyedErasureStore("source-repository", ErasureStage.Source, inventory,
            f => f.SourceDocumentIds,
            (id, _) => Task.FromResult(sourceRepository.ContainsKey(id)),
            (id, _) => { sourceRepository.Remove(id); return Task.CompletedTask; }),
        new KeyedErasureStore("document-records", ErasureStage.Source, inventory,
            f => f.SourceDocumentIds,
            async (id, ct) => await docStore.GetAsync(id, ct) is not null,
            (id, _) => { docStore.Remove(id); return Task.CompletedTask; }),
        // Every generation that is not Collected: Published g2 and the Retired g1 kept for rollback.
        new GenerationAwareErasureStore(generations, provisioner, documents, erasureLog, inventory, probeVector: Embed("probe")),
        KeyedErasureStore.ForChunkLookup(lookup, inventory, (id, _) => { lookup.Remove(id); return Task.CompletedTask; }),
        KeyedErasureStore.ForGraph(inventory,
            (id, _) => Task.FromResult(graphEntities.Contains(id)),
            (id, _) => { graphEntities.Remove(id); return Task.CompletedTask; }),
        KeyedErasureStore.ForConversationState(conversations, inventory),
        new AgentSessionErasureStore(sessions, Tenant),
        new AuditLogRedactionStore(auditStore),
    ],
    audit: e => Console.WriteLine($"  [audit] request {e.RequestId}: {e.Stores.Count} store(s), complete={e.Complete}"));

var deletion = await pipeline.RunAsync(request);
foreach (var line in deletion.Stores)
{
    var action = line.RecordsRedacted is { } r ? $"redacted {r}" : $"erased {line.RecordsErased}";
    Console.WriteLine($"  {line.Stage,-14} {line.Name,-20} {action,-12} remaining {line.Remaining}  verified {line.Verified}");
    foreach (var generation in line.Generations ?? [])
    {
        Console.WriteLine($"  {"",-14}   {generation.GenerationId} ({generation.State}): {generation.RowsErased} row(s)");
    }
}

// Re-running the same request is idempotent: everything verifies, nothing new is erased.
var rerun = await pipeline.RunAsync(request);
Console.WriteLine($"  Re-run of {rerun.RequestId}: complete={rerun.Complete}, erased again={rerun.Stores.Sum(s => s.RecordsErased ?? 0) - deletion.Stores.Sum(s => s.RecordsErased ?? 0)}");

var tombstones = new List<ErasureTombstone>();
await foreach (var tombstone in erasureLog.ReadSinceAsync(0))
{
    tombstones.Add(tombstone);
}
Console.WriteLine($"  Erasure log: {tombstones.Count} tombstone(s) under {tombstones[0].ReceiptId} ({tombstones[0].TenantId}/{tombstones[0].DocumentId}).");

var stillServed = await lookup.GetByIdAsync("usr-alice#0");
var stillRetrieved = (await store.SearchAsync(Embed("standing desk"), topK: 10)).Any(h => h.Chunk.DocumentId == "usr-alice");
var auditRow = await auditStore.GetAsync("q-1003");
Console.WriteLine($"  get_chunk(usr-alice#0) after erasure: {(stillServed is null ? "not found" : "STILL SERVED")}");
Console.WriteLine($"  Vector search on {g2.Id} returns alice's chunks: {stillRetrieved}");
Console.WriteLine($"  Agent sessions left for alice: {sessions.CountFor(Tenant, "usr-alice")} (user-42 keeps {sessions.CountFor(Tenant, "user-42")})");
Console.WriteLine($"  Audit row q-1003 query now: '{auditRow?.Query}' (subject {auditRow?.SubjectId ?? "cleared"}, evidence ids kept: {auditRow?.RetrievedEvidence?.Count})");
Console.WriteLine();

// --- 4. Roll back to the retired generation: the erasure holds ---

Console.WriteLine("--- Rollback ---");
var restored = await lifecycle.RollbackAsync(g1.Id, (await pointer.ReadAsync())!.Value);
var afterRollback = (await provisioner.Open(restored).SearchAsync(Embed("standing desk"), topK: 10)).Any(h => h.Chunk.DocumentId == "usr-alice");
Console.WriteLine($"  Active generation is {restored.Id} again ({restored.State}); alice's chunks retrievable: {afterRollback}");
Console.WriteLine();

// --- 5. Signed erasure receipt (chapter JSON shape) ---

Console.WriteLine("--- Signed erasure receipt ---");
var receiptGen = new ErasureReceiptGenerator(receiptSigner);
var receipt = receiptGen.Build(deletion);
var receiptJson = ErasureReceiptGenerator.ToJson(receipt);
Console.WriteLine(receiptJson);

// What the subject holds: the receipt JSON and the published public key.
var publishedKeys = new Dictionary<string, string> { [receiptSigner.KeyId] = receiptSigner.ExportPublicKeyPem() };
var asReceived = ErasureReceiptGenerator.FromJson(receiptJson);
Console.WriteLine($"  Verifies with the published public key ({asReceived.KeyId}): {ErasureReceiptVerifier.Verify(asReceived, publishedKeys)}");
Console.WriteLine($"  Tampered copy verifies: {ErasureReceiptVerifier.Verify(asReceived with { SlaMet = !asReceived.SlaMet }, publishedKeys)}");
Console.WriteLine();

// --- 6. Replay through CitationReauthorizer ---

Console.WriteLine("--- Replay (explanation panel, compliance dashboard) ---");
var reauthorizer = new CitationReauthorizer(guard);
var panel = new ExplanationPanel(new FixedRiskClassifier(RiskClassification.High), reauthorizer);

// Alice reopens the explanation of q-1003 from her history: the cited row is erased.
var (aliceAsked, aliceExplanation) = answers["q-1003"];
var aliceRows = await CurrentRowsAsync(aliceExplanation.Citations);
var aliceView = await panel.RenderReplayAsync(aliceAsked, aliceExplanation, aliceRows);
Console.WriteLine($"  q-1003 panel: withheld={aliceView.AnswerWithheld} ({aliceView.WithheldCount} citation), answer: {aliceView.Answer}");
Console.WriteLine($"    citation [Source 1] status {aliceView.CitedChunks[0].Status}, pin kept: {aliceView.Evidence[0].StorageKey}");

// A reviewer drills from the dashboard into q-1001's audit row.
var dashboard = new ComplianceDashboard(reauthorizer: reauthorizer);
var replay = await dashboard.ReplayAsync(ContextFor("user-42"), (await auditStore.GetAsync("q-1001"))!, lookup);
Console.WriteLine($"  q-1001 audit replay: withheld={replay.AnswerWithheld}, acl changed={replay.AclChangedSinceAnswer}, generation={replay.IndexGeneration}");
Console.WriteLine($"    response: {replay.Response}");
Console.WriteLine();

// --- 7. Trace a historical answer back to its sources ---

Console.WriteLine("--- Citation auditor (trace q-1001) ---");
var auditor = new CitationAuditor(auditStore, lookup, docStore, signer);
var trace = await auditor.TraceAsync("q-1001");
Console.WriteLine($"  Query: {trace.QueryId}");
Console.WriteLine($"  Answer: {trace.Answer}");
foreach (var step in trace.Chain)
{
    Console.WriteLine(
        $"    [Source {step.CitationN}] {step.ChunkId} ({step.SourceUri}) " +
        $"modified {step.ModifiedAt:yyyy-MM-dd} — signature valid: {step.SignatureValid}, generation {step.PinnedIndexGeneration}");
}
Console.WriteLine();

// --- 8. Render and sign the live model card ---

Console.WriteLine("--- Model card (live snapshot, signed) ---");
var modelRegistry = new StubModelRegistry();
var corpusInventory = new StubCorpusInventory();
var profile = new ModelCardProfile(
    SystemName: "SmartDocs RAG",
    Version: "2.1.0",
    IntendedUse: "Answer employee questions over internal HR, technical, and legal corpora with cited sources.",
    PerformanceMetrics:
    [
        new MetricEntry("faithfulness", 0.94),
        new MetricEntry("recall@5", 0.88),
    ],
    KnownFailureModes:
    [
        "May abstain when retrieval score is below threshold.",
        "Does not read images or tables embedded in source PDFs.",
    ],
    OperationalControls:
    [
        "Every answer carries source citations and a logged audit trace.",
        "PII detected at ingest is redacted before indexing.",
        "Cross-tenant retrieval is blocked post-retrieval by the tenant guard.",
        "Replayed answers are reauthorized; erased or revoked evidence is withheld.",
    ]);

var cardGen = new ModelCardGenerator(
    modelRegistry,
    corpusInventory,
    new MarkdownModelCardRenderer(),
    ModelCardGenerator.HmacSigner(cardKey),
    profile);

var (markdown, cardSignature) = await cardGen.GenerateSignedAsync();
Console.WriteLine(markdown);
Console.WriteLine($"Detached signature (HMAC-SHA256): {cardSignature}");
Console.WriteLine();

Console.WriteLine("Done.");
return;

// The cited rows as the chunk lookup holds them now: an erased row is simply absent.
async Task<IReadOnlyList<RetrievalResult>> CurrentRowsAsync(IReadOnlyList<Citation> citations)
{
    var rows = new List<RetrievalResult>();
    foreach (var citation in citations)
    {
        if (await lookup.GetByIdAsync(citation.ChunkId) is { } chunk)
        {
            rows.Add(new RetrievalResult(chunk, 1.0));
        }
    }
    return rows;
}

// --- Agent-session erasure adapter (sample only) ---

// IErasureStore over the partitioned agent-session store. It lives in the sample, not in
// SmartDocs.Operations: Operations does not reference the agent layer, and the API host
// runs no agents. One subject belongs to one tenant here; the session key's subject
// partition is the OIDC sub, which for a user's own sessions is the data subject.
sealed class AgentSessionErasureStore(InMemoryPartitionedAgentSessionStore sessions, string tenantId, string name = "agent-sessions") : IErasureStore
{
    public string Name { get; } = name;

    public ErasureStage Stage => ErasureStage.Derived;

    public ErasureEffect Effect => ErasureEffect.Erased;

    public Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default) =>
        sessions.DeleteAllForSubjectAsync(tenantId, subjectId, cancellationToken);

    public Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default) =>
        Task.FromResult(sessions.CountFor(tenantId, subjectId));
}

// --- Erasable chunk lookup ---

// The chunk lookup behind get_chunk and the citation auditor. Like
// InMemoryChunkLookup, but with a Remove so the erasure path can reach it.
sealed class ErasableChunkLookup(IEnumerable<DocumentChunk> chunks) : IChunkLookup
{
    private readonly Dictionary<string, DocumentChunk> _byId = chunks
        .GroupBy(c => c.ChunkId, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

    public Task<DocumentChunk?> GetByIdAsync(string chunkId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_byId.GetValueOrDefault(chunkId));

    public void Remove(string chunkId) => _byId.Remove(chunkId);
}

// --- Security alerts go to the console in this offline sample ---

sealed class ConsoleAlertSink : ISecurityAlertSink
{
    public Task RaiseAsync(SecurityIncident incident, CancellationToken cancellationToken = default)
    {
        Console.WriteLine($"  [alert] {incident}");
        return Task.CompletedTask;
    }
}

// --- Offline stub ports for the model card ---

sealed class StubModelRegistry : IModelRegistry
{
    public Task<IReadOnlyList<ModelEntry>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        // Offline stub: a fixed, DATED record — which is the whole point of a model
        // card (Chapter 24: pin the dated version, never the alias). The id is a
        // now-retired one on purpose; a real IModelRegistry reads name + version
        // from the live deployment (deploy/modules/openai.bicep now targets
        // gpt-5.6-terra on the platform-default version), and a card must keep
        // recording what WAS deployed after the model is retired.
        IReadOnlyList<ModelEntry> models =
        [
            new("chat", "gpt-4o", "2024-11-20"),
            new("embedding", "text-embedding-3-small", "1"),
            new("reranker", "bge-reranker-v2-m3", "1.0"),
        ];
        return Task.FromResult(models);
    }
}

sealed class StubCorpusInventory : ICorpusInventory
{
    public Task<IReadOnlyList<DataSourceEntry>> GetDataSourcesAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DataSourceEntry> sources =
        [
            new("hr-policies", 42, "Internal"),
            new("technical-docs", 118, "Internal"),
            new("legal-contracts", 27, "Confidential"),
        ];
        return Task.FromResult(sources);
    }
}
