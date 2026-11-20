// Chapter 20 — LazyGraphRAG Demo: both GraphRAG modes over ONE graph.
//
// Runs the real library types end-to-end, fully offline (no Neo4j, no API key).
// One extraction (DocumentToGraphPipeline) writes three classified chunks into one
// InMemoryGraphStore. Both modes then read that same graph:
//
//   * eager — GraphRagPipeline.IndexAsync ingests the chunks and summarizes, up
//     front, the communities they reached, one tenant at a time, reading the graph
//     back through IGraphReader (a community two tenants share is withheld);
//   * lazy  — LazyGraphRagRetriever traverses the same store and summarizes only
//     the subgraph a question reaches, at query time, with a summary cache.
//
// A deterministic stub IChatClient stands in for the LLM and counts its calls by
// kind, so both cost axes (index time and query time) are measured, not asserted.
// The extraction pass is shared: it runs once per chunk, whichever mode reads the
// graph. Lazy mode removes only the up-front community summaries; it does NOT
// make indexing ~1000x cheaper, because the same per-chunk extraction builds it.
//
// Every entity also carries the tenant of its sources (sd_tenant), so a lazy
// traversal under a RetrievalContext never crosses tenants.
//
// Run:
//   dotnet run --project samples/LazyGraphRagDemo

using Microsoft.Extensions.AI;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;

Console.WriteLine("=== GraphRAG, eager and lazy, over one graph ===");
Console.WriteLine();

// --- The LLM (stubbed, deterministic, call-counting). ---
var llm = new CountingChatClient(Respond);

// --- One graph, one extraction, both modes. ---
var store = new InMemoryGraphStore();
var ingest = new DocumentToGraphPipeline(new EntityExtractor(llm), store);
var eager = new GraphRagPipeline(ingest, store, llm);
var chunks = new[]
{
    Chunk("acme-profile", "Acme is a manufacturing client.", "Internal"),
    Chunk("paris-office", "The Paris office serves Acme.", "Internal"),
    Chunk("acme-msa", "Acme signed the MSA 2026, valued at 1.2M.", "Restricted"),
};

// --- Index time (eager): ingest once, then summarize the communities the ingested chunks reached, one tenant at a time. ---
var communities = await eager.IndexAsync(chunks).ConfigureAwait(false);
var extractionCalls = llm.ExtractionCalls;
var communityCalls = llm.CommunityCalls;

Console.WriteLine($"Index: {chunks.Length} chunks -> {store.Entities.Count} entities, {store.Relations.Count} relation(s) in one graph.");
foreach (var e in store.Entities)
{
    var label = GraphProvenance.DeriveMetadata([e], e.Id, "GraphNode", "graph", e.Name);
    Console.WriteLine($"  {e.Type,-8} {e.Id,-21} tenant {label.TenantId}, label {label.ConfidentialityLevel}");
}
foreach (var r in store.Relations)
{
    Console.WriteLine($"  {r.FromId} -[{r.Type}]-> {r.ToId}");
}
Console.WriteLine($"  Extraction calls: {extractionCalls} (one per chunk, shared by both modes).");
Console.WriteLine($"  Eager community summaries: {communities.Count} community, {communityCalls} summarize call(s), up front.");
foreach (var c in communities)
{
    var meta = GraphProvenance.DeriveMetadata(c.Members, "community/" + c.CommunityId, "GraphSummary", "graph-rag", c.CommunityId);
    Console.WriteLine($"  {c.CommunityId}: {c.Members.Count} members, label {meta.ConfidentialityLevel}, tenant {meta.TenantId}");
    Console.WriteLine($"    \"{c.Summary}\"");
}
Console.WriteLine();

// --- Query time (lazy): the same graph, no second extraction. ---
var cache = new InMemorySummaryCache();
var lazy = new LazyGraphRagRetriever(new EntityExtractor(llm), store, llm, maxHops: 2, cache: cache);

await AskAsync("Query 1 (cold cache)", "Tell me about Acme").ConfigureAwait(false);
await AskAsync("Query 2 (different question, same subgraph)", "What is the contract value with Acme?").ConfigureAwait(false);

// An amendment changes one fact. Same entity id, new content -> new cache key.
// Entity ids are namespaced by tenant: the extractor's "msa-2026" is "contoso/msa-2026".
var msaId = GraphProvenance.EntityId("contoso", "msa-2026");
if (!store.TryGetEntity(msaId, out var msa))
{
    throw new InvalidOperationException($"The demo graph should contain {msaId}.");
}
await store.UpsertEntityAsync(msa with { Properties = new Dictionary<string, string> { ["value"] = "1.5M" } }).ConfigureAwait(false);
Console.WriteLine("(MSA 2026 amended: value 1.2M -> 1.5M)");
Console.WriteLine();
await AskAsync("Query 3 (after the edit)", "What is the contract value with Acme?").ConfigureAwait(false);

// Eager summaries were written at index time, so they are stale now. Refreshing
// them reads the tenant's graph again: one summarize call per community, no extraction.
var extractionBefore = llm.ExtractionCalls;
var communityBefore = llm.CommunityCalls;
var refreshed = await eager.SummarizeCommunitiesAsync("contoso").ConfigureAwait(false);
Console.WriteLine($"--- Eager refresh after the edit: {refreshed.Count} community, " +
    $"{llm.CommunityCalls - communityBefore} summarize call(s), {llm.ExtractionCalls - extractionBefore} extraction call(s) ---");
