using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;
using SmartDocs.Generation.Citations;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Operations.Budgeting;
using SmartDocs.Operations.Compliance;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Performance.Cost;
using SmartDocs.Reranking;
using SmartDocs.Reranking.DependencyInjection;
using SmartDocs.Retrieval;

namespace SmartDocs.Api.Composition;

/// <summary>
/// The SmartDocs.Api composition, step by step. Every step registers only what
/// its configuration asks for, and refuses at startup a configuration it cannot
/// honour. The retrieval chain and the pipeline are <em>scoped</em>; none of them
/// reads the caller: the request's <see cref="RetrievalContext"/> is ambient
/// (<see cref="RetrievalScopeMiddleware"/>), the store authorizes under it, and the
/// caches partition by its <see cref="RetrievalContext.PartitionKey"/>.
/// <para>
/// Retriever, inner to outer: <see cref="DenseRetriever"/> over the authorized
/// store (<c>AddSmartDocsAuthorizedRetrieval</c>), then <see cref="RerankingMiddleware"/> (<c>SmartDocs:Reranking:Mode</c>),
/// then <see cref="RetrievalCache"/> (<c>SmartDocs:Cache:Retrieval:Enabled</c>),
/// then the per-request <c>reranking.enabled</c> switch.
/// </para>
/// <para>
/// Pipeline, inner to outer: <see cref="RagPipeline"/>, then
/// <see cref="ResponseCache"/> (<c>SmartDocs:Cache:Response:Enabled</c>), then
/// <see cref="BudgetEnforcingPipeline"/> (<c>Features:budget.enforcement.enabled</c>),
/// then <see cref="CitationGroundingPipeline"/> outermost.
/// </para>
/// </summary>
public static class ApiCompositionExtensions
{
    /// <summary>The request-time flag that can switch a configured reranker off (default: on).</summary>
    public const string RerankingFlag = "reranking.enabled";

    /// <summary>The composition-time flag that adds the budget governor.</summary>
    public const string BudgetEnforcementFlag = "budget.enforcement.enabled";

    /// <summary>The reranking modes the API can compose.</summary>
    private static readonly string[] SupportedRerankingModes = ["none", "llm", "cohere"];

