using SmartDocs.Core.Documents;
using SmartDocs.Ingestion.Indexing;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Indexing;

/// <summary>
/// Query indexing fans one chunk out to N embedded rows. Those rows must
/// coexist in the vector store (each needs its own key), and retrieval must
/// still hand back the parent chunk, once.
/// </summary>
public sealed class FanOutRepresentationTests
{
    private const int Dimensions = 8;

    private static DocumentChunk Chunk(string chunkId, string documentId, string text)
    {
        var meta = new DocumentMetadata(documentId, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk(chunkId, documentId, 0, text, 0, text.Length, meta);
    }

    // One-hot vector: representation i is orthogonal to every other one, so a
    // query equal to e_i matches exactly that representation and nothing else.
    private static ReadOnlyMemory<float> OneHot(int i)
    {
        var v = new float[Dimensions];
        v[i] = 1f;
        return v;
    }

    private static ReadOnlyMemory<float> Vec(float x, float y) => new[] { x, y };

    private static async Task<(InMemoryVectorStore Store, DocumentChunk Parent)> IndexThreeQuestionsAsync()
    {
        var parent = Chunk("d#0", "d", "Employees receive 20 vacation days per fiscal year.");
        var chat = new StubChatClient(_ => "How many vacation days?\nWhen does the vacation year reset?\nWho approves leave?");
        var store = new InMemoryVectorStore("fan-out");

        var ordinal = 0;
        await foreach (var item in new QueryIndexingStrategy(chat, 3).IndexAsync(parent))
        {
            await store.UpsertAsync([new EmbeddedChunk(item.Payload, OneHot(ordinal++), "one-hot")]);
        }

        return (store, parent);
    }

    [Fact]
    public async Task Query_fan_out_upserts_one_row_per_question()
    {
        var (store, _) = await IndexThreeQuestionsAsync();

        // A raw search with a generous K sees every stored row.
        var rows = await store.SearchAsync(OneHot(0), topK: 10);

        Assert.Equal(3, rows.Count);
        Assert.Equal(3, rows.Select(r => r.Chunk.ChunkId).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task First_generated_question_is_still_searchable_after_the_fan_out()
    {
        var (store, _) = await IndexThreeQuestionsAsync();

        // The first question's vector must not have been overwritten by the third.
        var top = await store.SearchAsync(OneHot(0), topK: 1);

        Assert.Equal(1.0, top[0].Score, precision: 9);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Query_matching_any_representation_returns_the_parent_once(int question)
    {
        var (store, parent) = await IndexThreeQuestionsAsync();
        var resolving = new ParentResolvingVectorStore(store, overFetchFactor: 3);

        var hits = await resolving.SearchAsync(OneHot(question), topK: 5);

        var hit = Assert.Single(hits);
        Assert.Equal(parent.ChunkId, hit.Chunk.ChunkId);
        Assert.Equal(parent.Text, hit.Chunk.Text);
        Assert.Equal(parent, hit.Chunk);
        Assert.Equal(1.0, hit.Score, precision: 9);
    }

    [Fact]
    public async Task Resolving_store_fills_topK_with_distinct_parents_by_over_fetching()
    {
        // Parent A owns the three best raw hits; parent B is fourth. With
        // topK = 2 and no over-fetch the raw top-2 would both be A.
        var a = Chunk("a#0", "a", "Alpha passage.");
        var b = Chunk("b#0", "b", "Beta passage.");
        var store = new InMemoryVectorStore("over-fetch");
        float[] query = [1f, 0f];
        await store.UpsertAsync(
        [
            new EmbeddedChunk(IndexedRepresentation.For(a, "query", 0), Vec(1f, 0f), "m"),
            new EmbeddedChunk(IndexedRepresentation.For(a, "query", 1), Vec(0.99f, 0.1f), "m"),
            new EmbeddedChunk(IndexedRepresentation.For(a, "query", 2), Vec(0.98f, 0.2f), "m"),
            new EmbeddedChunk(IndexedRepresentation.For(b, "query", 0), Vec(0.5f, 0.5f), "m"),
        ]);

        var hits = await new ParentResolvingVectorStore(store, overFetchFactor: 1).SearchAsync(query, topK: 2);

        Assert.Equal(["a#0", "b#0"], hits.Select(h => h.Chunk.ChunkId));
        Assert.True(hits[0].Score > hits[1].Score);
    }

    [Fact]
    public void CollapseToParents_keeps_the_best_score_per_parent_and_orders_by_score()
    {
        var a = Chunk("a#0", "a", "A");
        var b = Chunk("b#0", "b", "B");
        RetrievalResult[] raw =
        [
            new(IndexedRepresentation.For(a, "query", 1), 0.60),
            new(b, 0.70),
            new(IndexedRepresentation.For(a, "query", 0), 0.90),
            new(IndexedRepresentation.For(b, "summary", 0), 0.10),
        ];

        var collapsed = IndexedRepresentation.CollapseToParents(raw);

        Assert.Equal(["a#0", "b#0"], collapsed.Select(r => r.Chunk.ChunkId));
        Assert.Equal([0.90, 0.70], collapsed.Select(r => r.Score));
        Assert.Single(IndexedRepresentation.CollapseToParents(raw, topK: 1));
    }

    [Theory]
    [InlineData("hr-remote#0::query:2", "hr-remote#0")]
    [InlineData("hr-remote#0::sub-chunk:0", "hr-remote#0")]
    [InlineData("hr-remote#0", "hr-remote#0")]
    [InlineData("odd::id", "odd::id")]
    [InlineData("::query:1", "::query:1")]
    public void ParentChunkIdOf_strips_only_a_representation_suffix(string chunkId, string expected)
    {
        Assert.Equal(expected, IndexedRepresentation.ParentChunkIdOf(chunkId));
    }

    [Fact]
    public void IdFor_round_trips_and_rejects_strategy_names_that_would_not_parse()
    {
        var id = IndexedRepresentation.IdFor("d#0", "query", 7);

        Assert.Equal("d#0::query:7", id);
        Assert.True(IndexedRepresentation.IsRepresentation(id));
        Assert.False(IndexedRepresentation.IsRepresentation("d#0"));
        Assert.Equal("d#0", IndexedRepresentation.ParentChunkIdOf(id));
        Assert.Throws<ArgumentException>(() => IndexedRepresentation.IdFor("d#0", "Query Strategy", 0));
        Assert.Equal(
            ["d#0::query:0", "d#0::query:1"],
            IndexedRepresentation.CandidateIdsFor("d#0", "query", 2));
    }

    [Fact]
    public async Task Fan_out_is_capped_at_QuestionsPerChunk_so_the_candidate_delete_is_complete()
    {
        // The model ignores "no preamble" and writes five lines for three
        // requested questions. Only QuestionsPerChunk rows may be written, or
        // CandidateIdsFor(..., QuestionsPerChunk) would orphan the extras.
        var parent = Chunk("d#0", "d", "Employees receive 20 vacation days per fiscal year.");
        var chat = new StubChatClient(_ => "Here are the questions:\nQ1?\nQ2?\nQ3?\nQ4?");
        var store = new InMemoryVectorStore("capped");
        var strategy = new QueryIndexingStrategy(chat, 3);

        var ordinal = 0;
        await foreach (var item in strategy.IndexAsync(parent))
        {
            await store.UpsertAsync([new EmbeddedChunk(item.Payload, OneHot(ordinal++), "one-hot")]);
        }

        Assert.Equal(strategy.QuestionsPerChunk, ordinal);
        Assert.Equal(3, (await store.SearchAsync(OneHot(0), topK: 10)).Count);

        await store.DeleteAsync(IndexedRepresentation.CandidateIdsFor(parent.ChunkId, strategy.Strategy, strategy.QuestionsPerChunk));

        Assert.Empty(await store.SearchAsync(OneHot(0), topK: 10));
    }

    [Fact]
    public async Task Duplicate_generated_lines_do_not_consume_extra_ordinals()
    {
        var parent = Chunk("d#0", "d", "Employees receive 20 vacation days per fiscal year.");
        var chat = new StubChatClient(_ => "How many days?\nhow many days?\nWho approves?");

        var items = new List<IndexedItem>();
        await foreach (var item in new QueryIndexingStrategy(chat, 3).IndexAsync(parent))
        {
            items.Add(item);
        }

        Assert.Equal(["How many days?", "Who approves?"], items.Select(i => i.EmbedText));
        Assert.Equal(["d#0::query:0", "d#0::query:1"], items.Select(i => i.Payload.ChunkId));
    }

    [Fact]
    public async Task Deleting_the_candidate_ids_removes_the_whole_fan_out()
    {
        var (store, parent) = await IndexThreeQuestionsAsync();

        await store.DeleteAsync(IndexedRepresentation.CandidateIdsFor(parent.ChunkId, "query", 3));

        Assert.Empty(await store.SearchAsync(OneHot(0), topK: 10));
    }
}
