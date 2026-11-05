// Chapter 17 — LazyGraphRAG Demo.
//
// Runs the real library types end-to-end, fully offline (no Neo4j, no API key):
// DocumentToGraphPipeline builds the graph from three classified chunks, then
// LazyGraphRagRetriever + InMemorySummaryCache answer questions over it. A
// deterministic stub IChatClient stands in for the LLM and counts its calls, so
// both cost axes are measured rather than asserted:
//
//   * index time — one extraction call per chunk. This is the same LLM pass an
//     eager GraphRAG indexer runs; the lazy retriever only removes the up-front
//     community-summarization pass, it does NOT make indexing ~1000x cheaper.
//   * query time — one entity-extraction call per question, plus one
//     summarization call per distinct subgraph (skipped on a cache hit).
//
// The summary prompt is question-independent, so two DIFFERENT questions that
// reach the same, unchanged subgraph may share one summary. Editing an entity
// changes the cache key and forces a fresh summary. Every summary carries the
// most restrictive classification of the chunks its entities came from.
//
// Run:
//   dotnet run --project samples/Ch17_LazyGraphRagDemo

using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;

Console.WriteLine("=== Ch17: LazyGraphRAG — query-time summaries with caching ===");
Console.WriteLine();

// --- The LLM (stubbed, deterministic, call-counting). ---
var llm = new CountingChatClient(Respond);

// --- Index time: build the graph from classified chunks (no Neo4j). ---
var graph = new InMemoryGraph();
var chunks = new[]
{
    Chunk("acme-profile", "Acme is a manufacturing client.", "Internal"),
    Chunk("paris-office", "The Paris office serves Acme.", "Internal"),
    Chunk("acme-msa", "Acme signed the MSA 2026, valued at 1.2M.", "Restricted"),
};
await new DocumentToGraphPipeline(new EntityExtractor(llm), graph).IngestAsync(chunks).ConfigureAwait(false);
var indexCalls = llm.OtherCalls;

Console.WriteLine($"Index: {chunks.Length} chunks -> {graph.Count} entities, {graph.RelationCount} relation(s).");
Console.WriteLine($"  Index-time LLM calls (entity extraction): {indexCalls} — one per chunk, as in eager GraphRAG.");
Console.WriteLine("  Up-front summarization calls: 0 (deferred to query time).");
Console.WriteLine();

var cache = new InMemorySummaryCache();
var retriever = new LazyGraphRagRetriever(new EntityExtractor(llm), graph, llm, maxHops: 2, cache: cache);

await AskAsync("Query 1 (cold cache)", "Tell me about Acme").ConfigureAwait(false);
await AskAsync("Query 2 (different question, same subgraph)", "What is the contract value with Acme?").ConfigureAwait(false);

// An amendment changes one fact. Same entity ids, new content -> new cache key.
var msa = graph.Find("msa-2026");
var amended = new Dictionary<string, string>(msa.Properties, StringComparer.Ordinal) { ["value"] = "1.5M" };
await graph.UpsertEntityAsync(msa with { Properties = amended }).ConfigureAwait(false);
Console.WriteLine("(MSA 2026 amended: value 1.2M -> 1.5M)");
Console.WriteLine();
await AskAsync("Query 3 (after the edit)", "What is the contract value with Acme?").ConfigureAwait(false);

// --- What the numbers mean. ---
Console.WriteLine("--- Result ---");
Console.WriteLine($"  Index-time LLM calls: {indexCalls}. Query-time summarize calls: {llm.SummarizeCalls} for 3 questions.");
Console.WriteLine($"  cache Hits={cache.Hits}, Misses={cache.Misses}.");
Console.WriteLine("  Query 2 reused query 1's summary because the summary does not depend on the");
Console.WriteLine("  question; query 3 missed because an entity's content is part of the key.");
Console.WriteLine("  Every summary is labelled Restricted: one of its entities came from a");
Console.WriteLine("  Restricted chunk, so an Internal-cleared caller never receives it.");
return;

async Task AskAsync(string title, string question)
{
    var summaryCallsBefore = llm.SummarizeCalls;
    var result = await retriever.SummarizeAsync(question).ConfigureAwait(false)
        ?? throw new InvalidOperationException("The demo graph should always match Acme.");
    var meta = result.Chunk.Metadata;
    Console.WriteLine($"--- {title}: \"{question}\" ---");
    Console.WriteLine($"  Summary: {result.Chunk.Text}");
    Console.WriteLine($"  Id: {result.Chunk.ChunkId} | label: {meta.ConfidentialityLevel}, office {meta.Office}, silo {meta.Silo}");
    Console.WriteLine($"  Sources: {string.Join(", ", result.SourceChunkIds)}");
    Console.WriteLine($"  Served from cache: {result.FromCache} | summarize calls this query: {llm.SummarizeCalls - summaryCallsBefore}");
    Console.WriteLine($"  cache Hits={cache.Hits} Misses={cache.Misses}");
    Console.WriteLine();
}

