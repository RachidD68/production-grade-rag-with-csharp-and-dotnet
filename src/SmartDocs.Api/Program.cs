// SmartDocs.Api — Ch 10, hardened in Ch 25.
//
// /health             diagnostic; reports active provider + models
// /api/ask            POST { question }; one-shot answer with its sources in
//                     context and the citations parsed from the answer
// /api/ask/stream     POST { question }; SSE stream of {sources, token*, citations, done}
//                     using ASP.NET Core 10's first-class TypedResults.ServerSentEvents
//
// The vector store is chosen by SmartDocs:Retrieval:Backend. In Development it
// defaults to an in-memory store seeded with the Ch 1 HR snippets (DemoCorpus);
// every other environment must name qdrant or azure-search, and startup fails
// when it does not. Retrieval is dense (plus the configured reranker); no graph
// retriever is composed in this host.

using System.Net.ServerSentEvents;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using SmartDocs.Api;
using SmartDocs.Api.Composition;
using SmartDocs.Api.HealthChecks;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.DependencyInjection;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;
using SmartDocs.Operations.Budgeting;
using SmartDocs.Performance;
using SmartDocs.Performance.Conversations;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddSmartDocsCore(builder.Configuration);

// --- Ch 25 production hardening -------------------------------------------------

// 3.1 Resilience: register the resilient named HttpClient (4 retries + jitter,
// 30 s attempt timeout, 50% circuit breaker, 100 s total budget) for the Azure
// OpenAI + embedding transports. Registering them also tells AddSmartDocsCore
// to route the chat and embedding provider clients through these handlers and
// to switch the SDK's own retries off (one retry layer).
builder.Services.AddResilientLlmHttpClient("llm");
builder.Services.AddResilientLlmHttpClient("embeddings");

// IDistributedCache for the response cache, conversation hot store, and the Redis
// readiness probe. Redis when configured (SmartDocs:Dependencies:RedisConnection),
// else the in-memory distributed cache so the dev inner loop and tests still work.
var redisConnection = builder.Configuration[$"{DependencyEndpointOptions.SectionName}:RedisConnection"];
if (!string.IsNullOrWhiteSpace(redisConnection))
{
    builder.Services.AddStackExchangeRedisCache(o => o.Configuration = redisConnection);
}
else
{
    builder.Services.AddDistributedMemoryCache();
}

// 3.5 Conversation state: Redis-backed hot store when Redis is configured, else
// the process-local store. Cosmos is the durable tier behind the same seam.
if (!string.IsNullOrWhiteSpace(redisConnection))
{
    builder.Services.AddDistributedConversationState();
}
else
{
    builder.Services.AddInMemoryConversationState();
}

// 3.7 Feature flags / runtime config: the configuration-backed gate over the
// Features section, read per request (Features:reranking.enabled is consumed by
// the retrieval chain below). Azure App Configuration is not wired in this host:
// a flag changes when the app's own configuration reloads, not centrally.
builder.Services.AddFeatureGate();

// 3.3 Health checks: a `self` liveness check (tag `live`) plus the Qdrant /
// OpenAI / Redis / Cosmos readiness probes (tag `ready`). All degrade gracefully
// offline rather than throwing.
builder.Services.AddSmartDocsHealthChecks(builder.Configuration);

// --- Retrieval and generation (Ch 10, Ch 25) -----------------------------------

// The caller's SecurityContext, built from the authenticated principal (clearance /
// office / silo claims). Null for an anonymous request: retrieval stays unfiltered
// and both caches bypass themselves. The API has no authentication scheme of its
// own yet; a host that adds one gets per-caller filtering and cache partitions.
builder.Services.AddSmartDocsCallerScope();

// The vector store comes from SmartDocs:Retrieval:Backend (the setting the Bicep
// writes): in-memory-demo (seeded, Development only), qdrant or azure-search. An
// unknown or unsafe selection, or a missing backend setting, fails here at startup.
builder.Services.AddSmartDocsRetrievalBackend(builder.Configuration, builder.Environment);

// Dense retrieval over that store, then the configured reranker
// (SmartDocs:Reranking:Mode, wired once through AddSmartDocsReranking), then the
// optional retrieval cache, then the per-request Features:reranking.enabled switch.
builder.Services.AddSmartDocsApiRetrieval(builder.Configuration);

// RagPipeline behind IRagPipeline, then the optional response cache, then the budget
// governor (3.6, Features:budget.enforcement.enabled, metered at the SmartDocs:Pricing
// price of SmartDocs:Llm:ChatModel), then citation grounding outermost.
builder.Services.AddSmartDocsApiPipeline(builder.Configuration);

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapGet("/health", (
    IOptions<LlmClientOptions> llmOptions,
    IChatClient chat,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    ITokenCounter tokens) =>
{
    var opts = llmOptions.Value;
    return Results.Ok(new HealthResponse(
        Status: "ok",
        Provider: opts.Provider.ToString(),
        ChatModel: opts.ChatModel,
        EmbeddingModel: opts.EmbeddingModel,
        Endpoint: opts.Endpoint,
        TokenCounterEncoding: tokens.EncodingName,
        ChatClientType: chat.GetType().FullName ?? chat.GetType().Name,
        EmbeddingGeneratorType: embeddings.GetType().FullName ?? embeddings.GetType().Name));
})
.WithName("Health")
.WithTags("diagnostics");

