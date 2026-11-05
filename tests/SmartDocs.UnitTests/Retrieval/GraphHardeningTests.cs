using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;
using SmartDocs.Routing.Filtering;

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
        var pipeline = new GraphRagPipeline(new EntityExtractor(extractorChat), summarizer);

        _ = await pipeline.IndexAsync([Chunk("c1", "Acme signed the MSA on 3 March for 1.2M.")]);

        var prompt = Assert.Single(summarizer.SummarizePrompts);
        Assert.Contains("SIGNED_BY", prompt, StringComparison.Ordinal);
        Assert.Contains("1.2M", prompt, StringComparison.Ordinal);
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
        var pipeline = new GraphRagPipeline(new EntityExtractor(extractorChat), summarizer);

        var summaries = await pipeline.IndexAsync([Chunk("c1", "The giant department org chart.")]);

        Assert.Single(summaries);
        var prompt = Assert.Single(summarizer.SummarizePrompts);
        Assert.True(prompt.Length <= 12_000, $"prompt was {prompt.Length} chars");
        Assert.Equal(3000, summaries[0].Members.Count);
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
    /// In-memory graph with Neo4j's write semantics: entities are merged by id,
    /// and a relation is stored only when BOTH endpoint ids already exist
    /// (Neo4jGraphStore uses MATCH on both ids, so anything else is dropped).
    /// </summary>
    private sealed class StrictInMemoryGraph : IGraphStore
    {
        public List<GraphEntity> Entities { get; } = [];
        public List<GraphRelation> Relations { get; } = [];
        public int DroppedRelations { get; private set; }

        public Task EnsureSchemaExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertEntityAsync(GraphEntity entity, CancellationToken cancellationToken = default)
        {
            Entities.RemoveAll(e => e.Id == entity.Id);
            Entities.Add(entity);
            return Task.CompletedTask;
        }

        public Task UpsertRelationAsync(GraphRelation relation, CancellationToken cancellationToken = default)
        {
            if (Entities.Any(e => e.Id == relation.FromId) && Entities.Any(e => e.Id == relation.ToId))
            {
                Relations.Add(relation);
            }
            else
            {
                DroppedRelations++;
            }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object>>> QueryAsync(
            string query, IReadOnlyDictionary<string, object>? parameters = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object>>>([]);

        public Task<IReadOnlyList<GraphEntity>> TraverseAsync(
            IEnumerable<string> entityNames, int maxHops, CancellationToken cancellationToken = default)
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
