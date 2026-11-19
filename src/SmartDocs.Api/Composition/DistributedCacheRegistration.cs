using System.Globalization;
using Azure.Core;
using Azure.Identity;
using SmartDocs.Api.HealthChecks;
using SmartDocs.Performance.Conversations;
using StackExchange.Redis;

namespace SmartDocs.Api.Composition;

/// <summary>
/// Registers the <see cref="Microsoft.Extensions.Caching.Distributed.IDistributedCache"/>
/// and the conversation hot store from <c>SmartDocs:Cache:Redis</c>, the section
/// <c>deploy/modules/appService.bicep</c> writes as <c>SmartDocs__Cache__Redis__Host</c>
/// and <c>SmartDocs__Cache__Redis__Authentication</c>.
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
    /// loop and the tests run without Redis. With
    /// <c>SmartDocs:Cache:Redis:Authentication</c> = <see cref="RedisAuthentication.EntraId"/>
    /// the cache connects through a factory that signs in with the site's managed
    /// identity (Azure Cache for Redis runs <c>aad-enabled</c>, with no access key handed out).
    /// </summary>
    /// <param name="services">The DI container being built.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns><see langword="true"/> when Redis was composed.</returns>
    /// <exception cref="InvalidOperationException">The authentication mode is not one of <see cref="RedisAuthentication"/>.</exception>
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

        if (UsesEntraId(redis))
        {
            var credential = ManagedIdentity(redis.ManagedIdentityClientId);
            services.AddStackExchangeRedisCache(o =>
                o.ConnectionMultiplexerFactory = async () =>
                    await ConnectionMultiplexer.ConnectAsync(
                        await CreateConfigurationAsync(redis, credential).ConfigureAwait(false)).ConfigureAwait(false));
        }
        else
        {
            var connection = ConnectionString(redis);
            services.AddStackExchangeRedisCache(o => o.Configuration = connection);
        }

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

    /// <summary>
    /// The connection options for <paramref name="redis"/>: <see cref="ConnectionString"/>,
    /// plus, for <see cref="RedisAuthentication.EntraId"/>, the Entra ID sign-in. The token
    /// from <paramref name="credential"/> becomes the password and its object id the user
    /// name, and Microsoft.Azure.StackExchangeRedis re-authenticates the connections before
    /// the token expires.
    /// </summary>
    /// <param name="redis">The bound Redis settings; <see cref="RedisDependencyOptions.Host"/> must be set.</param>
    /// <param name="credential">The identity that signs in when the mode is Entra ID.</param>
    /// <returns>The options to connect with.</returns>
    /// <exception cref="InvalidOperationException">The authentication mode is not one of <see cref="RedisAuthentication"/>.</exception>
    public static async Task<ConfigurationOptions> CreateConfigurationAsync(RedisDependencyOptions redis, TokenCredential credential)
    {
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentNullException.ThrowIfNull(credential);

        var options = ConfigurationOptions.Parse(ConnectionString(redis));
        if (UsesEntraId(redis))
        {
            await options.ConfigureForAzureWithTokenCredentialAsync(credential).ConfigureAwait(false);
        }
        return options;
    }

    private static bool UsesEntraId(RedisDependencyOptions redis)
    {
        var mode = redis.Authentication?.Trim();
        if (string.IsNullOrEmpty(mode) || string.Equals(mode, RedisAuthentication.None, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.Equals(mode, RedisAuthentication.EntraId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        throw new InvalidOperationException(
            $"{RedisSectionName}:Authentication = '{redis.Authentication}' is not supported. " +
            $"Use '{RedisAuthentication.EntraId}' (managed identity) or leave it blank / '{RedisAuthentication.None}'.");
    }

    private static ManagedIdentityCredential ManagedIdentity(string? clientId) =>
        string.IsNullOrWhiteSpace(clientId)
            ? new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)
            : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));
}
