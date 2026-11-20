using SmartDocs.Core.Conversations;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;
using SmartDocs.Mcp;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Operations;

public sealed class GdprErasurePipelineTests
{
    private static readonly DateTimeOffset Received = new(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly ReadOnlyMemory<float> Probe = new float[] { 1f, 0f };

    private static ErasureRequest Request(string id = "req-1") =>
        new(id, "usr-alice", "dpo@contoso.com", Received);

    private static DocumentChunk Chunk(string docId, string chunkId, string text) =>
        new(chunkId, docId, 0, text, 0, text.Length,
            new DocumentMetadata(docId, "hr", "HR", "Office", "Internal", "Policy", 2026, "a", new DateOnly(2026, 5, 1), "T"));

    private static EmbeddedChunk Embedded(DocumentChunk c) => new(c, Probe, "stub");

    /// <summary>A store whose behaviour each test scripts, and that logs every call.</summary>
    private sealed class ScriptedStore(string name, ErasureStage stage, List<string> log) : IErasureStore
    {
        public int Remaining { get; set; }
        public int ErasedPerCall { get; set; }
        public int FailuresLeft { get; set; }
        public bool ClearsOnErase { get; set; }
        public int EraseCalls { get; private set; }
        public string Name { get; } = name;
        public ErasureStage Stage { get; } = stage;
        public ErasureEffect Effect => ErasureEffect.Erased;

        public Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default)
        {
            log.Add($"erase:{Name}");
            EraseCalls++;
            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                throw new InvalidOperationException("store unavailable");
            }
            if (ClearsOnErase)
            {
                Remaining = 0;
            }
            return Task.FromResult(ErasedPerCall);
        }

