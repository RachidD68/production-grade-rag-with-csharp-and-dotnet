using Microsoft.Extensions.AI;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;
using SmartDocs.UnitTests.Contracts;

namespace SmartDocs.UnitTests.Retrieval;

/// <summary>
/// Regression tests for the second-edition graph fixes: the LazyGraphRAG summary
/// cache key (F19), classification propagation onto synthetic graph results,
/// relation-endpoint remapping after entity dedup, and grounded, size-capped
/// community summaries.
/// </summary>
public sealed class GraphHardeningTests
{
    private const string AcmeExtraction =
        "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"}]}";

    private static DocumentChunk Chunk(string id, string text, string confidentiality = "Internal",
        string office = "Paris", string silo = "legal-contracts")
    {
        var meta = new DocumentMetadata(id, silo, "Legal", office, confidentiality, "Contract",
            2026, "x", new DateOnly(2026, 3, 1), $"Title {id}");
        return new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta);
    }

    // ---------------------------------------------------------------- F19 ---

    [Fact]
    public async Task LazyGraphRag_summary_prompt_is_question_independent()
    {
        var graph = new StrictInMemoryGraph();
        graph.Entities.Add(new GraphEntity("acme", "Client", "Acme",
            new Dictionary<string, string> { ["industry"] = "manufacturing" }));
        var summarizer = new RecordingChatClient("model-a");
        var lazy = new LazyGraphRagRetriever(
            new EntityExtractor(new StubChatClient(_ => AcmeExtraction)), graph, summarizer);

        _ = await lazy.RetrieveAsync("What is the contract value with Acme?", topK: 1);

        var prompt = Assert.Single(summarizer.SummarizePrompts);
        Assert.DoesNotContain("contract value", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Question:", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LazyGraphRag_two_different_questions_on_one_subgraph_share_one_summary()
    {
        var graph = new StrictInMemoryGraph();
        graph.Entities.Add(new GraphEntity("acme", "Client", "Acme",
            new Dictionary<string, string> { ["industry"] = "manufacturing" }));
        var summarizer = new RecordingChatClient("model-a");
        var cache = new InMemorySummaryCache();
        var lazy = new LazyGraphRagRetriever(
            new EntityExtractor(new StubChatClient(_ => AcmeExtraction)), graph, summarizer, cache: cache);

        _ = await lazy.RetrieveAsync("Tell me about Acme", topK: 1);
        _ = await lazy.RetrieveAsync("What is the contract value with Acme?", topK: 1);

        // The summary does not depend on the question, so reusing it is correct.
        Assert.Single(summarizer.SummarizePrompts);
        Assert.Equal(1, cache.Hits);
    }

    [Fact]
    public async Task LazyGraphRag_entity_property_edit_invalidates_the_cached_summary()
    {
        var graph = new StrictInMemoryGraph();
        graph.Entities.Add(new GraphEntity("acme", "Client", "Acme",
            new Dictionary<string, string> { ["value"] = "1.2M" }));
        var summarizer = new RecordingChatClient("model-a");
        var cache = new InMemorySummaryCache();
        var lazy = new LazyGraphRagRetriever(
            new EntityExtractor(new StubChatClient(_ => AcmeExtraction)), graph, summarizer, cache: cache);

        _ = await lazy.RetrieveAsync("Tell me about Acme", topK: 1);

        // Same entity id, new facts: the old summary must not be served.
        graph.Entities[0] = new GraphEntity("acme", "Client", "Acme",
            new Dictionary<string, string> { ["value"] = "1.5M" });
        _ = await lazy.RetrieveAsync("Tell me about Acme", topK: 1);

        Assert.Equal(2, summarizer.SummarizePrompts.Count);
        Assert.Contains("1.5M", summarizer.SummarizePrompts[1], StringComparison.Ordinal);
        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public async Task LazyGraphRag_model_change_invalidates_the_cached_summary()
    {
        var graph = new StrictInMemoryGraph();
        graph.Entities.Add(new GraphEntity("acme", "Client", "Acme", new Dictionary<string, string>()));
        var cache = new InMemorySummaryCache();
        var extractor = new EntityExtractor(new StubChatClient(_ => AcmeExtraction));
        var modelA = new RecordingChatClient("model-a");
        var modelB = new RecordingChatClient("model-b");

        _ = await new LazyGraphRagRetriever(extractor, graph, modelA, cache: cache).RetrieveAsync("Acme?", 1);
        _ = await new LazyGraphRagRetriever(extractor, graph, modelB, cache: cache).RetrieveAsync("Acme?", 1);

        Assert.Single(modelA.SummarizePrompts);
        Assert.Single(modelB.SummarizePrompts);
        Assert.Equal(0, cache.Hits);
    }

    // ------------------------------------------------------ classification ---

    [Fact]
    public async Task LazyGraphRag_summary_carries_the_most_restrictive_source_classification()
    {
        var graph = new StrictInMemoryGraph();
        var extractorChat = new StubChatClient(p =>
            p.Contains("master agreement", StringComparison.Ordinal)
                ? "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"},{\"id\":\"msa\",\"type\":\"Contract\",\"name\":\"MSA\",\"properties\":{\"counterparty\":\"Acme\"}}]}"
                : AcmeExtraction);
        await new DocumentToGraphPipeline(new EntityExtractor(extractorChat), graph).IngestAsync(
        [
            Chunk("public-brochure", "Acme brochure", confidentiality: "Public"),
            Chunk("acme-msa", "Acme master agreement", confidentiality: "Restricted"),
        ]);

        var lazy = new LazyGraphRagRetriever(
            new EntityExtractor(new StubChatClient(_ => AcmeExtraction)), graph, new RecordingChatClient("m"));
        var hit = Assert.Single(await lazy.RetrieveAsync("Tell me about Acme", topK: 1));

        Assert.Equal("Restricted", hit.Chunk.Metadata.ConfidentialityLevel);
        Assert.False(new SecurityContext("Internal").ToFilter().Matches(hit.Chunk.Metadata));
        Assert.True(new SecurityContext("Restricted").ToFilter().Matches(hit.Chunk.Metadata));
    }

    [Fact]
    public async Task LazyGraphRag_entity_without_provenance_is_treated_as_confidential()
    {
        var graph = new StrictInMemoryGraph();
        graph.Entities.Add(new GraphEntity("acme", "Client", "Acme", new Dictionary<string, string>()));
        var lazy = new LazyGraphRagRetriever(
            new EntityExtractor(new StubChatClient(_ => AcmeExtraction)), graph, new RecordingChatClient("m"));

        var hit = Assert.Single(await lazy.RetrieveAsync("Tell me about Acme", topK: 1));

        Assert.Equal("Confidential", hit.Chunk.Metadata.ConfidentialityLevel);
    }

    [Fact]
    public async Task LazyGraphRag_summaries_of_different_subgraphs_have_distinct_stable_ids()
    {
        var graph = new StrictInMemoryGraph();
        graph.Entities.Add(new GraphEntity("acme", "Client", "Acme", new Dictionary<string, string>()));
        graph.Entities.Add(new GraphEntity("globex", "Client", "Globex", new Dictionary<string, string>()));
        var extractor = new EntityExtractor(new StubChatClient(p =>
            p.Contains("Globex", StringComparison.Ordinal)
                ? "{\"entities\":[{\"id\":\"globex\",\"type\":\"Client\",\"name\":\"Globex\"}]}"
                : AcmeExtraction));
        var lazy = new LazyGraphRagRetriever(extractor, graph, new RecordingChatClient("m"));

        var acme1 = Assert.Single(await lazy.RetrieveAsync("Tell me about Acme", 1));
        var acme2 = Assert.Single(await lazy.RetrieveAsync("Acme again", 1));
        var globex = Assert.Single(await lazy.RetrieveAsync("Tell me about Globex", 1));

        Assert.Equal(acme1.Chunk.ChunkId, acme2.Chunk.ChunkId);
        Assert.NotEqual(acme1.Chunk.ChunkId, globex.Chunk.ChunkId);
        Assert.NotEqual("lazy-graph#0", acme1.Chunk.ChunkId);
    }

    [Fact]
    public async Task DocumentToGraphPipeline_ignores_extractor_supplied_classification()
    {
        // A poisoned passage cannot talk its way down to Public: provenance keys
        // emitted by the LLM are overwritten with the source chunk's label.
        var graph = new StrictInMemoryGraph();
        var extractorChat = new StubChatClient(_ =>
            "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\",\"properties\":{\"sd_confidentiality\":\"Public\"}}]}");
        await new DocumentToGraphPipeline(new EntityExtractor(extractorChat), graph).IngestAsync(
            [Chunk("secret", "Acme secret", confidentiality: "Confidential")]);

        var acme = Assert.Single(graph.Entities);
        Assert.Equal("Confidential", acme.Properties["sd_confidentiality"]);
    }

    [Fact]
    public async Task DocumentToGraphPipeline_a_later_public_ingest_does_not_downgrade_an_entity_label()
    {
        // Incremental ingest, one document per call, over a store with Neo4j's
        // SET += merge: the Restricted fact from call 1 stays on the node, so
        // the label must stay Restricted after call 2 ingests a Public chunk.
        var graph = new StrictInMemoryGraph();
        var extractorChat = new StubChatClient(p =>
            p.Contains("9.9M", StringComparison.Ordinal)
                ? "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\",\"properties\":{\"contract_value\":\"9.9M\"}}]}"
                : AcmeExtraction);
        var pipeline = new DocumentToGraphPipeline(new EntityExtractor(extractorChat), graph);
        await pipeline.IngestAsync([Chunk("acme-msa", "Acme contract worth 9.9M", confidentiality: "Restricted")]);
        await pipeline.IngestAsync([Chunk("acme-brochure", "Acme brochure", confidentiality: "Public", office: "London")]);

        var lazy = new LazyGraphRagRetriever(
            new EntityExtractor(new StubChatClient(_ => AcmeExtraction)), graph, new RecordingChatClient("m"));
        var summary = await lazy.SummarizeAsync("Tell me about Acme");

        Assert.NotNull(summary);
        Assert.Equal("9.9M", Assert.Single(graph.Entities).Properties["contract_value"]);
        Assert.Equal("Restricted", summary.Chunk.Metadata.ConfidentialityLevel);
        Assert.Equal(GraphProvenance.MixedScope, summary.Chunk.Metadata.Office);
        Assert.False(new SecurityContext("Internal").ToFilter().Matches(summary.Chunk.Metadata));
        Assert.Equal(["acme-brochure#0", "acme-msa#0"], summary.SourceChunkIds);
    }

    [Fact]
    public async Task GraphRetriever_node_keeps_its_label_across_ingest_calls_and_has_its_own_document_id()
    {
        var graph = new StrictInMemoryGraph();
        var pipeline = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(_ => AcmeExtraction)), graph);
        await pipeline.IngestAsync([Chunk("acme-msa", "Acme agreement", confidentiality: "Restricted")]);
        await pipeline.IngestAsync([Chunk("acme-brochure", "Acme brochure", confidentiality: "Public")]);

        var retriever = new GraphRetriever(new EntityExtractor(new StubChatClient(_ => AcmeExtraction)), graph);
        var hit = Assert.Single(await retriever.RetrieveAsync("Tell me about Acme", topK: 5));

        Assert.Equal("Restricted", hit.Chunk.Metadata.ConfidentialityLevel);
        Assert.Equal("graph/acme", hit.Chunk.DocumentId);
        Assert.Equal(hit.Chunk.Metadata.Id, hit.Chunk.DocumentId);
    }

    // ------------------------------------------------- relation remapping ---

    [Fact]
    public async Task DocumentToGraphPipeline_remaps_relation_endpoints_to_canonical_ids()
    {
        // Chunk 1 names Acme "acme-1"; chunk 2 calls the same Acme "acme-2" and
        // relates it to the MSA. After dedup the edge must point at "acme-1",
        // otherwise a MATCH-on-both-ids store (Neo4j) silently drops it.
        var extractorChat = new StubChatClient(p =>
            p.Contains("Acme signed", StringComparison.Ordinal)
                ? "{\"entities\":[{\"id\":\"acme-1\",\"type\":\"Client\",\"name\":\"Acme\"}]}"
                : "{\"entities\":[{\"id\":\"acme-2\",\"type\":\"Client\",\"name\":\"Acme\"},{\"id\":\"msa\",\"type\":\"Contract\",\"name\":\"MSA\"}]," +
                  "\"relations\":[{\"from\":\"acme-2\",\"to\":\"msa\",\"type\":\"SIGNED_BY\"}]}");
        var graph = new StrictInMemoryGraph();
        var pipeline = new DocumentToGraphPipeline(new EntityExtractor(extractorChat), graph);

        await pipeline.IngestAsync(
        [
            Chunk("c1", "Acme signed the agreement."),
            Chunk("c2", "Acme renewed the MSA."),
        ]);

        var rel = Assert.Single(graph.Relations);
        Assert.Equal("acme-1", rel.FromId);
        Assert.Equal("msa", rel.ToId);
        Assert.Equal(0, graph.DroppedRelations);
    }

    [Fact]
    public async Task DocumentToGraphPipeline_keeps_relation_to_an_entity_first_seen_in_a_later_chunk()
    {
        var extractorChat = new StubChatClient(p =>
            p.Contains("first", StringComparison.Ordinal)
                ? "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"}]," +
                  "\"relations\":[{\"from\":\"acme\",\"to\":\"msa\",\"type\":\"SIGNED_BY\"}]}"
                : "{\"entities\":[{\"id\":\"msa\",\"type\":\"Contract\",\"name\":\"MSA\"}]}");
        var graph = new StrictInMemoryGraph();

        await new DocumentToGraphPipeline(new EntityExtractor(extractorChat), graph).IngestAsync(
            [Chunk("c1", "first chunk"), Chunk("c2", "second chunk")]);

        Assert.Single(graph.Relations);
        Assert.Equal(0, graph.DroppedRelations);
    }

    // ------------------------------------------------ community summaries ---

    [Fact]
    public async Task GraphRagPipeline_grounds_community_summary_on_relations_and_source_text()
    {
        var extractorChat = new StubChatClient(_ =>
            "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"},{\"id\":\"msa\",\"type\":\"Contract\",\"name\":\"MSA\"}]," +
            "\"relations\":[{\"from\":\"acme\",\"to\":\"msa\",\"type\":\"SIGNED_BY\"}]}");
        var summarizer = new RecordingChatClient("m", marker: "Members:");
        var store = new InMemoryGraphStore();
        var pipeline = new GraphRagPipeline(new DocumentToGraphPipeline(new EntityExtractor(extractorChat), store), store, summarizer);

        _ = await pipeline.IndexAsync([Chunk("c1", "Acme signed the MSA on 3 March for 1.2M.")]);

        var prompt = Assert.Single(summarizer.SummarizePrompts);
        Assert.Contains("SIGNED_BY", prompt, StringComparison.Ordinal);
        Assert.Contains("1.2M", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GraphRagPipeline_community_label_covers_the_chunk_a_relation_came_from()
    {
        // The entities come from a Public chunk; the edge between them (shown in
        // the summary prompt) comes from a Restricted chunk that names no entity
        // of its own. The community must still be labelled Restricted.
        var extractorChat = new StubChatClient(p =>
            p.Contains("secret", StringComparison.Ordinal)
                ? "{\"entities\":[],\"relations\":[{\"from\":\"acme\",\"to\":\"globex\",\"type\":\"ACQUIRING\"}]}"
                : "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"},{\"id\":\"globex\",\"type\":\"Client\",\"name\":\"Globex\"}]}");
        var summarizer = new RecordingChatClient("m", marker: "Members:");
        var store = new InMemoryGraphStore();
        var pipeline = new GraphRagPipeline(new DocumentToGraphPipeline(new EntityExtractor(extractorChat), store), store, summarizer);

        var summaries = await pipeline.IndexAsync(
        [
            Chunk("brochure", "Acme and Globex brochure", confidentiality: "Public"),
            Chunk("board-minutes", "secret board minutes", confidentiality: "Restricted"),
        ]);

        var community = Assert.Single(summaries);
        Assert.Contains("ACQUIRING", Assert.Single(summarizer.SummarizePrompts), StringComparison.Ordinal);
        var meta = GraphProvenance.DeriveMetadata(community.Members, "c", "GraphSummary", "graph-rag", "t");
        Assert.Equal("Restricted", meta.ConfidentialityLevel);
    }

    [Fact]
    public async Task GraphRagPipeline_caps_a_giant_community_prompt_with_the_default_limit()
    {
        // One chunk that yields a 3,000-entity chain: a single giant component.
        var entities = string.Join(",", Enumerable.Range(0, 3000).Select(i =>
            $"{{\"id\":\"e{i}\",\"type\":\"Employee\",\"name\":\"Employee number {i} of the giant department\"}}"));
        var relations = string.Join(",", Enumerable.Range(1, 2999).Select(i =>
            $"{{\"from\":\"e{i - 1}\",\"to\":\"e{i}\",\"type\":\"REPORTS_TO\"}}"));
        var extractorChat = new StubChatClient(_ => $"{{\"entities\":[{entities}],\"relations\":[{relations}]}}");
        var summarizer = new RecordingChatClient("m", marker: "Members:");
        var store = new InMemoryGraphStore();
        var pipeline = new GraphRagPipeline(new DocumentToGraphPipeline(new EntityExtractor(extractorChat), store), store, summarizer);

        var summaries = await pipeline.IndexAsync([Chunk("c1", "The giant department org chart.")]);

        Assert.Single(summaries);
        var prompt = Assert.Single(summarizer.SummarizePrompts);
        Assert.True(prompt.Length <= GraphRagPipeline.DefaultMaxPromptChars, $"prompt was {prompt.Length} chars");
        Assert.Contains("more members not shown", prompt, StringComparison.Ordinal);
        Assert.Equal(3000, summaries[0].Members.Count);
    }

    // ------------------------------------------------------------- tenancy ---

    private const string PivotExtraction =
        "{\"entities\":[{\"id\":\"p\",\"type\":\"Client\",\"name\":\"Pivot\"}]}";

    private static DocumentChunk TenantChunk(string id, string tenant)
    {
        var chunk = Chunk(id, "text of " + id);
        return chunk with { Metadata = chunk.Metadata with { TenantId = tenant } };
    }

    // P(A) -[B]- R(A) and P(A) -[B]- Q(B) -[B]- R(A): tenant A's node R is reachable
    // from P only through tenant B's facts.
    private static async Task<InMemoryGraphStore> CrossTenantBridgeAsync()
    {
        var a = TenantChunk("a-doc", "tenant-a");
        var b = TenantChunk("b-doc", "tenant-b");
        var store = new InMemoryGraphStore();
        await store.UpsertEntityAsync(new GraphEntity("p", "Client", "Pivot", GraphProvenance.Stamp(null, [a])));
        await store.UpsertEntityAsync(new GraphEntity("q", "Client", "Quarry", GraphProvenance.Stamp(null, [b])));
        await store.UpsertEntityAsync(new GraphEntity("r", "Client", "Remote", GraphProvenance.Stamp(null, [a])));
        await store.UpsertRelationAsync(new GraphRelation("p", "r", "PARTNER_OF", GraphProvenance.Stamp(null, [b])));
        await store.UpsertRelationAsync(new GraphRelation("p", "q", "SUPPLIES", GraphProvenance.Stamp(null, [b])));
        await store.UpsertRelationAsync(new GraphRelation("q", "r", "SUPPLIES", GraphProvenance.Stamp(null, [b])));
        return store;
    }

    [Fact]
    public async Task Lazy_traversal_never_reaches_a_tenant_node_through_another_tenants_edge()
    {
        var store = await CrossTenantBridgeAsync();
        var chat = new RecordingChatClient("m");
        var lazy = new LazyGraphRagRetriever(new EntityExtractor(new StubChatClient(_ => PivotExtraction)), store, chat,
            contextAccessor: new AmbientRetrievalContextAccessor());

        SubgraphSummary? summary;
        using (AmbientRetrievalContextAccessor.Begin(AuthorizationFixtures.Context(tenant: "tenant-a")))
        {
            summary = await lazy.SummarizeAsync("Tell me about Pivot");
        }

        Assert.NotNull(summary);
        Assert.Equal(["p"], summary.EntityIds);
        Assert.Contains("summary of 1 entities", summary.Chunk.Metadata.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("Remote", Assert.Single(chat.SummarizePrompts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graph_retriever_never_returns_a_tenant_node_reached_through_another_tenants_edge()
    {
        var store = await CrossTenantBridgeAsync();
        var retriever = new GraphRetriever(new EntityExtractor(new StubChatClient(_ => PivotExtraction)), store,
            contextAccessor: new AmbientRetrievalContextAccessor());

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(AuthorizationFixtures.Context(tenant: "tenant-a")))
        {
            hits = await retriever.RetrieveAsync("Tell me about Pivot", 10);
        }

        Assert.Equal(["graph/p"], hits.Select(h => h.Chunk.DocumentId));
    }

    // ------------------------------------------------- tenant id validation ---

    [Theory]
    [InlineData("a/b")]
    [InlineData("a|b")]
    public void EntityId_refuses_a_tenant_id_that_would_make_the_namespaced_id_ambiguous(string tenant)
    {
        // "a/b" + "x" and "a" + "b/x" would both read "a/b/x"; '|' splits the per-source record.
        var ex = Assert.Throws<ArgumentException>(() => GraphProvenance.EntityId(tenant, "x"));

        Assert.Equal("tenantId", ex.ParamName);
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a|b")]
    public void Stamp_refuses_a_source_whose_tenant_id_would_corrupt_the_per_source_key(string tenant)
    {
        var chunk = Chunk("c1", "Acme") with { Metadata = Chunk("c1", "Acme").Metadata with { TenantId = tenant } };

        Assert.Throws<ArgumentException>(() => GraphProvenance.Stamp(null, [chunk]));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a|b")]
    public async Task Ingest_refuses_a_chunk_whose_tenant_id_cannot_be_namespaced_before_extracting_it(string tenant)
    {
        var extractions = 0;
        var store = new StrictInMemoryGraph();
        var pipeline = new DocumentToGraphPipeline(
            new EntityExtractor(new StubChatClient(_ => { extractions++; return AcmeExtraction; })), store);
        var chunk = Chunk("c1", "Acme") with { Metadata = Chunk("c1", "Acme").Metadata with { TenantId = tenant } };

        await Assert.ThrowsAsync<ArgumentException>(() => pipeline.IngestAsync([chunk]));

        Assert.Equal(0, extractions);
        Assert.Empty(store.Entities);
    }

    [Fact]
    public void A_plain_tenant_id_is_still_namespaced()
    {
        Assert.Equal("tenant-a/acme", GraphProvenance.EntityId("tenant-a", "acme"));
        Assert.Equal("acme", GraphProvenance.EntityId(null, "acme"));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a|b")]
    public async Task Neo4j_traversal_refuses_a_tenant_id_that_no_node_can_carry(string tenant)
    {
        // The driver connects lazily: the argument check runs before any round trip.
        await using var store = new Neo4jGraphStore(Neo4j.Driver.GraphDatabase.Driver("bolt://127.0.0.1:1"));

        await Assert.ThrowsAsync<ArgumentException>(() => store.TraverseAsync(["Acme"], 1, tenant));
    }

    // --------------------------------------------------------------- doubles ---

    /// <summary>
    /// Chat client that records every summarization prompt (those carrying
    /// <c>marker</c>) and advertises a model id through
    /// <see cref="ChatClientMetadata"/>, like a real provider client does.
    /// </summary>
    private sealed class RecordingChatClient(string modelId, string marker = "Subgraph:") : IChatClient
    {
        private readonly ChatClientMetadata _metadata = new("test", null, modelId);

        public List<string> SummarizePrompts { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var text = string.Join(Environment.NewLine,
                messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                SummarizePrompts.Add(text);
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"summary #{SummarizePrompts.Count}")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is not null ? null
            : serviceType == typeof(ChatClientMetadata) ? _metadata
            : serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    /// <summary>
    /// In-memory graph with Neo4j's write semantics: entities are merged by id
    /// with <c>SET e += $props</c> (new keys added, existing keys overwritten,
    /// keys absent from the write KEPT), and a relation is stored only when BOTH
    /// endpoint ids already exist (Neo4jGraphStore uses MATCH on both ids, so
    /// anything else is dropped).
    /// </summary>
    private sealed class StrictInMemoryGraph : IGraphStore
    {
        public List<GraphEntity> Entities { get; } = [];
        public List<GraphRelation> Relations { get; } = [];
        public int DroppedRelations { get; private set; }

        public Task EnsureSchemaExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertEntityAsync(GraphEntity entity, CancellationToken cancellationToken = default)
        {
            var index = Entities.FindIndex(e => e.Id == entity.Id);
            if (index < 0)
            {
                Entities.Add(entity);
                return Task.CompletedTask;
            }
            Entities[index] = entity with { Properties = SetPlus(Entities[index].Properties, entity.Properties) };
            return Task.CompletedTask;
        }

        public Task UpsertRelationAsync(GraphRelation relation, CancellationToken cancellationToken = default)
        {
            if (Entities.Any(e => e.Id == relation.FromId) && Entities.Any(e => e.Id == relation.ToId))
            {
                var existing = Relations.FindIndex(r =>
                    r.FromId == relation.FromId && r.ToId == relation.ToId && r.Type == relation.Type);
                if (existing < 0)
                {
                    Relations.Add(relation);
                }
                else
                {
                    Relations[existing] = relation with { Properties = SetPlus(Relations[existing].Properties, relation.Properties) };
                }
            }
            else
            {
                DroppedRelations++;
            }
            return Task.CompletedTask;
        }

        // Cypher's SET x += $props over a property map.
        private static Dictionary<string, string> SetPlus(
            IReadOnlyDictionary<string, string> stored, IReadOnlyDictionary<string, string> incoming)
        {
            var merged = new Dictionary<string, string>(stored, StringComparer.Ordinal);
            foreach (var (key, value) in incoming)
            {
                merged[key] = value;
            }
            return merged;
        }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object>>> QueryAsync(
            string query, IReadOnlyDictionary<string, object>? parameters = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object>>>([]);

        public Task<IReadOnlyList<GraphEntity>> TraverseAsync(
            IEnumerable<string> entityNames, int maxHops, string? tenantId, CancellationToken cancellationToken = default)
        {
            var seeds = entityNames.ToList();
            IReadOnlyList<GraphEntity> hits = [.. Entities.Where(e =>
                seeds.Any(n => e.Name.Contains(n, StringComparison.OrdinalIgnoreCase) ||
                               e.Properties.Any(p => !p.Key.StartsWith("sd_", StringComparison.Ordinal) &&
                                                     p.Value.Contains(n, StringComparison.OrdinalIgnoreCase))))];
            return Task.FromResult(hits);
        }
    }
}
