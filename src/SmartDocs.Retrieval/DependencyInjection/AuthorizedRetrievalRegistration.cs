using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Authorization;

namespace SmartDocs.Retrieval.DependencyInjection;

/// <summary>
/// Settings of <see cref="AuthorizedRetrievalRegistration.AddSmartDocsAuthorizedRetrieval"/>.
/// Reference type, not printed.
/// </summary>
public sealed record AuthorizedRetrievalOptions
{
    /// <summary>The alias (logical index) name, reported as the store's collection name outside a request.</summary>
    public string LogicalName { get; init; } = "smartdocs";

    /// <summary>Over-fetch settings of the <see cref="AuthorizedVectorStore"/>.</summary>
    public AuthorizedSearchOptions Search { get; init; } = new();

    /// <summary>
    /// Optional parent resolution, placed between the guard and the generation router
    /// (for example <c>inner =&gt; new ParentResolvingVectorStore(inner)</c> from
    /// <c>SmartDocs.Ingestion</c>). <see langword="null"/> when the index holds plain chunks.
    /// </summary>
    public Func<IVectorStore, IVectorStore>? ParentResolution { get; init; }
}

/// <summary>
/// Composes the authorized reader path (Chapter 13 with Chapter 25): the request's
/// <see cref="RetrievalContext"/> is the only way in, the generation it was pinned to
/// is the only index read, and every retriever with an index of its own crosses the
/// same exit check.
/// </summary>
public static class AuthorizedRetrievalRegistration
{
    /// <summary>
    /// Registers the reader <see cref="IVectorStore"/> as
    /// <see cref="AuthorizedVectorStore"/> → <see cref="AuthorizedRetrievalOptions.ParentResolution"/>
    /// (when set) → <see cref="GenerationRoutingVectorStore"/> → the pinned physical index.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order matters. Parent resolution sits <em>inside</em> the guard, so the guard
    /// checks the parent rows that are actually disclosed; the generation router sits
    /// innermost, so every search reads the physical index pinned at request start and
    /// never the alias.
    /// </para>
    /// <para>
    /// Every <see cref="IVectorStore"/> registered before this call is removed, so no
    /// unguarded store stays resolvable; a host's physical store belongs to the
    /// <see cref="IGenerationIndexProvisioner"/> instead (or is attached to the in-memory
    /// provisioner). The container must supply <see cref="IIndexGenerationRegistry"/>,
    /// <see cref="IGenerationIndexProvisioner"/> and <see cref="IDisclosureGuard"/>; a
    /// missing one fails at resolve, never open. <see cref="AmbientRetrievalContextAccessor"/>
    /// is added as <see cref="IRetrievalContextAccessor"/> unless the host registered one.
    /// </para>
    /// </remarks>
    /// <param name="services">The DI container being built.</param>
    /// <param name="options">The logical name, over-fetch settings and optional parent resolution.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddSmartDocsAuthorizedRetrieval(
        this IServiceCollection services,
        AuthorizedRetrievalOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var settings = options ?? new AuthorizedRetrievalOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.LogicalName, nameof(options));
        ArgumentNullException.ThrowIfNull(settings.Search, nameof(options));

        services.TryAddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.RemoveAll<IVectorStore>();
        services.AddSingleton<IVectorStore>(sp =>
        {
            var accessor = sp.GetRequiredService<IRetrievalContextAccessor>();
            var guard = Require<IDisclosureGuard>(sp);
            IVectorStore store = new GenerationRoutingVectorStore(
                Require<IIndexGenerationRegistry>(sp),
                Require<IGenerationIndexProvisioner>(sp),
                accessor,
                settings.LogicalName);
            if (settings.ParentResolution is { } resolveParents)
            {
                store = resolveParents(store)
                    ?? throw new InvalidOperationException("AuthorizedRetrievalOptions.ParentResolution returned null.");
            }
            return new AuthorizedVectorStore(store, accessor, guard, settings.Search);
        });
        return services;
    }

    /// <summary>
    /// Registers an <see cref="IRetriever"/> that queries an index of its own (a native
    /// hybrid, a graph retriever, a sparse index) wrapped in <see cref="AuthorizingRetriever"/>,
    /// so its output crosses the <see cref="DisclosureBoundary.VectorSearch"/> exit check.
    /// </summary>
    /// <remarks>
    /// The factory receives the registered <see cref="IRetrievalContextAccessor"/>, so the
    /// retriever can also push the context's base filter and pinned index into its native
    /// query (every hybrid and graph retriever takes one). The guard is resolved with
    /// <c>GetRequiredService</c>: without one, the retriever cannot be resolved at all.
    /// </remarks>
    /// <param name="services">The DI container being built.</param>
    /// <param name="inner">Builds the retriever from the provider and the context accessor.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddSmartDocsAuthorizingRetriever(
        this IServiceCollection services,
        Func<IServiceProvider, IRetrievalContextAccessor, IRetriever> inner)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(inner);

        services.TryAddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.AddSingleton<IRetriever>(sp => Authorize(sp, inner));
        return services;
    }

    internal static AuthorizingRetriever Authorize(
        IServiceProvider sp,
        Func<IServiceProvider, IRetrievalContextAccessor, IRetriever> inner)
    {
        var accessor = sp.GetRequiredService<IRetrievalContextAccessor>();
        var guard = Require<IDisclosureGuard>(sp);
        var retriever = inner(sp, accessor)
            ?? throw new InvalidOperationException("The retriever factory returned null.");
        return retriever as AuthorizingRetriever ?? new AuthorizingRetriever(retriever, accessor, guard);
    }

    private static T Require<T>(IServiceProvider sp)
        where T : notnull =>
        sp.GetService<T>() ?? throw new InvalidOperationException(
            $"Authorized retrieval needs a registered {typeof(T).Name}; register it before resolving the reader path (access is denied by default).");
}
