// SmartDocs.Api — Ch 10, hardened in Ch 25.
//
// /health              diagnostic; reports active provider + models
// /health/composition  the named composition, every startup check, the revocation SLA
// /api/ask             POST { question }; one-shot answer with its sources in
//                      context and the citations parsed from the answer
// /api/ask/stream      POST { question }; SSE stream of {sources, token*, citations, done}
//                      using ASP.NET Core 10's first-class TypedResults.ServerSentEvents
//
// The host is one of three named compositions (SmartDocs:Composition, Ch 29):
// OfflineDemo (Development only, no key, the seeded HR snippets, a fixed demo
// principal), LocalReference (Ollama + Qdrant + the file registries + JWT) or
// AzureReference (Azure OpenAI + Azure AI Search or Qdrant + Redis + Entra ID JWT).
// Startup validates the configuration against the profile and refuses to start,
// listing every failed check. Retrieval is dense (plus the configured reranker)
// over the authorized store; no graph retriever is composed in this host.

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
using SmartDocs.Performance.Observability;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddSmartDocsCore(builder.Configuration);
// The SmartDocs meters (cost, cache lookups, audit-writer lag, online faithfulness) and the
// pipeline trace source; exported over OTLP when OTEL_EXPORTER_OTLP_ENDPOINT is set.
builder.Services.AddSmartDocsTelemetryWithExport(builder.Configuration);   // calls AddSmartDocsTelemetry()

// --- Ch 25 production hardening -------------------------------------------------

// 3.1 Resilience: register the resilient named HttpClient (4 retries + jitter,
// 30 s attempt timeout, 50% circuit breaker, 100 s total budget) for the Azure
// OpenAI + embedding transports. Registering them also tells AddSmartDocsCore
// to route the chat and embedding provider clients through these handlers and
// to switch the SDK's own retries off (one retry layer).
builder.Services.AddResilientLlmHttpClient("llm");
builder.Services.AddResilientLlmHttpClient("embeddings");

// IDistributedCache for the response cache, conversation hot store, and the Redis
// readiness probe, plus the 3.5 conversation state: Redis when SmartDocs:Cache:Redis:Host
// is set (the SmartDocs__Cache__Redis__Host app setting the Bicep writes), else the
// in-memory distributed cache and the process-local conversation store so the dev
// inner loop and tests still work. Cosmos is the durable tier behind the same seam.
builder.Services.AddSmartDocsDistributedCache(builder.Configuration);

// 3.7 Feature flags / runtime config: the configuration-backed gate over the
// Features section, read per request (Features:reranking.enabled is consumed by
// the retrieval chain below). Azure App Configuration is not wired in this host:
// a flag changes when the app's own configuration reloads, not centrally.
builder.Services.AddFeatureGate();

// 3.3 Health checks: a `self` liveness check (tag `live`) plus the dependency
// readiness probes (tag `ready`): LLM, Qdrant, Azure AI Search, Redis, Cosmos,
// Neo4j, App Configuration and blob storage. A dependency the composed
// configuration requires (the LLM, the selected backend, a configured Redis) is
// Unhealthy when missing or down, so /health/ready answers 503; the rest degrade.
builder.Services.AddSmartDocsHealthChecks(builder.Configuration);

// --- Retrieval and generation (Ch 10, Ch 25) -----------------------------------

// The named composition (Ch 29): validated at startup, then the registries, the
// active-generation pointer, the entitlement source, the disclosure guard, the
// authorized reader store, the per-request retrieval scope, the retrieval chain
// (dense, the configured reranker, the optional retrieval cache, the per-request
// Features:reranking.enabled switch), the pipeline (RagPipeline, the optional
// response cache, the budget governor at the SmartDocs:Pricing price of
// SmartDocs:Llm:ChatModel, citation grounding outermost) and, outside OfflineDemo,
// JWT bearer authentication.
var composition = builder.AddSmartDocsComposition();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Who the caller is, then whether the endpoint allows them, then the request's
// RetrievalContext (tenant, entitlements, pinned generation) around the endpoint.
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<RetrievalScopeMiddleware>();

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