// 3.3 Liveness vs readiness (Ch 25). /health/live runs only the `self` check —
// "the process is up" — so a dependency outage never restarts a healthy pod.
// /health/ready runs the dependency probes — "can this instance serve traffic" —
// which the load balancer / ingress uses to gate routing. The Bicep probe targets
// /health/ready. The existing /health stays as the human diagnostic view.
app.MapHealthChecks("/health/live", new()
{
    Predicate = check => check.Tags.Contains(SmartDocsHealthChecks.LiveTag),
})
.WithTags("diagnostics");

app.MapHealthChecks("/health/ready", new()
{
    Predicate = check => check.Tags.Contains(SmartDocsHealthChecks.ReadyTag),
})
.WithTags("diagnostics");

app.MapPost("/api/ask", async (AskRequest req, IRagPipeline pipeline, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Question))
    {
        return Results.BadRequest(new { error = "Question is required." });
    }

    RagResponse response;
    try
    {
        response = await pipeline.AskAsync(req.Question, ct);
    }
    catch (BudgetExceededException)
    {
        // 3.6 The governor blocked this tenant — surface a 429, not a 500.
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    // Strategy is the one the composed retriever reports (e.g. "dense",
    // "dense+rerank(llm-as-judge)", "cached:dense" on a response-cache hit).
    // Sources are every chunk placed in the prompt; Citations are the [Source N]
    // markers the answer actually used, resolved against those sources.
    return Results.Ok(new AskResponse(
        Answer: response.Answer,
        Sources: response.Sources.Select((s, i) => new SourceReference(
            Index: i + 1,
            ChunkId: s.Chunk.ChunkId,
            DocumentId: s.Chunk.DocumentId,
            Title: s.Chunk.Metadata.Title,
            Score: s.Score)).ToArray(),
        Citations: response.Citations,
        LatencyMs: response.LatencyMs,
        Strategy: response.Strategy,
        QueryId: response.QueryId));
})
.WithName("Ask")
.WithTags("rag");

app.MapPost("/api/ask/stream", IResult (AskRequest req, IRagPipeline pipeline, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Question))
    {
        return Results.BadRequest(new { error = "Question is required." });
    }
    return TypedResults.ServerSentEvents(StreamSseAsync(pipeline, req.Question, ct));
})
.WithName("AskStreaming")
.WithTags("rag");

app.Run();

static async IAsyncEnumerable<SseItem<string>> StreamSseAsync(
    IRagPipeline pipeline,
    string question,
    // ASP.NET Core binds this CancellationToken to HttpContext.RequestAborted, so
    // when the browser closes the SSE connection mid-stream the token trips,
    // AskStreamingAsync's ThrowIfCancellationRequested fires, and the upstream LLM
    // call is abandoned — we stop paying for tokens nobody will read (Ch 21 §3.4).
    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
{
    await foreach (var ev in pipeline.AskStreamingAsync(question, cancellationToken))
    {
        yield return ev.Kind switch
        {
            RagStreamEventKind.Sources => new SseItem<string>(
                System.Text.Json.JsonSerializer.Serialize(ev.Sources?.Select(s => s.Chunk.ChunkId).ToArray() ?? []),
                "sources"),
            RagStreamEventKind.Token => new SseItem<string>(ev.Token ?? "", "token"),
            RagStreamEventKind.Citations => new SseItem<string>(
                System.Text.Json.JsonSerializer.Serialize(ev.Citations ?? [], System.Text.Json.JsonSerializerOptions.Web),
                "citations"),
            RagStreamEventKind.Error => new SseItem<string>(ev.Token ?? "", "error"),
            RagStreamEventKind.Done => new SseItem<string>("", "done"),
            _ => new SseItem<string>("", "unknown"),
        };
    }
}

namespace SmartDocs.Api
{
    public sealed record HealthResponse(
        string Status, string Provider, string ChatModel, string EmbeddingModel,
        string Endpoint, string TokenCounterEncoding, string ChatClientType, string EmbeddingGeneratorType);

    public sealed record AskRequest(string Question);

    /// <summary>One chunk placed in the prompt, numbered as the prompt numbers it (<c>[Source N]</c>).</summary>
    public sealed record SourceReference(int Index, string ChunkId, string DocumentId, string Title, double Score);

    /// <summary>The /api/ask response.</summary>
    /// <param name="Answer">The generated answer.</param>
    /// <param name="Sources">Every source in context, cited or not.</param>
    /// <param name="Citations">The citations parsed from the answer (see <see cref="SmartDocs.Generation.Citations.Citation"/>).</param>
    /// <param name="LatencyMs">Wall-clock time of the pipeline run.</param>
    /// <param name="Strategy">The strategy the composed retriever reported.</param>
    /// <param name="QueryId">The audit key of this answer.</param>
    public sealed record AskResponse(
        string Answer,
        IReadOnlyList<SourceReference> Sources,
        IReadOnlyList<SmartDocs.Generation.Citations.Citation> Citations,
        long LatencyMs,
        string Strategy,
        string? QueryId);

    public partial class Program;
}
