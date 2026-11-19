using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartDocs.Api.HealthChecks;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Configuration;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// The app settings <c>deploy/modules/appService.bicep</c> writes must be the ones
/// SmartDocs.Api reads. The test parses every <c>SmartDocs__*</c> name out of the
/// Bicep file, checks it against <see cref="Expected"/> (a mirror of the Bicep
/// list, so a new or renamed setting fails here until the API reads it), feeds the
/// names to the API the way App Service does (<c>__</c> becomes <c>:</c>) and asserts
/// the API bound each value. Construction only: no Azure service is contacted.
/// </summary>
public sealed partial class BicepSettingsBindingTests
{
    private const string AzureSearchBackend = "azure-search";
    private const string QdrantBackend = "qdrant";

    /// <summary>
    /// Mirror of the <c>SmartDocs__*</c> names in appService.bicep, with a sample
    /// value and how to read back what the API bound. A null reader means the
    /// value is consumed by the retrieval composition at startup: the test proves
    /// it by removing the setting and expecting startup to fail on that key.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string Value, Func<IServiceProvider, string?>? Bound)> Expected =
        new Dictionary<string, (string, Func<IServiceProvider, string?>?)>(StringComparer.Ordinal)
        {
            ["SmartDocs__AppConfig__Endpoint"] = ("https://appcs.example.azconfig.io", sp => Deps(sp).AppConfig.Endpoint),
            ["SmartDocs__Llm__Provider"] = ("AzureOpenAI", sp => Llm(sp).Provider.ToString()),
            ["SmartDocs__Llm__Endpoint"] = ("https://aoai.example.openai.azure.com/", sp => Llm(sp).Endpoint),
            ["SmartDocs__Llm__ChatModel"] = ("gpt-5.6-terra", sp => Llm(sp).ChatModel),
            ["SmartDocs__Llm__EmbeddingModel"] = ("text-embedding-3-small", sp => Llm(sp).EmbeddingModel),
            ["SmartDocs__Llm__ApiKey"] = ("test-key", sp => Llm(sp).ApiKey),
            ["SmartDocs__Retrieval__Backend"] = (AzureSearchBackend, sp => Deps(sp).Retrieval.Backend),
            ["SmartDocs__Retrieval__VectorSize"] = ("1536", null),
            ["SmartDocs__Retrieval__Qdrant__Host"] = ("10.0.2.4", sp => Deps(sp).Retrieval.Qdrant.Host),
            ["SmartDocs__Retrieval__Qdrant__Collection"] = ("smartdocs-chunks", sp => Deps(sp).Retrieval.Qdrant.Collection),
            ["SmartDocs__Retrieval__AzureSearch__Endpoint"] = ("https://srch.example.search.windows.net", sp => Deps(sp).Retrieval.AzureSearch.Endpoint),
            ["SmartDocs__Retrieval__AzureSearch__IndexName"] = ("smartdocs-chunks", sp => Deps(sp).Retrieval.AzureSearch.IndexName),
            ["SmartDocs__Graph__Neo4j__Uri"] = ("bolt://neo4j.example.internal:7687", sp => Deps(sp).Graph.Neo4j.Uri),
            ["SmartDocs__Graph__Neo4j__Password"] = ("neo4j-secret", sp => Deps(sp).Graph.Neo4j.Password),
            ["SmartDocs__Cache__Redis__Host"] = ("redis.example.redis.cache.windows.net:6380", sp => Deps(sp).Cache.Redis.Host),
            ["SmartDocs__Cache__Redis__Authentication"] = (RedisAuthentication.EntraId, sp => Deps(sp).Cache.Redis.Authentication),
            ["SmartDocs__Audit__Cosmos__Endpoint"] = ("https://cosmos.example.documents.azure.com:443/", sp => Deps(sp).Audit.Cosmos.Endpoint),
            ["SmartDocs__Storage__BlobEndpoint"] = ("https://st.example.blob.core.windows.net/", sp => Deps(sp).Storage.BlobEndpoint),
        };

    [GeneratedRegex(@"name:\s*'(SmartDocs__[A-Za-z0-9_]+)'", RegexOptions.CultureInvariant)]
    private static partial Regex SettingName();

