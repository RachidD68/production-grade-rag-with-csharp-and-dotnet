using System.Text;
using Azure.Core;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartDocs.Api.Composition;
using SmartDocs.Api.HealthChecks;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// The Redis connection the API builds from <c>SmartDocs:Cache:Redis</c>: TLS on the
/// Azure TLS port by default, an explicit <c>Ssl</c> wins, <c>abortConnect=false</c>
/// always, and an Entra ID (managed identity) sign-in when
/// <c>SmartDocs:Cache:Redis:Authentication</c> is <c>EntraId</c>, because
/// deploy/modules/redis.bicep runs Azure Cache for Redis with <c>aad-enabled</c>.
/// </summary>
public sealed class DistributedCacheRegistrationTests
{
    private const string AzureHost = "redis.example.redis.cache.windows.net:6380";
    private const string ObjectId = "11111111-2222-3333-4444-555555555555";

    [Theory]
    [InlineData("localhost:6379", null, "localhost:6379,abortConnect=false")]
    [InlineData(AzureHost, null, AzureHost + ",ssl=true,abortConnect=false")]
    [InlineData("localhost:6379", true, "localhost:6379,ssl=true,abortConnect=false")]
    [InlineData(AzureHost, false, AzureHost + ",abortConnect=false")]
    public void Connection_string_follows_the_host_and_ssl_settings(string host, bool? ssl, string expected)
    {
        var actual = DistributedCacheRegistration.ConnectionString(new RedisDependencyOptions { Host = host, Ssl = ssl });

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Entra_id_signs_in_with_the_managed_identity_token_instead_of_a_key()
    {
        var credential = new FakeTokenCredential(UnsignedJwt(ObjectId));
        var redis = new RedisDependencyOptions { Host = AzureHost, Authentication = RedisAuthentication.EntraId };

        var options = await DistributedCacheRegistration.CreateConfigurationAsync(redis, credential);

        Assert.True(credential.Calls > 0, "The token credential was never asked for a token.");
        Assert.Equal(ObjectId, options.User);
        Assert.Equal(credential.Token, options.Password);
        Assert.True(options.Ssl);
        Assert.False(options.AbortOnConnectFail);
    }

    [Fact]
    public async Task Without_entra_id_the_connection_carries_no_credential()
    {
        var credential = new FakeTokenCredential(UnsignedJwt(ObjectId));
        var redis = new RedisDependencyOptions { Host = "localhost:6379" };

        var options = await DistributedCacheRegistration.CreateConfigurationAsync(redis, credential);

        Assert.Equal(0, credential.Calls);
        Assert.Null(options.User);
        Assert.Null(options.Password);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("None", false)]
    [InlineData("EntraId", true)]
    [InlineData("entraid", true)]
    public void The_redis_cache_connects_through_the_entra_id_factory_only_when_asked(string? authentication, bool factory)
    {
        using var provider = Compose(new Dictionary<string, string?>
        {
            ["SmartDocs:Cache:Redis:Host"] = AzureHost,
            ["SmartDocs:Cache:Redis:Authentication"] = authentication,
        });

        var options = provider.GetRequiredService<IOptions<RedisCacheOptions>>().Value;

        Assert.Equal(factory, options.ConnectionMultiplexerFactory is not null);
    }

    [Fact]
    public void An_unknown_authentication_mode_fails_at_startup()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Compose(new Dictionary<string, string?>
        {
            ["SmartDocs:Cache:Redis:Host"] = AzureHost,
            ["SmartDocs:Cache:Redis:Authentication"] = "AccessKey",
        }));

        Assert.Contains("SmartDocs:Cache:Redis:Authentication", ex.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider Compose(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSmartDocsDistributedCache(configuration);
        return services.BuildServiceProvider();
    }

    // An unsigned JWT carrying the object id claim Azure Cache for Redis uses as the user name.
    private static string UnsignedJwt(string objectId)
    {
        static string Encode(string json) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        return Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." +
               Encode($"{{\"oid\":\"{objectId}\",\"exp\":{exp}}}") + ".";
    }

    private sealed class FakeTokenCredential(string token) : TokenCredential
    {
        public string Token { get; } = token;

        public int Calls { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            return new AccessToken(Token, DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
