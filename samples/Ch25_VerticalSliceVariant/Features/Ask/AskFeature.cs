using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.VectorStores;

namespace RagInDotNet.Samples.Ch25_VerticalSliceVariant.Features.Ask;

/// <summary>
/// Vertical-Slice "Ask" feature: request + response + handler + endpoint
/// mapper + DI registration all live in this single file. Compare with
/// SmartDocs.Api/Program.cs (horizontal layering across multiple projects).
/// </summary>
/// <remarks>
/// The slice keeps the same retrieval contract as the API's OfflineDemo composition:
/// every row is stamped with its tenant, the reader store is an
/// <see cref="AuthorizedVectorStore"/>, and the handler begins the request's ambient
/// <see cref="RetrievalContext"/> (a fixed demo principal through
/// <see cref="DemoRetrievalScopeFactory"/>) before it asks. Outside that scope the
/// store denies by default. It uses the metadata-only guard; the API composes the full
/// DisclosureGuard over a document registry.
/// </remarks>
public static class AskFeature
{
    /// <summary>The demo tenant every seeded row belongs to.</summary>
    public const string Tenant = "contoso-demo";

    private const string Generation = "g-vsa-001";
    private const string PhysicalIndex = "vsa-demo__g-vsa-001";

    public sealed record AskRequest(string Question);
    public sealed record AskResponse(string Answer, IReadOnlyList<string> SourceChunkIds, long LatencyMs, string IndexGeneration);

    public static void RegisterServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The request's retrieval scope: the demo subject, entitled to Internal rows, and
        // the one generation the slice serves.
        var entitlements = new InMemoryEntitlementSource();
        entitlements.Set(Tenant, "demo-user", new Entitlements(new SecurityContext("Internal"), new HashSet<string>()));
        services.AddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.AddSingleton<IRetrievalScopeFactory>(new DemoRetrievalScopeFactory(
            entitlements,
            new InMemoryActiveGenerationPointer(new ActiveGeneration(Generation, PhysicalIndex, "1")),
            Tenant));

        services.AddSingleton<IVectorStore>(sp =>
        {
            var store = new InMemoryVectorStore(PhysicalIndex);
            var emb = sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            SeedAsync(store, emb, sp.GetRequiredService<IOptions<LlmClientOptions>>().Value.EmbeddingModel).GetAwaiter().GetResult();
            return new AuthorizedVectorStore(store, sp.GetRequiredService<IRetrievalContextAccessor>(), new MetadataDisclosureGuard());
        });
        services.AddSingleton<IEmbeddingService>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<LlmClientOptions>>().Value;
            // Dimensions is metadata the dense path never reads; 1 satisfies the guard.
            return new EmbeddingService(
                sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                opts.EmbeddingModel,
                dimensions: 1,
                sp.GetRequiredService<ILogger<EmbeddingService>>());
        });
        services.AddSingleton<IRetriever>(sp =>
            new DenseRetriever(
                sp.GetRequiredService<IEmbeddingService>(),
                sp.GetRequiredService<IVectorStore>()));
        services.AddSingleton(sp =>
            new PromptTemplateEngine(sp.GetRequiredService<ITokenCounter>()));
        services.AddSingleton<RagPipeline>();
    }

    public static void MapEndpoints(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost("/api/ask", async (
            AskRequest req,
            HttpContext http,
            IRetrievalScopeFactory scopes,
            RagPipeline pipeline,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Question))
            {
                return Results.BadRequest(new { error = "Question is required." });
            }

            // One request, one RetrievalContext: begun here, read by the authorized store.
            await using var scope = await scopes.BeginAsync(http.User, http.TraceIdentifier, ct);
            var resp = await pipeline.AskAsync(req.Question, ct);
            return Results.Ok(new AskResponse(
                resp.Answer,
                [.. resp.Sources.Select(s => s.Chunk.ChunkId)],
                resp.LatencyMs,
                scope.Context.IndexGeneration));
        }).WithName("Ask");
    }

    private static async Task SeedAsync(InMemoryVectorStore store, IEmbeddingGenerator<string, Embedding<float>> embeddings, string model)
    {
        string[] snippets =
        [
            "Employees at the Montreal office receive 20 paid vacation days per fiscal year.",
            "Sick leave is unlimited; please notify your manager within 24 hours.",
            "Remote work is allowed up to 3 days per week with manager approval.",
        ];
        // Stamped like a published row: tenant, version and generation. An unstamped row
        // (TenantId null) is unknown ownership and is denied under a RetrievalContext.
        var meta = new DocumentMetadata("vsa", "hr-policies", "HR", "Montreal", "Internal", "Policy",
            2026, "Author", new DateOnly(2026, 1, 1), "VSA Demo")
        {
            TenantId = Tenant,
            DocumentVersion = "sha-vsa-demo-v1",
            IndexGeneration = Generation,
        };
        var emb = await embeddings.GenerateAsync(snippets);
        var chunks = snippets.Select((t, i) =>
            new EmbeddedChunk(
                new DocumentChunk($"vsa#{i}", "vsa", i, t, 0, t.Length, meta),
                emb[i].Vector,
                model)).ToArray();
        await store.UpsertAsync(chunks);
    }
}
