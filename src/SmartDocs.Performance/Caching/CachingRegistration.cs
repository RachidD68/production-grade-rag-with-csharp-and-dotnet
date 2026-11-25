using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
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
    /// A <see cref="SecurityContext"/> alone never partitions a cache: it has no tenant and
    /// no policy version, so two tenants with the same clearance would share entries. A
    /// host begins a <see cref="RetrievalContext"/> per request instead (SmartDocs.Api does
    /// it in <c>RetrievalScopeMiddleware</c>).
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

    /// <summary>
    /// Select the bus that carries cache invalidations between instances, from
    /// <c>SmartDocs:Cache:Invalidation:Bus</c>: <c>in-process</c> (default; this process
    /// only) or <c>postgres</c> (<see cref="PostgresCacheInvalidationBus"/> over
    /// <c>SmartDocs:Cache:Invalidation:Postgres:ConnectionString</c>, channel
    /// <c>SmartDocs:Cache:Invalidation:Postgres:Channel</c>, default
    /// <see cref="PostgresCacheInvalidationBus.DefaultChannel"/>). The PostgreSQL bus also
    /// gets a hosted service that starts its listener with the host. Replaces a bus
    /// registered before, so it may be called before or after the caches.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    /// <exception cref="InvalidOperationException">The bus is unknown, or <c>postgres</c> has no connection string.</exception>
    public static IServiceCollection AddCacheInvalidationBus(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var bus = configuration[$"{InvalidationSection}:Bus"]?.Trim();
        if (string.IsNullOrEmpty(bus) || bus == InProcessBus)
        {
            services.RemoveAll<ICacheInvalidationBus>();
            services.AddSingleton<ICacheInvalidationBus, InProcessCacheInvalidationBus>();
            return services;
        }
        if (bus != PostgresBus)
        {
            throw new InvalidOperationException(
                $"{InvalidationSection}:Bus = '{bus}' is not a cache invalidation bus. Expected '{InProcessBus}' or '{PostgresBus}'.");
        }
        var connectionString = configuration[$"{InvalidationSection}:Postgres:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"{InvalidationSection}:Bus = postgres needs {InvalidationSection}:Postgres:ConnectionString.");
        }
        var channel = configuration[$"{InvalidationSection}:Postgres:Channel"];
        services.RemoveAll<ICacheInvalidationBus>();
        services.TryAddSingleton(sp => new PostgresCacheInvalidationBus(
            NpgsqlDataSource.Create(connectionString),
            string.IsNullOrWhiteSpace(channel) ? PostgresCacheInvalidationBus.DefaultChannel : channel,
            sp.GetService<ILogger<PostgresCacheInvalidationBus>>(),
            ownsDataSource: true));
        services.AddSingleton<ICacheInvalidationBus>(sp => sp.GetRequiredService<PostgresCacheInvalidationBus>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, CacheInvalidationListenerService>());
        return services;
    }

    /// <summary>The configuration section of the invalidation bus.</summary>
    public const string InvalidationSection = "SmartDocs:Cache:Invalidation";

    /// <summary>The <c>Bus</c> value of the process-local bus (the default).</summary>
    public const string InProcessBus = "in-process";

    /// <summary>The <c>Bus</c> value of the PostgreSQL <c>LISTEN/NOTIFY</c> bus.</summary>
    public const string PostgresBus = "postgres";

    // One CacheInvalidator over the shared tracker, reached through a CacheInvalidationRelay
    // registered as the IPublicationObserver: a DocumentPublicationService composed from the
    // same container evicts the cached entries that cited a republished document here, and
    // the relay broadcasts the change on the bus (in-process unless AddCacheInvalidationBus
    // chose another) so every other instance evicts its own.
    private static void AddPublicationInvalidation(IServiceCollection services)
    {
        services.TryAddSingleton<ICacheInvalidationBus, InProcessCacheInvalidationBus>();
        services.TryAddSingleton(sp => new CacheInvalidator(
            sp.GetRequiredService<IDistributedCache>(),
            sp.GetRequiredService<CachedDependencyTracker>()));
        services.TryAddSingleton(sp => new CacheInvalidationRelay(
            sp.GetRequiredService<CacheInvalidator>(),
            sp.GetRequiredService<ICacheInvalidationBus>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPublicationObserver, CacheInvalidationRelay>(
            sp => sp.GetRequiredService<CacheInvalidationRelay>()));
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

/// <summary>
/// Starts the PostgreSQL invalidation listener with the host, after resolving the
/// <see cref="CacheInvalidationRelay"/> (when the caches registered one) so its
/// subscription exists before the first notification arrives.
/// </summary>
internal sealed class CacheInvalidationListenerService(IServiceProvider services, PostgresCacheInvalidationBus bus) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = services.GetService<CacheInvalidationRelay>();
        return bus.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => bus.StopAsync(cancellationToken);
}