    /// <summary>
    /// Register the retrieval chain over the already registered <see cref="IVectorStore"/>.
    /// </summary>
    /// <param name="services">The DI container being built.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    /// <exception cref="InvalidOperationException"><c>SmartDocs:Reranking:Mode</c> is not one the API can compose.</exception>
    public static IServiceCollection AddSmartDocsApiRetrieval(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // The query is embedded through IEmbeddingService so it picks up the model's
        // query task prefix. EmbeddingPrompt.None keeps OpenAI/Azure behavior; an
        // Ollama deployment would pass EmbeddingPrompt.Nomic/Mxbai here. Dimensions
        // is metadata the dense path never reads (1 satisfies the positive guard).
        services.AddSingleton<IEmbeddingService>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<LlmClientOptions>>().Value;
            return new EmbeddingService(
                sp.GetRequiredService<Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>>(),
                opts.EmbeddingModel,
                dimensions: 1,
                sp.GetRequiredService<ILogger<EmbeddingService>>());
        });

        // The base strategy: dense search over the authorized reader store, which pre-filters
        // by the ambient RetrievalContext, reads the pinned generation and checks the exit.
        services.AddScoped(sp => new DenseRetriever(
            sp.GetRequiredService<IEmbeddingService>(),
            sp.GetRequiredService<IVectorStore>()));
        services.AddScoped<IRetriever>(sp => sp.GetRequiredService<DenseRetriever>());

        var mode = configuration["SmartDocs:Reranking:Mode"]?.Trim();
        var rerank = !string.IsNullOrEmpty(mode) && mode != "none";
        if (!string.IsNullOrEmpty(mode) && !SupportedRerankingModes.Contains(mode, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"SmartDocs:Reranking:Mode = '{mode}' cannot be composed by SmartDocs.Api. Expected one of: " +
                string.Join(", ", SupportedRerankingModes) +
                " ('onnx' needs the SmartDocs.Reranking.Onnx adapter, which this host does not reference).");
        }

        if (rerank)
        {
            // AddSmartDocsReranking reads Mode, CandidateCount and MinScore from
            // IOptions<SmartDocsOptions>; unbound, they silently fall back to "none".
            services.AddOptions<SmartDocsOptions>().Bind(configuration.GetSection(SmartDocsOptions.SectionName));
            services.Configure<CohereRerankerOptions>(configuration.GetSection("SmartDocs:Reranking:Cohere"));
            // Once: AddSmartDocsReranking does not wrap an IRetriever that is already
            // a RerankingMiddleware, and nothing else in this host reranks.
            services.AddSmartDocsReranking();
        }

        if (configuration.GetValue("SmartDocs:Cache:Retrieval:Enabled", false)
            || configuration.GetValue("SmartDocs:Cache:Response:Enabled", false))
        {
            // The bus that carries invalidations between instances (and from the reindex job):
            // SmartDocs:Cache:Invalidation:Bus = in-process (default) or postgres (LISTEN/NOTIFY).
            services.AddCacheInvalidationBus(configuration);
        }
        if (configuration.GetValue("SmartDocs:Cache:Retrieval:Enabled", false))
        {
            services.AddRetrievalCache();
        }

        if (rerank)
        {
            // Request-time switch over the composed reranker: Features:reranking.enabled
            // = false serves the plain dense results (and reports "dense"). Absent, the
            // configured Mode applies. The gate reads configuration per request.
            var reranked = MoveToKey<IRetriever>(services);
            services.AddScoped<IRetriever>(sp =>
                sp.GetRequiredService<IFeatureGate>().GetValue(RerankingFlag, true)
                    ? sp.GetRequiredKeyedService<IRetriever>(reranked)
                    : sp.GetRequiredService<DenseRetriever>());
        }

        return services;
    }

    /// <summary>
    /// Register the RAG pipeline and its decorators over the registered <see cref="IRetriever"/>.
    /// </summary>
    /// <param name="services">The DI container being built.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// The response cache is enabled without <c>SmartDocs:Cache:Response:PromptTemplateVersion</c>,
    /// or budget enforcement is enabled without a valid <c>SmartDocs:Pricing</c> table
    /// holding a chat price for <c>SmartDocs:Llm:ChatModel</c>.
    /// </exception>
    public static IServiceCollection AddSmartDocsApiPipeline(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var chatModel = configuration[$"{LlmClientOptions.SectionName}:ChatModel"];

        services.AddSingleton(sp => new PromptTemplateEngine(sp.GetRequiredService<ITokenCounter>()));
        services.AddScoped<RagPipeline>();
        // Callers depend on IRagPipeline so the decorators below wrap it transparently.
        services.AddScoped<IRagPipeline>(sp => sp.GetRequiredService<RagPipeline>());

        if (configuration.GetValue("SmartDocs:Cache:Response:Enabled", false))
        {
            var promptVersion = configuration["SmartDocs:Cache:Response:PromptTemplateVersion"];
            if (string.IsNullOrWhiteSpace(promptVersion) || string.IsNullOrWhiteSpace(chatModel))
            {
                throw new InvalidOperationException(
                    "SmartDocs:Cache:Response:Enabled needs SmartDocs:Cache:Response:PromptTemplateVersion (bump it on every prompt deploy) " +
                    $"and {LlmClientOptions.SectionName}:ChatModel: both are part of every cache key.");
            }
            services.AddResponseCache(new ResponseCacheIdentity(PromptTemplateVersion: promptVersion, ModelId: chatModel));
        }

        if (configuration.GetValue($"{ConfigurationFeatureGate.SectionName}:{BudgetEnforcementFlag}", false))
        {
            if (string.IsNullOrWhiteSpace(chatModel))
            {
                throw new InvalidOperationException(
                    $"Budget enforcement meters at the price of {LlmClientOptions.SectionName}:ChatModel, which is not set.");
            }
            // The price table is validated now, and the chat model's price is required:
            // a quota is never metered at another model's price.
            services.AddTokenPricing(configuration);
            var prices = services.Last(d => d.ServiceType == typeof(TokenPriceTable) && !d.IsKeyedService)
                .ImplementationInstance as TokenPriceTable;
            prices?.GetRequiredChatPricing(chatModel);
            services.AddBudgetEnforcement(deployment: chatModel);
        }

        // Online faithfulness sampling (SmartDocs:Faithfulness:Sampling:Enabled): every answered
        // response is queued for the hosted sampler, which judges a small share off the request
        // path and records rag.faithfulness.sample.
        if (services.AddFaithfulnessSampling(configuration))
        {
            var sampled = MoveToKey<IRagPipeline>(services);
            services.AddScoped<IRagPipeline>(sp => new FaithfulnessSamplingPipeline(
                sp.GetRequiredKeyedService<IRagPipeline>(sampled), sp.GetRequiredService<FaithfulnessSamplingInbox>()));
        }

        // Outermost: every answer, cached or not, is parsed for [Source N] markers
        // against its own sources. An AuditLogger or ICitationVerifier registered in
        // the container is used; neither is registered by default. The audit row and the
        // response take the request id, tenant, subject, policy version and pinned
        // generation from the ambient RetrievalContext; the API carries no GDPR data
        // subject, so no IAuditCallerAccessor is composed.
        var inner = MoveToKey<IRagPipeline>(services);
        services.AddScoped<IRagPipeline>(sp => sp.GetRequiredKeyedService<IRagPipeline>(inner).WithCitationGrounding(
            new CitationGroundingOptions
            {
                AuditLogger = sp.GetService<AuditLogger>(),
                Verifier = sp.GetService<ICitationVerifier>(),
                Caller = sp.GetService<IAuditCallerAccessor>(),
                ContextAccessor = sp.GetService<IRetrievalContextAccessor>(),
            }));

        return services;
    }

    // Move the last TService registration under a private key, keeping its lifetime,
    // so a new registration can wrap it. Returns the key.
    private static object MoveToKey<TService>(IServiceCollection services)
    {
        var descriptor = services.Last(d => d.ServiceType == typeof(TService) && !d.IsKeyedService);
        services.Remove(descriptor);
        var key = new object();
        services.Add(descriptor.ImplementationInstance is { } instance
            ? new ServiceDescriptor(typeof(TService), key, instance)
            : descriptor.ImplementationFactory is { } factory
                ? new ServiceDescriptor(typeof(TService), key, (sp, _) => factory(sp), descriptor.Lifetime)
                : new ServiceDescriptor(typeof(TService), key, descriptor.ImplementationType!, descriptor.Lifetime));
        return key;
    }
}
