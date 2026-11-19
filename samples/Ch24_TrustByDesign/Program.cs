// Chapter 24 — Trust by Design.
//
// End-to-end "trust by design" walkthrough wired to the real production types in
// src/SmartDocs.Operations/Compliance/*. The flow mirrors the chapter:
//
//   1. Ingest a small corpus that includes one user's content, signing each
//      chunk's provenance with the Ch 23 HMAC signer.
//   2. Run a couple of grounded queries and log them to the EU AI Act audit log.
//   3. Honor a GDPR Article 17 erasure request via the Ch 22 deletion pipeline:
//      every store in the inventory is erased (sources first), then verified.
//   4. Show the ECDSA-signed ErasureReceipt and verify it from its JSON with the
//      published public key only.
//   5. Trace a historical answer back to its sources with CitationAuditor,
//      proving each cited chunk's provenance signature.
//   6. Render and sign the live model card.
//
// Runs fully offline and exits 0. There is no chat client here: retrieval is real
// (InMemoryVectorStore + a deterministic toy embedder) but the answers are canned
// strings passed in alongside each query, so the compliance flow can be exercised
// without a model call.
//
// Run:
//   dotnet run --project samples/Ch24_TrustByDesign

using System.Text;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Conversations;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security;

Console.WriteLine("=== Ch24: Trust by Design ===");
Console.WriteLine();

// --- Shared keys / signers (would live in Key Vault in production) ---

var provenanceKey = Encoding.UTF8.GetBytes("ch24-provenance-key");
// Erasure receipts are signed with an asymmetric ECDSA P-256 key so the subject
// can verify them with the published public key alone. Generated per run here.
using var receiptSigner = EcdsaErasureReceiptSigner.Create("ch24-receipt-key-1");
var cardKey = Encoding.UTF8.GetBytes("ch24-model-card-key");

var signer = new HmacProvenanceSigner(provenanceKey);

// --- 1. Ingest a small corpus, including one user's (alice's) content ---

DocumentMetadata Meta(string id, string title, string author) => new(
    Id: id,
    Silo: "hr-policies",
    Department: "HR",
    Office: "Montreal",
    ConfidentialityLevel: "Internal",
    DocumentType: "Policy",
    FiscalYear: 2026,
    Author: author,
    LastModified: new DateOnly(2026, 5, 10),
    Title: title);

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

var hrMeta = Meta("hr-001", "Vacation Policy 2026", "HR Team");
var aliceMeta = Meta("usr-alice", "Alice — Accommodation Request", "alice@contoso.com");

var corpus = new List<DocumentChunk>
{
    SignedChunk("hr-001", 0, "Employees are entitled to 25 vacation days per year. Unused days carry over up to 5.", hrMeta),
    SignedChunk("hr-001", 1, "Vacation requests must be submitted at least two weeks in advance.", hrMeta),
    SignedChunk("usr-alice", 0, "Alice requested a standing-desk accommodation effective March 2026.", aliceMeta),
};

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

var store = new InMemoryVectorStore("hr-policies");
await store.UpsertAsync(corpus.Select(c => new EmbeddedChunk(c, Embed(c.Text), "stub-embed")));

var lookup = new ErasableChunkLookup(corpus);
var docStore = new InMemoryDocumentMetadataStore();
docStore.Put(hrMeta);
docStore.Put(aliceMeta);

// The source repository the corpus was ingested from (SharePoint / blob in
// production). Erased first, so a re-ingest cannot bring alice's chunks back.
var sourceRepository = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["hr-001"] = "hr-001.docx",
    ["usr-alice"] = "usr-alice-accommodation.docx",
};

// Ingestion records where each subject's data lands; the erasure reads it back.
var inventory = new InMemorySubjectDataInventory();
inventory.AddSourceDocument("usr-alice", "usr-alice");
foreach (var chunk in corpus.Where(c => c.DocumentId == "usr-alice"))
{
    inventory.AddChunk("usr-alice", chunk.ChunkId, chunk.DocumentId);
}

// Other places alice's data reached at runtime: a graph entity and a session.
var graphEntities = new HashSet<string>(StringComparer.Ordinal) { "entity-alice", "entity-hr" };
inventory.AddGraphEntity("usr-alice", "entity-alice");
var conversations = new InMemoryConversationStateStore();
await conversations.SetAsync("conv-alice-1", """{"turns":2}""", TimeSpan.FromDays(30));
inventory.AddConversation("usr-alice", "conv-alice-1");

Console.WriteLine($"Ingested {corpus.Count} signed chunks across 2 documents (incl. one user's content).");
Console.WriteLine();

// --- 2. Run a grounded query and log it to the audit store ---

var auditStore = new InMemoryAuditRecordStore();

