using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Generation;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.Performance.Caching;

/// <summary>
/// DI wiring for the scoped response and retrieval caches (Ch 21). Call
/// <see cref="AddSmartDocsCacheScope"/> once, then decorate the already
/// registered <see cref="IRetriever"/> and/or <see cref="IRagPipeline"/> with
/// <see cref="AddRetrievalCache"/> / <see cref="AddResponseCache"/>. The host must
/// also register an <see cref="IDistributedCache"/> and, for a real partition, a
/// scoped <see cref="SecurityContext"/> built from the authenticated caller;
/// without one every lookup bypasses the cache.
/// </summary>
public static class CachingRegistration
{
    /// <summary>
    /// Register the cache-partition services: a singleton
    /// <see cref="IIndexGenerationSource"/> (<see cref="StaticIndexGeneration"/>
    /// unless one is already registered), a singleton
    /// <see cref="CachedDependencyTracker"/>, and a <em>scoped</em>
    /// <see cref="ICacheScope"/> derived from the request's
    /// <see cref="SecurityContext"/> (bypass when none is registered).
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddSmartDocsCacheScope(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IIndexGenerationSource>(new StaticIndexGeneration());
        services.TryAddSingleton(sp => new CachedDependencyTracker(sp.GetService<TimeProvider>()));
        services.TryAddScoped<ICacheScope>(sp => new SecurityContextCacheScope(
            sp.GetService<SecurityContext>(),
            sp.GetRequiredService<IIndexGenerationSource>()));
        return services;
    }

    /// <summary>
    /// Decorate the last registered <see cref="IRetriever"/> with a scoped
    /// <see cref="RetrievalCache"/>. The inner registration keeps its own lifetime.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="ttl">Entry time-to-live; <see langword="null"/> uses the cache's default.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    /// <exception cref="InvalidOperationException">No <see cref="IRetriever"/> is registered yet.</exception>
    public static IServiceCollection AddRetrievalCache(this IServiceCollection services, TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSmartDocsCacheScope();
        var innerKey = Decorate<IRetriever>(services, nameof(AddRetrievalCache));
        services.AddScoped<IRetriever>(sp => new RetrievalCache(
            sp.GetRequiredKeyedService<IRetriever>(innerKey),
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<ICacheScope>(),
            ttl,
            sp.GetRequiredService<CachedDependencyTracker>()));
        return services;
    }

    /// <summary>
    /// Decorate the last registered <see cref="IRagPipeline"/> with a scoped
    /// <see cref="ResponseCache"/>. The inner registration keeps its own lifetime.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="identity">The prompt template and model the cached answers depend on.</param>
    /// <param name="ttl">Entry time-to-live; <see langword="null"/> uses the cache's default.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    /// <exception cref="InvalidOperationException">No <see cref="IRagPipeline"/> is registered yet.</exception>
    public static IServiceCollection AddResponseCache(
        this IServiceCollection services,
        ResponseCacheIdentity identity,
        TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(identity);
        services.AddSmartDocsCacheScope();
        var innerKey = Decorate<IRagPipeline>(services, nameof(AddResponseCache));
        services.AddScoped<IRagPipeline>(sp => new ResponseCache(
            sp.GetRequiredKeyedService<IRagPipeline>(innerKey),
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<ICacheScope>(),
            identity,
            ttl,
            sp.GetRequiredService<CachedDependencyTracker>()));
        return services;
    }

    // Move the last TService registration under a private service key, keeping its
    // lifetime (a singleton inner stays one instance), and return that key.
    private static object Decorate<TService>(IServiceCollection services, string caller)
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(TService) && !d.IsKeyedService)
            ?? throw new InvalidOperationException(
                $"{caller} requires an {typeof(TService).Name} to already be registered.");
        services.Remove(descriptor);

        var key = new object();
        ServiceDescriptor keyed;
        if (descriptor.ImplementationInstance is { } instance)
        {
            keyed = new ServiceDescriptor(typeof(TService), key, instance);
        }
        else if (descriptor.ImplementationFactory is { } factory)
        {
            keyed = new ServiceDescriptor(typeof(TService), key, (sp, _) => factory(sp), descriptor.Lifetime);
        }
        else
        {
            keyed = new ServiceDescriptor(typeof(TService), key, descriptor.ImplementationType!, descriptor.Lifetime);
        }

        services.Add(keyed);
        return key;
    }
}
