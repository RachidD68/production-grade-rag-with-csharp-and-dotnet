using Microsoft.Extensions.AI;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;
using SmartDocs.UnitTests.Contracts;

namespace SmartDocs.UnitTests.Retrieval;

/// <summary>
/// One extraction feeds one graph, and both GraphRAG modes read it:
/// <see cref="DocumentToGraphPipeline"/> writes <see cref="IGraphStore"/>,
/// <see cref="GraphRagPipeline"/> (eager) reads it back through
/// <see cref="IGraphReader"/>, and <see cref="LazyGraphRagRetriever"/> traverses it.
/// Tenant provenance (<c>sd_tenant</c>) keeps both modes inside one tenant.
/// </summary>
public sealed class GraphUnificationTests
{
    private const string AcmeQuery = "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"}],\"relations\":[]}";

    private static DocumentChunk Chunk(string id, string text, string? tenant = "tenant-a", string confidentiality = "Internal")
    {
        var meta = new DocumentMetadata(id, "legal-contracts", "Legal", "Paris", confidentiality, "Contract",
            2026, "x", new DateOnly(2026, 3, 1), $"Title {id}")
        {
            TenantId = tenant,
        };
        return new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta);
    }

    // Chunk extraction replies, keyed by a phrase of the chunk text. Anything
    // else (a query, a summary prompt) is answered by the fallback.
    private static string Extract(string prompt)
    {
        if (prompt.Contains("Summarize", StringComparison.Ordinal))
        {
            return "summary";
        }
        if (prompt.Contains("manufacturing client", StringComparison.Ordinal))
        {
            return "{\"entities\":[{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\",\"properties\":{\"industry\":\"manufacturing\"}}],\"relations\":[]}";
        }
        if (prompt.Contains("signed the MSA", StringComparison.Ordinal))
        {
            return "{\"entities\":[{\"id\":\"msa-2026\",\"type\":\"Contract\",\"name\":\"MSA 2026\",\"properties\":{\"value\":\"1.2M\"}},{\"id\":\"acme\",\"type\":\"Client\",\"name\":\"Acme\"}]," +
                   "\"relations\":[{\"fromId\":\"acme\",\"toId\":\"msa-2026\",\"type\":\"SIGNED_BY\"}]}";
        }
        if (prompt.Contains("HR policy", StringComparison.Ordinal))
        {
            return "{\"entities\":[{\"id\":\"hr\",\"type\":\"Department\",\"name\":\"HR\"},{\"id\":\"vacation\",\"type\":\"Document\",\"name\":\"Vacation Policy\"}]," +
                   "\"relations\":[{\"fromId\":\"hr\",\"toId\":\"vacation\",\"type\":\"AUTHORED\"}]}";
        }
        return AcmeQuery;
    }

    [Fact]
    public async Task One_ingest_makes_both_modes_see_the_same_entities()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await ingest.IngestAsync(
        [
            Chunk("acme-profile", "Acme is a manufacturing client."),
            Chunk("acme-msa", "Acme signed the MSA 2026."),
        ]);

        var eager = new GraphRagPipeline(ingest, store, new StubChatClient(Extract));
        var communities = await eager.SummarizeCommunitiesAsync();

        var lazy = new LazyGraphRagRetriever(new EntityExtractor(new StubChatClient(Extract)), store, new StubChatClient(Extract));
        var subgraph = await lazy.SummarizeAsync("Tell me about Acme");

        var community = Assert.Single(communities);
        Assert.NotNull(subgraph);
        Assert.Equal(["tenant-a/acme", "tenant-a/msa-2026"], community.Members.Select(m => m.Id).Order(StringComparer.Ordinal));
        Assert.Equal(community.Members.Select(m => m.Id).Order(StringComparer.Ordinal), subgraph.EntityIds);
        Assert.Equal("SIGNED_BY", Assert.Single(community.Relations).Type);
    }

    [Fact]
    public async Task The_extractor_runs_exactly_once_per_chunk_across_both_modes()
    {
        var extractorChat = new CountingExtractor(Extract);
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(extractorChat), store);
        var eager = new GraphRagPipeline(ingest, store, new StubChatClient(Extract));

        // Eager mode ingests (one extraction per chunk) and summarizes the communities.
        var chunks = new[]
        {
            Chunk("acme-profile", "Acme is a manufacturing client."),
            Chunk("acme-msa", "Acme signed the MSA 2026."),
            Chunk("hr", "HR policy text."),
        };
        var communities = await eager.IndexAsync(chunks);

        // Lazy mode reads the SAME graph; it extracts only the query.
        var lazy = new LazyGraphRagRetriever(new EntityExtractor(extractorChat), store, new StubChatClient(Extract));
        _ = await lazy.SummarizeAsync("Tell me about Acme");
        _ = await eager.SummarizeCommunitiesAsync();

        Assert.Equal(2, communities.Count);
        foreach (var chunk in chunks)
        {
            Assert.Equal(1, extractorChat.CallsMentioning(chunk.Text));
        }
        Assert.Equal(chunks.Length + 1, extractorChat.Calls);
    }

    [Fact]
    public async Task Eager_mode_grounds_index_time_summaries_on_the_source_excerpts()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        var summarizer = new PromptRecorder();
        var eager = new GraphRagPipeline(ingest, store, summarizer);

        _ = await eager.IndexAsync([Chunk("acme-msa", "Acme signed the MSA 2026 for 1.2M on 3 March.")]);
        _ = await eager.SummarizeCommunitiesAsync();

        // IndexAsync has the chunks in hand and shows excerpts; the graph alone
        // (SummarizeCommunitiesAsync) holds source ids, not source text.
        Assert.Equal(2, summarizer.Prompts.Count);
        Assert.Contains("[acme-msa#0]", summarizer.Prompts[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Source excerpts:", summarizer.Prompts[1], StringComparison.Ordinal);
        Assert.Contains("SIGNED_BY", summarizer.Prompts[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Provenance_stamps_the_tenant_of_the_sources()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await ingest.IngestAsync([Chunk("acme-profile", "Acme is a manufacturing client.", tenant: "tenant-a")]);

        var acme = Assert.Single(store.Entities);
        Assert.Equal("tenant-a", acme.Properties[GraphProvenance.TenantKey]);
        Assert.Equal("sd_tenant", GraphProvenance.TenantKey);
        Assert.Equal("tenant-a", GraphProvenance.TenantOf(acme));
        Assert.Equal("tenant-a", GraphProvenance.DeriveMetadata([acme], "x", "GraphNode", "graph", "t").TenantId);
    }

    [Fact]
    public async Task Another_tenant_mentioning_the_same_entity_id_neither_mixes_nor_hides_the_node()
    {
        // Both tenants' extractions name the entity "acme".
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await ingest.IngestAsync([Chunk("acme-profile", "Acme is a manufacturing client.", tenant: "tenant-a")]);
        await ingest.IngestAsync([Chunk("acme-msa", "Acme signed the MSA 2026.", tenant: "tenant-b")]);

        // Each tenant writes its own node, so tenant A's node keeps one owner.
        var acmeA = Assert.Single(store.Entities, e => e.Name == "Acme" && GraphProvenance.TenantOf(e) == "tenant-a");
        Assert.Equal("tenant-a/acme", acmeA.Id);
        Assert.DoesNotContain(store.Entities, e => GraphProvenance.TenantOf(e) is null);
        var signed = Assert.Single(store.Relations);
        Assert.Equal(("tenant-b/acme", "tenant-b/msa-2026"), (signed.FromId, signed.ToId));

        // And tenant A still sees it (only its own facts), as tenant B sees its own.
        var lazyChat = new PromptRecorder();
        var lazy = new LazyGraphRagRetriever(new EntityExtractor(new StubChatClient(Extract)), store,
            lazyChat, contextAccessor: new AmbientRetrievalContextAccessor());
        SubgraphSummary? forA;
        SubgraphSummary? forB;
        using (AmbientRetrievalContextAccessor.Begin(AuthorizationFixtures.Context(tenant: "tenant-a")))
        {
            forA = await lazy.SummarizeAsync("Tell me about Acme");
        }
        using (AmbientRetrievalContextAccessor.Begin(AuthorizationFixtures.Context(tenant: "tenant-b")))
        {
            forB = await lazy.SummarizeAsync("Tell me about Acme");
        }

        Assert.NotNull(forA);
        Assert.Equal(["tenant-a/acme"], forA.EntityIds);
        Assert.Equal("tenant-a", forA.Chunk.Metadata.TenantId);
        Assert.Contains("manufacturing", lazyChat.Prompts[0], StringComparison.Ordinal);
        Assert.DoesNotContain("MSA", lazyChat.Prompts[0], StringComparison.Ordinal);
        Assert.NotNull(forB);
        Assert.Equal(["tenant-b/acme", "tenant-b/msa-2026"], forB.EntityIds);
        Assert.DoesNotContain("manufacturing", lazyChat.Prompts[1], StringComparison.Ordinal);
    }

    [Fact]
    public void An_extracted_id_never_names_a_node_in_another_tenants_namespace()
    {
        Assert.Equal("tenant-a/acme", GraphProvenance.EntityId("tenant-a", "acme"));
        Assert.Equal("tenant-a/tenant-b/acme", GraphProvenance.EntityId("tenant-a", "tenant-b/acme"));
        Assert.Equal("acme", GraphProvenance.EntityId(null, "acme"));   // pre-tenancy source
    }

    [Fact]
    public async Task A_community_summary_of_mixed_tenants_is_withheld()
    {
        // Tenant A and tenant B both wrote facts about one "acme" node: a graph written
        // before entity ids were namespaced by tenant, or by a writer that bypasses
        // DocumentToGraphPipeline.
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await store.UpsertEntityAsync(new GraphEntity("acme", "Client", "Acme",
            GraphProvenance.Stamp(new Dictionary<string, string> { ["industry"] = "manufacturing" },
                [Chunk("acme-profile", "Acme is a manufacturing client.", tenant: "tenant-a")])));
        await store.UpsertEntityAsync(new GraphEntity("acme", "Client", "Acme",
            GraphProvenance.Stamp(new Dictionary<string, string> { ["contract"] = "MSA 2026" },
                [Chunk("acme-msa", "Acme signed the MSA 2026.", tenant: "tenant-b")])));
        var summarizer = new PromptRecorder();
        var eager = new GraphRagPipeline(ingest, store, summarizer);

        var wholeGraph = await eager.SummarizeCommunitiesAsync();
        var forA = await eager.SummarizeCommunitiesAsync("tenant-a");
        var forB = await eager.SummarizeCommunitiesAsync("tenant-b");

        // The shared node has an unknown owner, so its community is never summarized:
        // no summary is produced, and the summarizer never sees the two tenants' facts.
        Assert.Null(GraphProvenance.TenantOf(store.Entities.Single(e => e.Id == "acme")));
        Assert.Empty(wholeGraph);
        Assert.DoesNotContain(forA, c => c.Members.Any(m => m.Id == "acme"));
        Assert.DoesNotContain(forB, c => c.Members.Any(m => m.Id == "acme"));
        Assert.DoesNotContain(summarizer.Prompts, p =>
            p.Contains("manufacturing", StringComparison.Ordinal) && p.Contains("MSA 2026", StringComparison.Ordinal));
        Assert.DoesNotContain(summarizer.Prompts, p => p.Contains("Acme", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Index_time_summaries_keep_each_tenants_copy_of_a_shared_entity_apart()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        var summarizer = new PromptRecorder();
        var eager = new GraphRagPipeline(ingest, store, summarizer);

        var first = await eager.IndexAsync([Chunk("acme-profile", "Acme is a manufacturing client.", tenant: "tenant-a")]);
        var second = await eager.IndexAsync([Chunk("acme-msa", "Acme signed the MSA 2026.", tenant: "tenant-b")]);

        // Both tenants mention "acme", but each writes its own node, so neither the
        // node nor its community mixes the two tenants' facts.
        Assert.Equal(["tenant-a/acme"], Assert.Single(first).Members.Select(m => m.Id));
        Assert.Equal(["tenant-b/acme", "tenant-b/msa-2026"],
            Assert.Single(second).Members.Select(m => m.Id).Order(StringComparer.Ordinal));
        Assert.Equal(2, summarizer.Prompts.Count);
        Assert.DoesNotContain(summarizer.Prompts, p =>
            p.Contains("manufacturing", StringComparison.Ordinal) && p.Contains("MSA 2026", StringComparison.Ordinal));
        Assert.Contains("SIGNED_BY", summarizer.Prompts[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Index_time_summaries_cover_only_the_ingested_chunks_tenants()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        var summarizer = new PromptRecorder();
        var eager = new GraphRagPipeline(ingest, store, summarizer);

        _ = await eager.IndexAsync([Chunk("hr", "HR policy text.", tenant: "tenant-b")]);
        var forA = await eager.IndexAsync([Chunk("acme-msa", "Acme signed the MSA 2026.", tenant: "tenant-a")]);

        // Ingesting tenant A neither re-summarizes nor returns tenant B's community.
        var community = Assert.Single(forA);
        Assert.Equal(["tenant-a/acme", "tenant-a/msa-2026"], community.Members.Select(m => m.Id).Order(StringComparer.Ordinal));
        Assert.Equal("tenant-a",
            GraphProvenance.DeriveMetadata(community.Members, "community/x", "GraphSummary", "graph-rag", "t").TenantId);
        Assert.Equal(2, summarizer.Prompts.Count);
        Assert.DoesNotContain("HR", summarizer.Prompts[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_index_call_over_two_tenants_summarizes_each_tenant_apart()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        var summarizer = new PromptRecorder();
        var eager = new GraphRagPipeline(ingest, store, summarizer);

        var summaries = await eager.IndexAsync(
        [
            Chunk("hr", "HR policy text.", tenant: "tenant-b"),
            Chunk("acme-msa", "Acme signed the MSA 2026.", tenant: "tenant-a"),
        ]);

        Assert.Equal(2, summaries.Count);
        Assert.Equal(2, summaries.Select(s => s.CommunityId).Distinct(StringComparer.Ordinal).Count());
        var tenants = summaries
            .Select(s => GraphProvenance.DeriveMetadata(s.Members, "community/" + s.CommunityId, "GraphSummary", "graph-rag", "t").TenantId)
            .Order(StringComparer.Ordinal);
        Assert.Equal(["tenant-a", "tenant-b"], tenants);
        Assert.Equal(2, summarizer.Prompts.Count);
        Assert.DoesNotContain(summarizer.Prompts, p =>
            p.Contains("HR", StringComparison.Ordinal) && p.Contains("Acme", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_tenant_scoped_community_read_never_mixes_tenants()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await ingest.IngestAsync([Chunk("hr", "HR policy text.", tenant: "tenant-a")]);
        await ingest.IngestAsync([Chunk("acme-msa", "Acme signed the MSA 2026.", tenant: "tenant-b")]);
        var eager = new GraphRagPipeline(ingest, store, new StubChatClient(Extract));

        var forA = await eager.SummarizeCommunitiesAsync("tenant-a");

        var community = Assert.Single(forA);
        Assert.Equal(["tenant-a/hr", "tenant-a/vacation"], community.Members.Select(m => m.Id).Order(StringComparer.Ordinal));
        var meta = GraphProvenance.DeriveMetadata(community.Members, "community/x", "GraphSummary", "graph-rag", "t");
        Assert.Equal("tenant-a", meta.TenantId);
        Assert.True(AuthorizationFixtures.Context(tenant: "tenant-a").Permits(meta));
    }

    [Fact]
    public async Task Lazy_traversal_never_crosses_tenants()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        // tenant-a's acme and tenant-b's MSA: distinct sources, so the MSA node is tenant-b only.
        await ingest.IngestAsync([Chunk("acme-profile", "Acme is a manufacturing client.", tenant: "tenant-a")]);
        await store.UpsertEntityAsync(new GraphEntity("tenant-b/msa-b", "Contract", "Acme MSA (B)",
            GraphProvenance.Stamp(new Dictionary<string, string> { ["value"] = "9.9M" },
                [Chunk("b-msa", "B contract", tenant: "tenant-b")])));
        await store.UpsertRelationAsync(new GraphRelation("tenant-a/acme", "tenant-b/msa-b", "SIGNED_BY",
            GraphProvenance.Stamp(null, [Chunk("b-msa", "B contract", tenant: "tenant-b")])));

        var accessor = new AmbientRetrievalContextAccessor();
        var lazy = new LazyGraphRagRetriever(new EntityExtractor(new StubChatClient(Extract)), store,
            new StubChatClient(Extract), contextAccessor: accessor);

        SubgraphSummary? summary;
        using (AmbientRetrievalContextAccessor.Begin(AuthorizationFixtures.Context(tenant: "tenant-a")))
        {
            summary = await lazy.SummarizeAsync("Tell me about Acme");
        }

        Assert.NotNull(summary);
        Assert.Equal(["tenant-a/acme"], summary.EntityIds);
        Assert.Equal("tenant-a", summary.Chunk.Metadata.TenantId);
        Assert.DoesNotContain("b-msa#0", summary.SourceChunkIds);
    }

    [Fact]
    public async Task Lazy_retriever_with_an_accessor_denies_a_call_without_a_context()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await ingest.IngestAsync([Chunk("acme-profile", "Acme is a manufacturing client.")]);
        var lazy = new LazyGraphRagRetriever(new EntityExtractor(new StubChatClient(Extract)), store,
            new StubChatClient(Extract), contextAccessor: new AmbientRetrievalContextAccessor());

        var ex = await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => lazy.RetrieveAsync("Tell me about Acme", 1));
        Assert.Equal(DisclosureBoundary.VectorSearch, ex.Boundary);
    }

    [Fact]
    public async Task Lazy_retriever_under_another_tenant_gets_no_summary()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await ingest.IngestAsync([Chunk("acme-profile", "Acme is a manufacturing client.", tenant: "tenant-a")]);
        var lazy = new LazyGraphRagRetriever(new EntityExtractor(new StubChatClient(Extract)), store,
            new StubChatClient(Extract), contextAccessor: new AmbientRetrievalContextAccessor());

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(AuthorizationFixtures.Context(tenant: "tenant-b")))
        {
            hits = await lazy.RetrieveAsync("Tell me about Acme", 1);
        }

        Assert.Empty(hits);
    }

    [Fact]
    public async Task Graph_retriever_with_an_accessor_returns_only_the_callers_tenant_nodes()
    {
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await ingest.IngestAsync([Chunk("acme-profile", "Acme is a manufacturing client.", tenant: "tenant-a")]);
        await ingest.IngestAsync([Chunk("hr", "HR policy text.", tenant: "tenant-b")]);
        var retriever = new GraphRetriever(new EntityExtractor(new StubChatClient(Extract)), store,
            contextAccessor: new AmbientRetrievalContextAccessor());

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(AuthorizationFixtures.Context(tenant: "tenant-b")))
        {
            hits = await retriever.RetrieveAsync("Tell me about Acme", 5);
        }

        Assert.Empty(hits);
    }

    [Fact]
    public async Task The_same_chunk_id_in_two_tenants_never_hands_one_tenants_facts_to_the_other()
    {
        // Chunk ids are {DocumentId}#{ChunkIndex}: two tenants can both own "report#0".
        var store = new InMemoryGraphStore();
        var ingest = new DocumentToGraphPipeline(new EntityExtractor(new StubChatClient(Extract)), store);
        await ingest.IngestAsync([Chunk("report", "Acme is a manufacturing client.", tenant: "tenant-a")]);
        var summarizer = new PromptRecorder();
        var eager = new GraphRagPipeline(ingest, store, summarizer);

        // Tenant B ingests different text under the same chunk id, mentioning the same entity.
        var indexedForB = await eager.IndexAsync([Chunk("report", "Acme signed the MSA 2026.", tenant: "tenant-b")]);

        // Same chunk id, same entity id: still two nodes, one per tenant.
        Assert.Equal("tenant-a", GraphProvenance.TenantOf(store.Entities.Single(e => e.Id == "tenant-a/acme")));
        Assert.Equal("tenant-b", GraphProvenance.TenantOf(store.Entities.Single(e => e.Id == "tenant-b/acme")));
        var readForB = new List<GraphEntity>();
        await foreach (var e in store.ReadEntitiesAsync("tenant-b"))
        {
            readForB.Add(e);
        }
        Assert.DoesNotContain(readForB, e => e.Id == "tenant-a/acme");
        Assert.DoesNotContain(readForB, e => e.Properties.ContainsKey("industry"));
        Assert.DoesNotContain(indexedForB, c => c.Members.Any(m => m.Properties.ContainsKey("industry")));
        Assert.DoesNotContain(summarizer.Prompts, p => p.Contains("manufacturing", StringComparison.Ordinal));

        var lazyChat = new PromptRecorder();
        var lazy = new LazyGraphRagRetriever(new EntityExtractor(new StubChatClient(Extract)), store,
            lazyChat, contextAccessor: new AmbientRetrievalContextAccessor());
        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(AuthorizationFixtures.Context(tenant: "tenant-b")))
        {
            hits = await lazy.RetrieveAsync("Tell me about Acme", 1);
        }
        Assert.DoesNotContain(hits, h => h.Chunk.Text.Contains("manufacturing", StringComparison.Ordinal));
        Assert.DoesNotContain(lazyChat.Prompts, p => p.Contains("manufacturing", StringComparison.Ordinal));
    }

    // --------------------------------------------------------------- doubles ---

    /// <summary>Chat client for the extractor that counts every call and the calls mentioning a text.</summary>
    private sealed class CountingExtractor(Func<string, string> respond) : IChatClient
    {
        private readonly List<string> _prompts = [];

        public int Calls => _prompts.Count;

        public int CallsMentioning(string text) =>
            _prompts.Count(p => p.Contains(text, StringComparison.Ordinal));

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var text = string.Join(Environment.NewLine, messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));
            lock (_prompts)
            {
                _prompts.Add(text);
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, respond(text))));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    /// <summary>Summarizer that records every community prompt.</summary>
    private sealed class PromptRecorder : IChatClient
    {
        public List<string> Prompts { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add(string.Join(Environment.NewLine, messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text)));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
