using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Registry;
using SmartDocs.Generation;

namespace SmartDocs.Performance.Caching;

/// <summary>
/// DI wiring for the partitioned response and retrieval caches (Ch 24). Call
/// <see cref="AddSmartDocsCacheScope"/> once, then decorate the already
/// registered <see cref="IRetriever"/> and/or <see cref="IRagPipeline"/> with
/// <see cref="AddRetrievalCache"/> / <see cref="AddResponseCache"/>. The host must
/// also register an <see cref="IDistributedCache"/> and, for a real partition, an
/// <see cref="IRetrievalContextAccessor"/> whose context a per-request
/// <see cref="IRetrievalScopeFactory"/> begins; without a context every lookup
/// bypasses the cache. When an <see cref="IDisclosureGuard"/> is registered, every
/// hit is reauthorized through it.
/// </summary>
public static class CachingRegistration
{
    /// <summary>
    /// Register the cache-partition services: a singleton
    /// <see cref="CachedDependencyTracker"/> and a <em>scoped</em>
    /// <see cref="ICacheScope"/>. The scope is a <see cref="RetrievalContextCacheScope"/>
    /// over the registered <see cref="IRetrievalContextAccessor"/>; without an accessor
    /// it is <see cref="BypassCacheScope"/>.
    /// </summary>
    /// <remarks>
    /// Transitional, until the API begins a <see cref="RetrievalContext"/> per request
    /// (wave 4): a host that registers no accessor but a scoped
    /// <see cref="SecurityContext"/> keeps its former clearance / office / silo
    /// partition. That partition has no tenant and no policy version; a host with
    /// more than one tenant must register the accessor.
    /// </remarks>
    /// <param name="services">The DI service collection.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddSmartDocsCacheScope(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(sp => new CachedDependencyTracker(sp.GetService<TimeProvider>()));
        services.TryAddScoped<ICacheScope>(sp =>
            sp.GetService<IRetrievalContextAccessor>() is { } accessor
                ? new RetrievalContextCacheScope(accessor)
                : sp.GetService<SecurityContext>() is { } security
                    ? new SecurityContextBridgeScope(security)
                    : BypassCacheScope.Instance);
        return services;
    }

    /// <summary>
    /// Decorate the last registered <see cref="IRetriever"/> with a scoped
    /// <see cref="RetrievalCache"/>. The inner registration keeps its own lifetime. A
    /// registered <see cref="IDisclosureGuard"/> reauthorizes every hit, and a singleton
    /// <see cref="CacheInvalidator"/> is registered as an <see cref="IPublicationObserver"/>.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="ttl">Entry time-to-live; <see langword="null"/> uses the cache's default.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    /// <exception cref="InvalidOperationException">No <see cref="IRetriever"/> is registered yet.</exception>
    public static IServiceCollection AddRetrievalCache(this IServiceCollection services, TimeSpan? ttl = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSmartDocsCacheScope();
        AddPublicationInvalidation(services);
        var innerKey = Decorate<IRetriever>(services, nameof(AddRetrievalCache));
        services.AddScoped<IRetriever>(sp => new RetrievalCache(
            sp.GetRequiredKeyedService<IRetriever>(innerKey),
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<ICacheScope>(),
            ttl,
            sp.GetRequiredService<CachedDependencyTracker>(),
            sp.GetService<IDisclosureGuard>()));
        return services;
    }

    /// <summary>
    /// Decorate the last registered <see cref="IRagPipeline"/> with a scoped
    /// <see cref="ResponseCache"/>. The inner registration keeps its own lifetime. A
    /// registered <see cref="IDisclosureGuard"/> reauthorizes every hit, and a singleton
    /// <see cref="CacheInvalidator"/> is registered as an <see cref="IPublicationObserver"/>.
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
        AddPublicationInvalidation(services);
        var innerKey = Decorate<IRagPipeline>(services, nameof(AddResponseCache));
        services.AddScoped<IRagPipeline>(sp => new ResponseCache(
            sp.GetRequiredKeyedService<IRagPipeline>(innerKey),
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<ICacheScope>(),
            identity,
            ttl,
            sp.GetRequiredService<CachedDependencyTracker>(),
            sp.GetService<IDisclosureGuard>()));
        return services;
    }

    // One CacheInvalidator over the shared tracker, also registered as an
    // IPublicationObserver so a DocumentPublicationService composed from the same
    // container evicts the cached entries that cited a republished document.
    private static void AddPublicationInvalidation(IServiceCollection services)
    {
        services.TryAddSingleton(sp => new CacheInvalidator(
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<CachedDependencyTracker>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPublicationObserver, CacheInvalidator>(
            sp => sp.GetRequiredService<CacheInvalidator>()));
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

    // The pre-RetrievalContext partition (clearance, office, silo), kept only for a host
    // that has no IRetrievalContextAccessor yet. It has no Context, so with an
    // IDisclosureGuard registered the caches bypass instead of serving unauthorized hits.
    private sealed class SecurityContextBridgeScope(SecurityContext security) : ICacheScope
    {
        public string? PartitionKey { get; } = string.IsNullOrWhiteSpace(security.ClearanceLevel)
            ? null
            : CacheKeys.Digest(
                "scope:security:v1",
                security.ClearanceLevel,
                string.IsNullOrWhiteSpace(security.Office) ? string.Empty : security.Office,
                string.IsNullOrWhiteSpace(security.Silo) ? string.Empty : security.Silo);

        public RetrievalContext? Context => null;

        public bool Permits(Core.Documents.DocumentMetadata metadata) => security.ToFilter().Matches(metadata);
    }
}