    [GeneratedRegex(@"name:\s*'SmartDocs__Cache__Redis__Authentication'\s*value:\s*'([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex RedisAuthenticationSetting();

    [GeneratedRegex(@"module\s+\w+\s+'modules/redisAccessPolicyAssignment\.bicep'\s*=\s*\{(?<body>.*?)\n\}", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex RedisAccessPolicyModule();

    private static DependencyEndpointOptions Deps(IServiceProvider sp) =>
        sp.GetRequiredService<IOptions<DependencyEndpointOptions>>().Value;

    private static LlmClientOptions Llm(IServiceProvider sp) =>
        sp.GetRequiredService<IOptions<LlmClientOptions>>().Value;

    private static string FindRepoFile(string relativePath)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RAG-in-DotNet.slnx")))
            {
                return Path.Combine(dir.FullName, relativePath);
            }
        }
        throw new InvalidOperationException("RAG-in-DotNet.slnx not found above the test output directory.");
    }

    private static string ReadDeployFile(params string[] parts) =>
        File.ReadAllText(FindRepoFile(Path.Combine(["deploy", .. parts])));

    private static SortedSet<string> BicepSettingNames()
    {
        var text = ReadDeployFile("modules", "appService.bicep");
        return new SortedSet<string>(
            SettingName().Matches(text).Select(m => m.Groups[1].Value),
            StringComparer.Ordinal);
    }

    // App Service exposes each app setting as an environment variable; the .NET
    // environment-variable provider maps "__" to the ":" section separator.
    private static Dictionary<string, string?> AppServiceSettings(string backend)
    {
        var settings = Expected.ToDictionary(
            e => e.Key.Replace("__", ":", StringComparison.Ordinal),
            e => (string?)e.Value.Value,
            StringComparer.Ordinal);
        settings["SmartDocs:Retrieval:Backend"] = backend;
        return settings;
    }

    private static string AllMessages(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }
        return string.Join(" | ", messages);
    }

    [Fact]
    public void The_mirror_list_matches_the_settings_appService_bicep_writes()
    {
        var bicep = BicepSettingNames();
        var mirror = new SortedSet<string>(Expected.Keys, StringComparer.Ordinal);

        Assert.Equal(mirror, bicep);
    }

    [Theory]
    [InlineData(AzureSearchBackend)]
    [InlineData(QdrantBackend)]
    public void The_api_binds_every_setting_appService_bicep_writes(string backend)
    {
        using var host = new ApiTestHost("Production", AppServiceSettings(backend));
        var services = host.Services;

        foreach (var (name, (value, bound)) in Expected)
        {
            if (bound is null)
            {
                continue;
            }
            var expected = name == "SmartDocs__Retrieval__Backend" ? backend : value;
            Assert.True(
                string.Equals(expected, bound(services), StringComparison.Ordinal),
                $"{name}: expected the API to bind '{expected}', got '{bound(services)}'.");
        }

        // The Redis host switches the distributed cache to Redis, and the Entra ID mode
        // makes it connect through the managed-identity factory (redis.bicep: aad-enabled).
        Assert.IsAssignableFrom<RedisCache>(services.GetRequiredService<IDistributedCache>());
        Assert.NotNull(services.GetRequiredService<IOptions<RedisCacheOptions>>().Value.ConnectionMultiplexerFactory);

        // The backend keys reach the composed store.
        var store = services.GetRequiredService<IVectorStore>();
        Assert.Equal("smartdocs-chunks", store.CollectionName);
    }

    [Theory]
    [InlineData(AzureSearchBackend, "SmartDocs__Retrieval__VectorSize")]
    [InlineData(AzureSearchBackend, "SmartDocs__Retrieval__AzureSearch__Endpoint")]
    [InlineData(AzureSearchBackend, "SmartDocs__Retrieval__AzureSearch__IndexName")]
    [InlineData(QdrantBackend, "SmartDocs__Retrieval__VectorSize")]
    [InlineData(QdrantBackend, "SmartDocs__Retrieval__Qdrant__Host")]
    [InlineData(QdrantBackend, "SmartDocs__Retrieval__Qdrant__Collection")]
    public void The_retrieval_composition_requires_the_backend_settings_bicep_writes(string backend, string name)
    {
        Assert.Contains(name, BicepSettingNames());

        var settings = AppServiceSettings(backend);
        var key = name.Replace("__", ":", StringComparison.Ordinal);
        settings.Remove(key);

        using var host = new ApiTestHost("Production", settings);
        var ex = Record.Exception(() => host.Services.GetRequiredService<IVectorStore>());

        Assert.NotNull(ex);
        Assert.Contains(key, AllMessages(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void Appservice_bicep_signs_in_to_the_aad_enabled_redis_with_entra_id()
    {
        // redis.bicep hands out no access keys: Entra ID is the only way in.
        Assert.Matches(@"'aad-enabled':\s*'true'", ReadDeployFile("modules", "redis.bicep"));

        var match = RedisAuthenticationSetting().Match(ReadDeployFile("modules", "appService.bicep"));
        Assert.True(match.Success, "appService.bicep does not write SmartDocs__Cache__Redis__Authentication.");
        Assert.Equal(RedisAuthentication.EntraId, match.Groups[1].Value);
    }

    [Theory]
    [InlineData("appService.outputs.principalId")]
    [InlineData("appService.outputs.slotPrincipalId")]
    public void Main_bicep_grants_the_site_and_the_slot_a_redis_data_access_policy(string principal)
    {
        var bodies = RedisAccessPolicyModule().Matches(ReadDeployFile("main.bicep"))
            .Select(m => m.Groups["body"].Value)
            .ToList();

        Assert.Contains(bodies, body =>
            body.Contains($"principalId: {principal}", StringComparison.Ordinal) &&
            body.Contains("redisName: redis.outputs.name", StringComparison.Ordinal));
    }
}