        public Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Remaining);
    }

    [Fact]
    public async Task Vector_store_erasure_finds_the_subjects_points_from_the_inventory_and_verifies()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(
        [
            Embedded(Chunk("usr-alice", "usr-alice#0", "Alice requested a standing desk.")),
            // Re-ingested under a new chunk id: no caller-supplied list would contain it.
            Embedded(Chunk("usr-alice", "usr-alice#v2-0", "Alice requested a standing desk (v2).")),
            Embedded(Chunk("hr-001", "hr-001#3", "Approved for Alice by HR.")),
            Embedded(Chunk("hr-001", "hr-001#0", "25 vacation days per year.")),
        ]);
        var inventory = new InMemorySubjectDataInventory();
        inventory.AddSourceDocument("usr-alice", "usr-alice");
        inventory.AddChunk("usr-alice", "usr-alice#0", "usr-alice");
        inventory.AddChunk("usr-alice", "hr-001#3", "hr-001");

        DeletionAuditEntry? audited = null;
        var pipeline = new GdprDeletionPipeline(
            [new VectorStoreErasureStore(store, inventory, Probe)], e => audited = e);

        var entry = await pipeline.RunAsync(Request());

        Assert.True(entry.Complete);
        var line = Assert.Single(entry.Stores);
        Assert.Equal("vector-store", line.Name);
        Assert.Equal(3, line.RecordsErased);
        Assert.Equal(0, line.Remaining);
        Assert.True(line.Verified);
        Assert.Same(entry, audited);

        var left = await store.SearchAsync(Probe, topK: 10);
        Assert.Equal(["hr-001#0"], left.Select(r => r.Chunk.ChunkId));
    }

    [Fact]
    public async Task Erased_count_is_what_was_present_not_what_the_inventory_listed()
    {
        var inventory = new InMemorySubjectDataInventory();
        inventory.AddChunk("usr-alice", "ghost#0", "ghost");
        var pipeline = new GdprDeletionPipeline(
            [new VectorStoreErasureStore(new InMemoryVectorStore(), inventory, Probe)], _ => { });

        var entry = await pipeline.RunAsync(Request());

        Assert.Equal(0, Assert.Single(entry.Stores).RecordsErased);
        Assert.True(entry.Complete);
    }

    [Fact]
    public async Task Stores_run_sources_first_then_indexes_then_derived_then_audit()
    {
        var log = new List<string>();
        var pipeline = new GdprDeletionPipeline(
        [
            new ScriptedStore("audit", ErasureStage.AuditRedaction, log),
            new ScriptedStore("cache", ErasureStage.Derived, log),
            new ScriptedStore("vector", ErasureStage.Index, log),
            new ScriptedStore("source", ErasureStage.Source, log),
            new ScriptedStore("graph", ErasureStage.Index, log),
        ], _ => { });

        var entry = await pipeline.RunAsync(Request());

        Assert.Equal(["erase:source", "erase:vector", "erase:graph", "erase:cache", "erase:audit"], log);
        Assert.Equal(["source", "vector", "graph", "cache", "audit"], entry.Stores.Select(s => s.Name));
        Assert.True(entry.Complete);
    }

    [Fact]
    public async Task A_store_that_fails_verification_stops_the_run_before_derived_stores()
    {
        var log = new List<string>();
        var source = new ScriptedStore("source", ErasureStage.Source, log) { ErasedPerCall = 1, Remaining = 1 };
        var cache = new ScriptedStore("cache", ErasureStage.Derived, log);
        var pipeline = new GdprDeletionPipeline([source, cache], _ => { });

        var entry = await pipeline.RunAsync(Request());

        Assert.False(entry.Complete);
        var line = Assert.Single(entry.Stores);
        Assert.False(line.Verified);
        Assert.Equal(1, line.Remaining);
        Assert.Equal(0, cache.EraseCalls);
        Assert.Throws<InvalidOperationException>(
            () => new ErasureReceiptGenerator(EcdsaErasureReceiptSigner.Create("k")).Build(entry));
    }

    [Fact]
    public async Task A_failing_store_is_recorded_and_the_request_resumes_without_redoing_verified_stores()
    {
        var log = new List<string>();
        var source = new ScriptedStore("source", ErasureStage.Source, log) { ErasedPerCall = 2 };
        var graph = new ScriptedStore("graph", ErasureStage.Index, log) { ErasedPerCall = 1, FailuresLeft = 1 };
        var journal = new InMemoryErasureJournal();
        var audits = new List<DeletionAuditEntry>();
        var pipeline = new GdprDeletionPipeline([source, graph], audits.Add, journal);

        var first = await pipeline.RunAsync(Request());
        Assert.False(first.Complete);
        Assert.Contains("store unavailable", first.Stores[1].Error, StringComparison.Ordinal);
        Assert.Null(first.Stores[1].Remaining);

        var second = await pipeline.RunAsync(Request());
        Assert.True(second.Complete);
        Assert.Equal(1, source.EraseCalls); // verified in run 1, only re-verified in run 2
        Assert.Equal(2, second.Stores[0].RecordsErased);
        Assert.Equal(1, second.Stores[1].RecordsErased);
        Assert.Equal(2, audits.Count); // every run is audited, complete or not
    }

    [Fact]
    public async Task A_verified_store_whose_data_came_back_is_erased_again_on_resume()
    {
        var log = new List<string>();
        var source = new ScriptedStore("source", ErasureStage.Source, log) { ErasedPerCall = 1, ClearsOnErase = true };
        var pipeline = new GdprDeletionPipeline([source], _ => { }, new InMemoryErasureJournal());
        await pipeline.RunAsync(Request());

        source.Remaining = 1; // e.g. a restored backup brought a record back
        var entry = await pipeline.RunAsync(Request());

        Assert.Equal(2, source.EraseCalls);
        Assert.True(entry.Complete);
        Assert.Equal(2, entry.Stores[0].RecordsErased); // both erasures accounted for
    }

    [Fact]
    public async Task Audit_log_is_redacted_in_place_for_the_subject_only()
    {
        var audit = new InMemoryAuditRecordStore();
        var citation = new Citation("Alice gets a standing desk.", 1, "usr-alice#0", "usr-alice", "T", "SUPPORTED");
        audit.Put("q-1", new AuditEntry(Received, "What did I request?", ["usr-alice#0"], "A standing desk.", [citation], 0.9, "usr-alice"));
        audit.Put("q-2", new AuditEntry(Received, "Vacation days?", ["hr-001#0"], "25.", [], 0.9, "user-42"));
        var store = new AuditLogRedactionStore(audit);

        Assert.Equal(1, await store.EraseAsync("usr-alice"));
        Assert.Equal(0, await store.CountRemainingAsync("usr-alice"));
        Assert.Equal(0, await store.EraseAsync("usr-alice")); // idempotent

        var redacted = await audit.GetAsync("q-1");
        Assert.NotNull(redacted);
        Assert.Equal(InMemoryAuditRecordStore.RedactedText, redacted.Query);
        Assert.Equal(InMemoryAuditRecordStore.RedactedText, redacted.Response);
        Assert.Equal(InMemoryAuditRecordStore.RedactedText, Assert.Single(redacted.Citations).ClaimText);
        Assert.Null(redacted.UserId);
        Assert.Equal(["usr-alice#0"], redacted.RetrievedChunkIds); // minimal record kept
        Assert.Equal("Vacation days?", (await audit.GetAsync("q-2"))!.Query);
    }

    [Fact]
    public async Task Keyed_adapters_erase_and_verify_chunk_lookup_conversations_graph_and_consent()
    {
        var inventory = new InMemorySubjectDataInventory();
        inventory.AddChunk("usr-alice", "usr-alice#0", "usr-alice");
        inventory.AddConversation("usr-alice", "conv-1");
        inventory.AddGraphEntity("usr-alice", "entity-alice");

        var chunks = new Dictionary<string, DocumentChunk>(StringComparer.Ordinal)
        {
            ["usr-alice#0"] = Chunk("usr-alice", "usr-alice#0", "Alice"),
        };
        var lookup = new InMemoryChunkLookup(chunks.Values);
        var removed = new List<string>();
        var conversations = new InMemoryConversationStateStore();
        await conversations.SetAsync("conv-1", "{}", TimeSpan.FromDays(1));
        var graph = new HashSet<string>(StringComparer.Ordinal) { "entity-alice", "entity-acme" };
        var consents = new ConsentRegistry();
        await consents.RecordAsync("usr-alice", "core-search", "v1");
        await consents.RecordAsync("usr-alice", "analytics", "v1");

        var lookupStore = KeyedErasureStore.ForChunkLookup(
            new RemovableLookup(lookup, removed), inventory,
            (id, _) => { removed.Add(id); return Task.CompletedTask; });
        var pipeline = new GdprDeletionPipeline(
        [
            lookupStore,
            KeyedErasureStore.ForGraph(inventory,
                (id, _) => Task.FromResult(graph.Contains(id)),
                (id, _) => { graph.Remove(id); return Task.CompletedTask; }),
            KeyedErasureStore.ForConversationState(conversations, inventory),
            new ConsentLedgerErasureStore(consents),
        ], _ => { });

        var entry = await pipeline.RunAsync(Request());

        Assert.True(entry.Complete);
        Assert.All(entry.Stores, s => Assert.True(s.Verified));
        Assert.Equal(
            [("chunk-lookup", 1), ("graph-store", 1), ("conversation-state", 1), ("consent-ledger", 2)],
            entry.Stores.Select(s => (s.Name, s.RecordsErased ?? -1)));
        Assert.Null(await conversations.GetAsync("conv-1"));
        Assert.Equal(["entity-acme"], graph);
    }

    /// <summary>Chunk lookup that hides removed ids (InMemoryChunkLookup has no remove).</summary>
    private sealed class RemovableLookup(InMemoryChunkLookup inner, List<string> removed) : SmartDocs.Core.Abstractions.IChunkLookup
    {
        public Task<DocumentChunk?> GetByIdAsync(string chunkId, CancellationToken cancellationToken = default) =>
            removed.Contains(chunkId) ? Task.FromResult<DocumentChunk?>(null) : inner.GetByIdAsync(chunkId, cancellationToken);
    }

    [Fact]
    public void Pipeline_rejects_duplicate_store_names_and_an_empty_inventory()
    {
        var log = new List<string>();
        Assert.Throws<ArgumentException>(() => new GdprDeletionPipeline(
            [new ScriptedStore("a", ErasureStage.Source, log), new ScriptedStore("a", ErasureStage.Index, log)], _ => { }));
        Assert.Throws<ArgumentException>(() => new GdprDeletionPipeline([], _ => { }));
    }

    /// <summary>Records the token each call receives.</summary>
    private sealed class TokenRecordingStore(string name, ErasureStage stage) : IErasureStore
    {
        public List<CancellationToken> Tokens { get; } = [];
        public string Name { get; } = name;
        public ErasureStage Stage { get; } = stage;
        public ErasureEffect Effect => ErasureEffect.Erased;

        public Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            return Task.FromResult(1);
        }

        public Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            return Task.FromResult(0);
        }
    }

    [Fact]
    public async Task Every_store_call_receives_the_request_cancellation_token()
    {
        using var cts = new CancellationTokenSource();
        var source = new TokenRecordingStore("source", ErasureStage.Source);
        var graph = new TokenRecordingStore("graph", ErasureStage.Index);
        var audit = new TokenRecordingStore("audit", ErasureStage.AuditRedaction);
        var pipeline = new GdprDeletionPipeline([source, graph, audit], _ => { });

        await pipeline.RunAsync(Request(), cts.Token);

        foreach (var store in new[] { source, graph, audit })
        {
            Assert.NotEmpty(store.Tokens);
            Assert.All(store.Tokens, t => Assert.Equal(cts.Token, t));
        }
    }

    [Fact]
    public async Task Graph_adapter_reads_the_entity_ids_once_per_call_and_passes_the_token()
    {
        using var cts = new CancellationTokenSource();
        var inventory = new InMemorySubjectDataInventory();
        inventory.AddGraphEntity("usr-alice", "entity-alice");
        var entities = new HashSet<string>(StringComparer.Ordinal) { "entity-alice", "entity-hr" };
        var deleteTokens = new List<CancellationToken>();
        var graph = KeyedErasureStore.ForGraph(inventory,
            (id, _) => Task.FromResult(entities.Contains(id)),
            (id, ct) => { deleteTokens.Add(ct); entities.Remove(id); return Task.CompletedTask; });

        var entry = await new GdprDeletionPipeline([graph], _ => { }).RunAsync(Request(), cts.Token);

        Assert.True(entry.Complete);
        Assert.Equal(1, entry.Stores.Single().RecordsErased);
        Assert.Equal([cts.Token], deleteTokens);
        Assert.Equal(["entity-hr"], entities);
    }

    [Fact]
    public async Task Audit_rows_about_the_data_subject_are_redacted_even_when_someone_else_asked()
    {
        // UserId is the authenticated principal (the OIDC sub); SubjectId is the GDPR data
        // subject the request concerned. An HR agent's question about alice is alice's data.
        var audit = new InMemoryAuditRecordStore();
        var chunk = Chunk("usr-alice", "usr-alice#0", "Alice requested a standing desk.");
        var evidence = chunk.ToEvidence();
        audit.Put("q-7", new AuditEntry(Received, "What did alice request?", [chunk.ChunkId], "A standing desk.", [], 0.9, "hr-agent-9",
            QueryId: "q-7", TenantId: "tenant-a", SubjectId: "usr-alice",
            QuerySha256: CitationEvidence.Sha256("What did alice request?"),
            ResponseSha256: CitationEvidence.Sha256("A standing desk."),
            PromptSha256: new string('c', 64),
            RetrievedChunkSha256: [evidence.ContentSha256],
            RetrievedEvidence: [evidence]));
        audit.Put("q-8", new AuditEntry(Received, "Vacation days?", ["hr-001#0"], "25.", [], 0.9, "hr-agent-9", SubjectId: "usr-bob"));
        var store = new AuditLogRedactionStore(audit);

        Assert.Equal(1, await store.CountRemainingAsync("usr-alice"));
        Assert.Equal(1, await store.EraseAsync("usr-alice"));
        Assert.Equal(0, await store.CountRemainingAsync("usr-alice"));
        Assert.Equal(0, await store.EraseAsync("usr-alice"));

        var redacted = (await audit.GetAsync("q-7"))!;
        Assert.Equal(InMemoryAuditRecordStore.RedactedText, redacted.Query);
        Assert.Equal(InMemoryAuditRecordStore.RedactedText, redacted.Response);
        Assert.Null(redacted.SubjectId);
        Assert.Null(redacted.UserId);
        // Hashes of the redacted text would let a short query be guessed back.
        Assert.Null(redacted.QuerySha256);
        Assert.Null(redacted.ResponseSha256);
        Assert.Null(redacted.PromptSha256);
        // The evidence identity (ids and chunk hashes) is the minimal record of behaviour; it stays.
        Assert.Equal([evidence], redacted.RetrievedEvidence);
        Assert.Equal("tenant-a", redacted.TenantId);
        Assert.Equal("usr-bob", (await audit.GetAsync("q-8"))!.SubjectId);
    }

    [Fact]
    public async Task Audit_redaction_blanks_citation_titles_and_evidence_section_paths()
    {
        // A document title or a section heading can name the subject ("Alice Martin - medical leave").
        var audit = new InMemoryAuditRecordStore();
        var chunk = Chunk("usr-alice", "usr-alice#0", "Alice requested a standing desk.") with
        {
            Locator = new EvidenceLocator(0, 32, PageNumber: 3, SectionPath: "Employees > Alice Martin > Requests"),
        };
        var evidence = chunk.ToEvidence();
        var citation = new Citation("Alice gets a standing desk.", 1, chunk.ChunkId, chunk.DocumentId, "Alice Martin - workplace requests",
            CitationStatus.Supported, evidence.ContentSha256, 0, 32, chunk.Metadata.DocumentVersion)
        {
            TenantId = chunk.Metadata.TenantId,
        };
        audit.Put("q-9", new AuditEntry(Received, "What did I request?", [chunk.ChunkId], "A standing desk.", [citation], 0.9, "usr-alice",
            QueryId: "q-9", RetrievedEvidence: [evidence]));
        var store = new AuditLogRedactionStore(audit);

        Assert.Equal(1, await store.EraseAsync("usr-alice"));

        var redacted = (await audit.GetAsync("q-9"))!;
        var kept = Assert.Single(redacted.Citations);
        Assert.Equal(string.Empty, kept.Title);
        Assert.Equal(citation.ChunkId, kept.ChunkId);           // the target stays
        Assert.Equal(citation.ContentSha256, kept.ContentSha256);
        var pin = Assert.Single(redacted.RetrievedEvidence!);
        Assert.Null(pin.Locator.SectionPath);
        Assert.Equal(evidence with { Locator = evidence.Locator with { SectionPath = null } }, pin);
    }

    [Fact]
    public async Task Erasure_audit_entry_holds_no_erased_content_or_store_keys()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync([Embedded(Chunk("usr-alice", "usr-alice#0", "Alice requested a standing desk."))]);
        var inventory = new InMemorySubjectDataInventory();
        inventory.AddSourceDocument("usr-alice", "usr-alice");
        inventory.AddChunk("usr-alice", "usr-alice#0", "usr-alice");
        inventory.AddGraphEntity("usr-alice", "person:alice-martin");
        var entities = new HashSet<string>(StringComparer.Ordinal) { "person:alice-martin" };

        DeletionAuditEntry? audited = null;
        var pipeline = new GdprDeletionPipeline(
            [
                new VectorStoreErasureStore(store, inventory, Probe),
                KeyedErasureStore.ForGraph(inventory,
                    (id, _) => Task.FromResult(entities.Contains(id)),
                    (id, _) => { entities.Remove(id); return Task.CompletedTask; }),
            ],
            e => audited = e);
        await pipeline.RunAsync(Request());

        // The erasure log keeps the request, the subject reference and per-store
        // counts; it must not become a second copy of what was erased.
        var json = System.Text.Json.JsonSerializer.Serialize(audited);
        Assert.DoesNotContain("standing desk", json, StringComparison.Ordinal);
        Assert.DoesNotContain("usr-alice#0", json, StringComparison.Ordinal);
        Assert.DoesNotContain("alice-martin", json, StringComparison.Ordinal);
        Assert.Contains("\"SubjectId\":\"usr-alice\"", json, StringComparison.Ordinal);
    }
}