Console.WriteLine($"  \"{refreshed[0].Summary}\"");
Console.WriteLine();

// --- Tenancy: the same retriever, given the request's context. ---
var accessor = new AmbientRetrievalContextAccessor();
var scoped = new LazyGraphRagRetriever(new EntityExtractor(llm), store, llm, maxHops: 2, cache: cache, contextAccessor: accessor);
foreach (var tenant in new[] { "contoso", "fabrikam" })
{
    using var scope = AmbientRetrievalContextAccessor.Begin(Context(tenant));
    var hits = await scoped.RetrieveAsync("Tell me about Acme", topK: 1).ConfigureAwait(false);
    Console.WriteLine(hits.Count == 0
        ? $"Tenant {tenant}: no summary (no entity of the graph belongs to {tenant})."
        : $"Tenant {tenant}: {hits[0].Chunk.ChunkId}, tenant {hits[0].Chunk.Metadata.TenantId}, " +
          $"permitted at Restricted clearance: {scope.Context.Permits(hits[0].Chunk.Metadata)}");
}
Console.WriteLine();

// --- What the numbers mean. ---
Console.WriteLine("--- Cost, measured ---");
Console.WriteLine($"  Shared index-time extraction: {extractionCalls} calls (one per chunk).");
Console.WriteLine($"  Eager: {communityCalls} community summary call(s) at index time; query time searches the stored summaries.");
Console.WriteLine($"  Lazy:  0 summary calls at index time; {llm.SummarizeCalls} subgraph summary call(s) for 5 questions " +
    $"(cache Hits={cache.Hits}, Misses={cache.Misses}; fabrikam's reached no entity), plus one extraction call per question.");
Console.WriteLine("  Query 2 reused query 1's summary because the summary does not depend on the");
Console.WriteLine("  question; query 3 missed because an entity's content is part of the key.");
Console.WriteLine("  Every summary is labelled Restricted: one of its entities came from a");
Console.WriteLine("  Restricted chunk, so an Internal-cleared caller never receives it.");
return;

async Task AskAsync(string title, string question)
{
    var summaryCallsBefore = llm.SummarizeCalls;
    var result = await lazy.SummarizeAsync(question).ConfigureAwait(false)
        ?? throw new InvalidOperationException("The demo graph should always match Acme.");
    var meta = result.Chunk.Metadata;
    Console.WriteLine($"--- {title}: \"{question}\" ---");
    Console.WriteLine($"  Summary: {result.Chunk.Text}");
    Console.WriteLine($"  Id: {result.Chunk.ChunkId} | label: {meta.ConfidentialityLevel}, office {meta.Office}, silo {meta.Silo}, tenant {meta.TenantId}");
    Console.WriteLine($"  Entities: {string.Join(", ", result.EntityIds)} | sources: {string.Join(", ", result.SourceChunkIds)}");
    Console.WriteLine($"  Served from cache: {result.FromCache} | summarize calls this query: {llm.SummarizeCalls - summaryCallsBefore}");
    Console.WriteLine();
}

static DocumentChunk Chunk(string id, string text, string confidentiality)
{
    var meta = new DocumentMetadata(id, "legal-contracts", "Legal", "Paris", confidentiality,
        "Contract", 2026, "demo", new DateOnly(2026, 3, 1), id)
    {
        TenantId = "contoso",
    };
    return new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta);
}

static RetrievalContext Context(string tenant) => new()
{
    TenantId = tenant,
    SubjectId = "demo-user",
    Security = new SecurityContext("Restricted"),
    AclPolicyVersion = "demo",
    IndexGeneration = "g-demo-001",
    PhysicalIndexName = "smartdocs__g-demo-001",
    RequestId = "req-" + tenant,
};

// One deterministic reply per prompt shape: subgraph summaries carry "Subgraph:",
// community summaries "Summarize this community"; everything else is an
// extraction prompt for a chunk or a question.
static string Respond(string prompt)
{
    var value = prompt.Contains("value=1.5M", StringComparison.Ordinal) ? "1.5M" : "1.2M";
    if (prompt.Contains("Subgraph:", StringComparison.Ordinal))
    {
        return $"Acme is a manufacturing client served by the Paris office; it signed the MSA 2026, valued at {value}.";
    }
    if (prompt.Contains(CountingChatClient.CommunityMarker, StringComparison.Ordinal))
    {
        return $"Acme, a manufacturing client served by the Paris office, holds the MSA 2026 contract worth {value}.";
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
/// caller-supplied function; counts subgraph summaries (prompts that carry
/// "Subgraph:"), community summaries and every other call (extraction) separately,
/// and reports a model id so the summary cache key includes it, as with a real
/// provider client.
/// </summary>
internal sealed class CountingChatClient(Func<string, string> respond) : IChatClient
{
    public const string CommunityMarker = "Summarize this community";

    private readonly ChatClientMetadata _metadata = new("offline-stub", null, "offline-stub-model");
    private int _summarizeCalls;
    private int _communityCalls;
    private int _extractionCalls;

    public int SummarizeCalls => _summarizeCalls;

    public int CommunityCalls => _communityCalls;

    public int ExtractionCalls => _extractionCalls;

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
        else if (text.Contains(CommunityMarker, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _communityCalls);
        }
        else
        {
            Interlocked.Increment(ref _extractionCalls);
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