// How the host was composed, and its revocation SLA (anonymous, like the other probes).
app.MapCompositionReport();

var ask = app.MapPost("/api/ask", async (AskRequest req, IRagPipeline pipeline, CancellationToken ct) =>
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
        QueryId: response.QueryId,
        RequestId: response.RequestId,
        IndexGeneration: response.IndexGeneration));
})
.WithName("Ask")
.WithTags("rag")
.RequireRetrievalScope();

#region SseEndpoint
var askStream = app.MapPost("/api/ask/stream", IResult (
    AskRequest req, IRagPipeline pipeline, SmartDocs.Core.Authorization.IRetrievalContextAccessor contexts, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Question))
    {
        return Results.BadRequest(new { error = "Question is required." });
    }
    return TypedResults.ServerSentEvents(StreamSseAsync(pipeline, contexts, req.Question, ct));
})
.WithName("AskStreaming")
.WithTags("rag")
.RequireRetrievalScope();

static async IAsyncEnumerable<SseItem<string>> StreamSseAsync(
    IRagPipeline pipeline,
    SmartDocs.Core.Authorization.IRetrievalContextAccessor contexts,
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
            // citations and done carry the same RequestId and IndexGeneration as /api/ask. A
            // replayed answer (a response-cache hit) has no stamps: the request's context fills them.
            RagStreamEventKind.Citations => new SseItem<string>(
                System.Text.Json.JsonSerializer.Serialize(
                    new StreamCitations(
                        ev.Citations ?? [],
                        ev.RequestId ?? contexts.Current?.RequestId,
                        ev.IndexGeneration ?? contexts.Current?.IndexGeneration),
                    System.Text.Json.JsonSerializerOptions.Web),
                "citations"),
            RagStreamEventKind.Error => new SseItem<string>(ev.Token ?? "", "error"),
            RagStreamEventKind.Done => new SseItem<string>(
                System.Text.Json.JsonSerializer.Serialize(
                    new StreamDone(
                        ev.RequestId ?? contexts.Current?.RequestId,
                        ev.IndexGeneration ?? contexts.Current?.IndexGeneration,
                        ev.QueryId,
                        ev.Strategy),
                    System.Text.Json.JsonSerializerOptions.Web),
                "done"),
            _ => new SseItem<string>("", "unknown"),
        };
    }
}
#endregion

// OfflineDemo has one fixed demo principal; every other composition needs a token.
if (composition != SmartDocsComposition.OfflineDemo)
{
    ask.RequireAuthorization();
    askStream.RequireAuthorization();
}

app.Run();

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
    /// <param name="RequestId">The request the answer was retrieved under (its RetrievalContext).</param>
    /// <param name="IndexGeneration">The index generation the request was pinned to.</param>
    public sealed record AskResponse(
        string Answer,
        IReadOnlyList<SourceReference> Sources,
        IReadOnlyList<SmartDocs.Generation.Citations.Citation> Citations,
        long LatencyMs,
        string Strategy,
        string? QueryId,
        string? RequestId = null,
        string? IndexGeneration = null);

    /// <summary>The data of the <c>citations</c> SSE event of /api/ask/stream.</summary>
    /// <param name="Citations">The citations parsed from the answer.</param>
    /// <param name="RequestId">The request the answer was retrieved under.</param>
    /// <param name="IndexGeneration">The index generation the request was pinned to.</param>
    public sealed record StreamCitations(
        IReadOnlyList<SmartDocs.Generation.Citations.Citation> Citations,
        string? RequestId,
        string? IndexGeneration);

    /// <summary>The data of the <c>done</c> SSE event of /api/ask/stream.</summary>
    /// <param name="RequestId">The request the answer was retrieved under.</param>
    /// <param name="IndexGeneration">The index generation the request was pinned to.</param>
    /// <param name="QueryId">The audit key of this answer, when it was audited.</param>
    /// <param name="Strategy">The strategy the composed retriever reported, when known.</param>
    public sealed record StreamDone(string? RequestId, string? IndexGeneration, string? QueryId, string? Strategy);

    public partial class Program;
}
