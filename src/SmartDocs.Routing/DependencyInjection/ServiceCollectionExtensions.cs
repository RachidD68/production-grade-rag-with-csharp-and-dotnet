using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.Routing.DependencyInjection;

/// <summary>
/// DI registration extensions for the SmartDocs routing / self-query layer.
/// Lives in <c>SmartDocs.Routing</c> (not <c>SmartDocs.Core</c>) for the same
/// reason <c>AddSmartDocsIngestion</c> lives in <c>SmartDocs.Ingestion</c>: the
/// concrete types it wires up — <see cref="QueryConstructor"/> and
/// <see cref="SelfQueryRetriever"/> — are defined here, and <c>SmartDocs.Core</c>
/// must not depend on <c>SmartDocs.Routing</c>.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the query-construction and self-query retrieval services:
    /// <see cref="QueryConstructor"/> (needs a registered <see cref="Microsoft.Extensions.AI.IChatClient"/>)
    /// and <see cref="SelfQueryRetriever"/> as an additional
    /// <see cref="IRetriever"/>. The self-query retriever also needs an
    /// <see cref="IEmbeddingService"/> and an <see cref="IVectorStore"/> (in a
    /// multi-tenant host, the authorized reader store from
    /// <c>AddSmartDocsAuthorizedRetrieval</c>).
    /// </summary>
    /// <remarks>
    /// The never-relaxed base scope is the request's <see cref="RetrievalContext"/>,
    /// read through <see cref="IRetrievalContextAccessor"/>. When the host has not
    /// registered an accessor, the ambient <see cref="AmbientRetrievalContextAccessor"/>
    /// is added; a host scope factory (<see cref="IRetrievalScopeFactory"/>) begins the
    /// context per request. A call outside a request scope is refused.
    /// </remarks>
    /// <param name="services">The DI container being built.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddSmartDocsRouting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.TryAddSingleton<QueryConstructor>();
        // Additive registration: composes with any other IRetriever already
        // registered (dense, hybrid, ...). Resolve SelfQueryRetriever directly,
        // or enumerate IRetriever to pick by Strategy == "self-query".
        //
        // SINGLETON is safe: the retriever holds no per-request state. It reads the
        // ambient RetrievalContext on every call, so each request is filtered under
        // its own tenant and entitlements (the first edition's captured
        // SecurityContext, which forced a scoped lifetime, is gone).
        services.TryAddSingleton<SelfQueryRetriever>();
        services.AddSingleton<IRetriever>(sp => sp.GetRequiredService<SelfQueryRetriever>());

        // Query routing (Ch 12). The concrete routers are registered so a host can
        // resolve a specific strategy, and a MultiSourceRouter (rule-first, with an
        // LLM-classifier fallback) is wired as the default IQueryRouter. The
        // LLM-classifier and conversational rewriter need a registered IChatClient;
        // the embedding SemanticRouter needs a registered IEmbeddingService. Both
        // are host concerns supplied by the composition root.
        services.TryAddSingleton<RuleBasedRouter>();
        services.TryAddSingleton<LlmClassifierRouter>();
        services.TryAddSingleton<SemanticRouter>();
        services.TryAddSingleton<ConversationalQueryRewriter>();
        services.TryAddSingleton<IQueryRouter>(sp => new MultiSourceRouter(
            sp.GetRequiredService<RuleBasedRouter>(),
            sp.GetRequiredService<LlmClassifierRouter>()));

        return services;
    }
}