static DocumentChunk Chunk(string id, string text, string confidentiality)
{
    var meta = new DocumentMetadata(id, "legal-contracts", "Legal", "Paris", confidentiality,
        "Contract", 2026, "demo", new DateOnly(2026, 3, 1), id);
    return new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta);
}

// One deterministic reply per prompt shape: summarization prompts carry
// "Subgraph:"; everything else is an extraction prompt for a chunk or a query.
static string Respond(string prompt)
{
    if (prompt.Contains("Subgraph:", StringComparison.Ordinal))
    {
        var value = prompt.Contains("value=1.5M", StringComparison.Ordinal) ? "1.5M" : "1.2M";
        return $"Acme is a manufacturing client served by the Paris office; it signed the MSA 2026, valued at {value}.";
    }
    if (prompt.Contains("manufacturing client", StringComparison.Ordinal))
    {
        return """{"entities":[{"id":"acme","type":"Client","name":"Acme","properties":{"industry":"manufacturing"}}],"relations":[]}""";
    }
    if (prompt.Contains("Paris office serves", StringComparison.Ordinal))
    {
        return """{"entities":[{"id":"paris-office","type":"Office","name":"Paris","properties":{"serves":"Acme"}},{"id":"acme","type":"Client","name":"Acme","properties":{}}],"relations":[{"fromId":"paris-office","toId":"acme","type":"SERVES","properties":{}}]}""";
    }
    if (prompt.Contains("signed the MSA", StringComparison.Ordinal))
    {
        return """{"entities":[{"id":"msa-2026","type":"Contract","name":"MSA 2026","properties":{"counterparty":"Acme","value":"1.2M"}},{"id":"acme","type":"Client","name":"Acme","properties":{}}],"relations":[{"fromId":"acme","toId":"msa-2026","type":"SIGNED_BY","properties":{}}]}""";
    }
    // A question: its only seed entity is Acme.
    return """{"entities":[{"id":"acme","type":"Client","name":"Acme","properties":{}}],"relations":[]}""";
}

// --- Offline helpers (must follow top-level statements) ---

/// <summary>
/// Deterministic, call-counting <see cref="IChatClient"/>. Replies via a
/// caller-supplied function; counts summarize calls (prompts that carry
/// "Subgraph:") and every other call separately, and reports a model id so the
/// summary cache key includes it, as with a real provider client.
/// </summary>
internal sealed class CountingChatClient(Func<string, string> respond) : IChatClient
{
    private readonly ChatClientMetadata _metadata = new("offline-stub", null, "offline-stub-model");
    private int _summarizeCalls;
    private int _otherCalls;

    public int SummarizeCalls => _summarizeCalls;

    public int OtherCalls => _otherCalls;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var text = string.Join(
            Environment.NewLine,
            messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));
        if (text.Contains("Subgraph:", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _summarizeCalls);
        }
        else
        {
            Interlocked.Increment(ref _otherCalls);
        }
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, respond(text))));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The offline demo does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
        {
            return null;
        }
        return serviceType == typeof(ChatClientMetadata) ? _metadata
            : serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
        // Nothing to dispose.
    }
}

/// <summary>
/// Minimal in-memory <see cref="IGraphStore"/> with Neo4j's write semantics
/// (entities merged by id; a relation is kept only when both endpoints exist).
/// Traversal returns every entity whose name, or a non-provenance property
/// value, mentions a seed name. Stands in for Neo4j so the demo needs no database.
/// </summary>
internal sealed class InMemoryGraph : IGraphStore
{
    private readonly Dictionary<string, GraphEntity> _entities = new(StringComparer.Ordinal);
    private readonly List<GraphRelation> _relations = [];

    public int Count => _entities.Count;

    public int RelationCount => _relations.Count;

    public GraphEntity Find(string id) => _entities[id];

    public Task EnsureSchemaExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task UpsertEntityAsync(GraphEntity entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        _entities[entity.Id] = entity;
        return Task.CompletedTask;
    }

    public Task UpsertRelationAsync(GraphRelation relation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relation);
        if (_entities.ContainsKey(relation.FromId) && _entities.ContainsKey(relation.ToId))
        {
            _relations.Add(relation);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IReadOnlyDictionary<string, object>>> QueryAsync(
        string query,
        IReadOnlyDictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object>>>([]);

    public Task<IReadOnlyList<GraphEntity>> TraverseAsync(
        IEnumerable<string> entityNames,
        int maxHops,
        CancellationToken cancellationToken = default)
    {
        var seeds = entityNames.ToList();
        IReadOnlyList<GraphEntity> hits = [.. _entities.Values.Where(e =>
            seeds.Any(n => e.Name.Contains(n, StringComparison.OrdinalIgnoreCase) ||
                           e.Properties.Any(p => !GraphProvenance.IsProvenanceKey(p.Key) &&
                                                 p.Value.Contains(n, StringComparison.OrdinalIgnoreCase))))];
        return Task.FromResult(hits);
    }
}
