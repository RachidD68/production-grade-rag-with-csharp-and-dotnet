using SmartDocs.Api.Composition;
using SmartDocs.Api.HealthChecks;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// The Redis connection string the API builds from <c>SmartDocs:Cache:Redis</c>:
/// TLS on the Azure TLS port by default, an explicit <c>Ssl</c> wins, and
/// <c>abortConnect=false</c> always.
/// </summary>
public sealed class DistributedCacheRegistrationTests
{
    [Theory]
    [InlineData("localhost:6379", null, "localhost:6379,abortConnect=false")]
    [InlineData("redis.example.redis.cache.windows.net:6380", null, "redis.example.redis.cache.windows.net:6380,ssl=true,abortConnect=false")]
    [InlineData("localhost:6379", true, "localhost:6379,ssl=true,abortConnect=false")]
    [InlineData("redis.example.redis.cache.windows.net:6380", false, "redis.example.redis.cache.windows.net:6380,abortConnect=false")]
    public void Connection_string_follows_the_host_and_ssl_settings(string host, bool? ssl, string expected)
    {
        var actual = DistributedCacheRegistration.ConnectionString(new RedisDependencyOptions { Host = host, Ssl = ssl });

        Assert.Equal(expected, actual);
    }
}
