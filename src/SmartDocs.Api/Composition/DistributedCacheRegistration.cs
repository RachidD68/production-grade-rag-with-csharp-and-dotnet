using System.Globalization;
using SmartDocs.Api.HealthChecks;
using SmartDocs.Performance.Conversations;

namespace SmartDocs.Api.Composition;

/// <summary>
/// Registers the <see cref="Microsoft.Extensions.Caching.Distributed.IDistributedCache"/>
/// and the conversation hot store from <c>SmartDocs:Cache:Redis</c>, the section
/// <c>deploy/modules/appService.bicep</c> writes as <c>SmartDocs__Cache__Redis__Host</c>.
/// </summary>
public static class DistributedCacheRegistration
{
    /// <summary>The configuration section of the Redis settings.</summary>
    public const string RedisSectionName = DependencyEndpointOptions.SectionName + ":Cache:Redis";

    /// <summary>The Azure Cache for Redis TLS port: TLS is on by default there.</summary>
    public const int AzureTlsPort = 6380;

    /// <summary>
    /// Redis when <c>SmartDocs:Cache:Redis:Host</c> is set, else the in-memory
    /// distributed cache and the process-local conversation store, so the dev inner
    /// loop and the tests run without Redis.
    /// </summary>
    /// <param name="services">The DI container being built.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns><see langword="true"/> when Redis was composed.</returns>
    public static bool AddSmartDocsDistributedCache(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var redis = configuration.GetSection(RedisSectionName).Get<RedisDependencyOptions>() ?? new RedisDependencyOptions();
        if (string.IsNullOrWhiteSpace(redis.Host))
        {
            services.AddDistributedMemoryCache();
            services.AddInMemoryConversationState();
            return false;
        }

        var connection = ConnectionString(redis);
        services.AddStackExchangeRedisCache(o => o.Configuration = connection);
        services.AddDistributedConversationState();
        return true;
    }

    /// <summary>
    /// The StackExchange.Redis configuration string for <paramref name="redis"/>:
    /// the <c>host:port</c>, TLS when <see cref="RedisDependencyOptions.Ssl"/> says so
    /// (or, when unset, on port <see cref="AzureTlsPort"/>), and <c>abortConnect=false</c>
    /// so an outage at startup degrades to readiness failures instead of a crash.
    /// </summary>
    /// <param name="redis">The bound Redis settings; <see cref="RedisDependencyOptions.Host"/> must be set.</param>
    /// <returns>The configuration string.</returns>
    public static string ConnectionString(RedisDependencyOptions redis)
    {
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentException.ThrowIfNullOrWhiteSpace(redis.Host);

        var host = redis.Host.Trim();
        var ssl = redis.Ssl ?? host.EndsWith(":" + AzureTlsPort.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return ssl ? $"{host},ssl=true,abortConnect=false" : $"{host},abortConnect=false";
    }
}