async Task RunQueryAsync(string queryId, string query, string answer, string citedChunkId, int sourceIndex, string userId = "user-42")
{
    var hits = await store.SearchAsync(Embed(query), topK: 3);
    var citedChunk = corpus.First(c => c.ChunkId == citedChunkId);
    var citation = new Citation(
        ClaimText: answer,
        SourceIndex: sourceIndex,
        ChunkId: citedChunk.ChunkId,
        DocumentId: citedChunk.DocumentId,
        Title: citedChunk.Metadata.Title,
        Confidence: "SUPPORTED");

    var entry = new AuditEntry(
        TimestampUtc: DateTimeOffset.UtcNow,
        Query: query,
        RetrievedChunkIds: [.. hits.Select(h => h.Chunk.ChunkId)],
        Response: answer,
        Citations: [citation],
        FaithfulnessScore: 0.95,
        UserId: userId);
    auditStore.Put(queryId, entry);
    Console.WriteLine($"  [{queryId}] \"{query}\" -> {hits.Count} hits, logged with 1 citation.");
}

Console.WriteLine("--- Queries (logged to the EU AI Act audit store) ---");
await RunQueryAsync("q-1001", "How many vacation days do I get?",
    "You are entitled to 25 vacation days per year. [Source 1]", "hr-001#0", sourceIndex: 1);
await RunQueryAsync("q-1002", "How far in advance must I request vacation?",
    "Vacation requests must be submitted at least two weeks in advance. [Source 1]", "hr-001#1", sourceIndex: 1);
await RunQueryAsync("q-1003", "What accommodation did I request?",
    "You requested a standing desk from March 2026. [Source 1]", "usr-alice#0", sourceIndex: 1, userId: "usr-alice");
Console.WriteLine();

// --- 3. Honor a GDPR Article 17 erasure request for alice ---

Console.WriteLine("--- GDPR erasure (Ch 22 pipeline) ---");
var request = new ErasureRequest(
    RequestId: "req-7788",
    SubjectId: "usr-alice",
    RequestedBy: "dpo@contoso.com",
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
        new VectorStoreErasureStore(store, inventory, probeVector: Embed("probe")),
        KeyedErasureStore.ForChunkLookup(lookup, inventory, (id, _) => { lookup.Remove(id); return Task.CompletedTask; }),
        KeyedErasureStore.ForGraph(inventory,
            (id, _) => Task.FromResult(graphEntities.Contains(id)),
            (id, _) => { graphEntities.Remove(id); return Task.CompletedTask; }),
        KeyedErasureStore.ForConversationState(conversations, inventory),
        new AuditLogRedactionStore(auditStore),
    ],
    audit: e => Console.WriteLine($"  [audit] request {e.RequestId}: {e.Stores.Count} store(s), complete={e.Complete}"));

var deletion = await pipeline.RunAsync(request);
foreach (var line in deletion.Stores)
{
    var action = line.RecordsRedacted is { } r ? $"redacted {r}" : $"erased {line.RecordsErased}";
    Console.WriteLine($"  {line.Stage,-14} {line.Name,-20} {action,-12} remaining {line.Remaining}  verified {line.Verified}");
}

// Re-running the same request is idempotent: everything verifies, nothing new is erased.
var rerun = await pipeline.RunAsync(request);
Console.WriteLine($"  Re-run of {rerun.RequestId}: complete={rerun.Complete}, erased again={rerun.Stores.Sum(s => s.RecordsErased ?? 0) - deletion.Stores.Sum(s => s.RecordsErased ?? 0)}");

var stillServed = await lookup.GetByIdAsync("usr-alice#0");
var stillRetrieved = (await store.SearchAsync(Embed("standing desk"), topK: 10)).Any(h => h.Chunk.DocumentId == "usr-alice");
var auditRow = await auditStore.GetAsync("q-1003");
Console.WriteLine($"  get_chunk(usr-alice#0) after erasure: {(stillServed is null ? "not found" : "STILL SERVED")}");
Console.WriteLine($"  Vector search returns alice's chunks: {stillRetrieved}");
Console.WriteLine($"  Audit row q-1003 query now: '{auditRow?.Query}' (user {auditRow?.UserId ?? "cleared"})");
Console.WriteLine();

// --- 4. Signed erasure receipt (chapter JSON shape) ---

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

// --- 5. Trace a historical answer back to its sources ---

Console.WriteLine("--- Citation auditor (trace q-1001) ---");
var auditor = new CitationAuditor(auditStore, lookup, docStore, signer);
var trace = await auditor.TraceAsync("q-1001");
Console.WriteLine($"  Query: {trace.QueryId}");
Console.WriteLine($"  Answer: {trace.Answer}");
foreach (var step in trace.Chain)
{
    Console.WriteLine(
        $"    [Source {step.CitationN}] {step.ChunkId} ({step.SourceUri}) " +
        $"modified {step.ModifiedAt:yyyy-MM-dd} — signature valid: {step.SignatureValid}");
}
Console.WriteLine();

// --- 6. Render and sign the live model card ---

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

// --- Erasable chunk lookup ---

// The chunk lookup behind get_chunk and the citation auditor. Like
// InMemoryChunkLookup, but with a Remove so the erasure path can reach it.
sealed class ErasableChunkLookup(IEnumerable<DocumentChunk> chunks) : IChunkLookup
{
    private readonly Dictionary<string, DocumentChunk> _byId = chunks.ToDictionary(c => c.ChunkId, StringComparer.Ordinal);

    public Task<DocumentChunk?> GetByIdAsync(string chunkId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_byId.GetValueOrDefault(chunkId));

    public void Remove(string chunkId) => _byId.Remove(chunkId);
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
