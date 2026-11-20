using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartDocs.Api.Composition;
using SmartDocs.Api.HealthChecks;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Operations.Generations;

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
    private const string ApiClientId = "11111111-2222-3333-4444-555555555555";
    private const string ReindexAlias = "smartdocs";
    private const string ApiClientIdVariable = "SMARTDOCS_API_CLIENT_ID";

    // The App Service shared mount (/home/smartdocs/...) stands in for a temp folder here:
    // the readers create their folder when it is missing.
    private static readonly string MountRoot = Path.Combine(Path.GetTempPath(), "smartdocs-bicep-settings");

    /// <summary>
    /// Mirror of the <c>SmartDocs__*</c> names in appService.bicep, with a sample
    /// value and how to read back what the API bound. A null reader means the
    /// value is consumed by the retrieval composition at startup: the test proves
    /// it by removing the setting and expecting startup to fail on that key.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string Value, Func<IServiceProvider, string?>? Bound)> Expected =
        new Dictionary<string, (string, Func<IServiceProvider, string?>?)>(StringComparer.Ordinal)
        {
            ["SmartDocs__Composition"] = ("AzureReference", sp => sp.GetRequiredService<CompositionReport>().Composition.ToString()),
            ["SmartDocs__Registry__Directory"] = (Path.Combine(MountRoot, "registry"),
                sp => ((FileDocumentRegistryReader)sp.GetRequiredService<IDocumentRegistryReader>()).Directory),
            ["SmartDocs__Generations__Directory"] = (Path.Combine(MountRoot, "generations"),
                sp => ((FileIndexGenerationRegistryReader)sp.GetRequiredService<IIndexGenerationRegistry>()).Directory),
            // The alias the reindex job publishes under (its --alias, default 'smartdocs').
            ["SmartDocs__Generations__Alias"] = (ReindexAlias, PointerAlias),
            ["SmartDocs__Authentication__Authority"] = ("https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001/v2.0", sp => Jwt(sp).Authority),
            ["SmartDocs__Authentication__Audience"] = ("api://smartdocs-api-prod", sp => Jwt(sp).Audience),
            // v1.0 tokens carry the App ID URI as 'aud', v2.0 tokens the client id: both are accepted.
            ["SmartDocs__Authentication__ValidAudiences__0"] = ("api://smartdocs-api-prod", sp => ValidAudience(sp, "api://smartdocs-api-prod")),
            ["SmartDocs__Authentication__ValidAudiences__1"] = (ApiClientId, sp => ValidAudience(sp, ApiClientId)),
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

    private static JwtBearerOptions Jwt(IServiceProvider sp) =>
        sp.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);

    /// <summary><paramref name="audience"/> when the JWT bearer options accept it as an <c>aud</c>; null otherwise.</summary>
    private static string? ValidAudience(IServiceProvider sp, string audience) =>
        Jwt(sp).TokenValidationParameters.ValidAudiences?.Contains(audience, StringComparer.Ordinal) == true ? audience : null;

    /// <summary>The alias the composed generation pointer reads, from its startup check.</summary>
    private static string? PointerAlias(IServiceProvider sp) =>
        sp.GetRequiredService<CompositionReport>().Checks
            .Where(c => c.Name == "generation-pointer")
            .Select(c => PointerAliasDetail().Match(c.Detail))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .FirstOrDefault();

    [GeneratedRegex(@"over the alias '([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex PointerAliasDetail();

    [GeneratedRegex(@"name:\s*'(SmartDocs__(?:Registry|Generations)__(?:Directory|Alias))'\s*value:\s*'([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex StateSetting();

    [GeneratedRegex(@"SmartDocs\.Reindex\S*\s+[^\n]*--state\s+(?<state>\S+)[^\n]*--alias\s+(?<alias>[^\s""']+)", RegexOptions.CultureInvariant)]
    private static partial Regex ReindexJobRun();

    [GeneratedRegex(@"name:\s*'SmartDocs__Composition'\s*value:\s*'([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex CompositionSetting();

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
        using var host = new ApiTestHost("Production", AppServiceSettings(backend), headerAuth: false);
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

        // The reader store is named after the alias, the logical index the reindex job publishes.
        var store = services.GetRequiredService<IVectorStore>();
        Assert.Equal(ReindexAlias, store.CollectionName);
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

        using var host = new ApiTestHost("Production", settings, headerAuth: false);
        var ex = Record.Exception(() => host.Services.GetRequiredService<IVectorStore>());

        Assert.NotNull(ex);
        Assert.Contains(key, AllMessages(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void Appservice_bicep_accepts_the_app_id_uri_and_the_client_id_as_audiences()
    {
        var bicep = ReadDeployFile("modules", "appService.bicep");

        Assert.Matches(@"param apiClientId string", bicep);
        Assert.Matches(@"name:\s*'SmartDocs__Authentication__ValidAudiences__0'\s*value:\s*apiAudience", bicep);
        Assert.Matches(@"name:\s*'SmartDocs__Authentication__ValidAudiences__1'\s*value:\s*apiClientId", bicep);
        Assert.Matches(@"param apiAudience string = 'api://smartdocs-api-\$\{environment\}'", bicep);
        Assert.Matches(@"apiClientId:\s*apiClientId", ReadDeployFile("main.bicep"));
    }

    [Theory]
    [InlineData("staging")]
    [InlineData("prod")]
    public void The_parameter_file_takes_the_api_client_id_from_the_pipeline(string environment)
    {
        // An empty apiClientId rejects every Entra token: v2.0 tokens carry the client id as
        // aud, and the issuer of the v2.0 authority refuses v1.0 tokens. The parameter file
        // reads it from the pipeline with no default, so a missing variable fails the deployment.
        var parameters = ReadDeployFile("parameters", $"{environment}.bicepparam");

        Assert.Matches(
            @"(?m)^param apiClientId = readEnvironmentVariable\('" + ApiClientIdVariable + @"'\)\s*$",
            parameters);
    }

    [Theory]
    [InlineData("deploy-staging")]
    [InlineData("deploy-prod")]
    public void The_provision_step_passes_a_non_empty_api_client_id(string job)
    {
        var step = WorkflowStep(job, "Provision infrastructure (Bicep)");

        Assert.Matches(ApiClientIdVariable + @":\s*\$\{\{\s*vars\." + ApiClientIdVariable + @"\s*\}\}", step);
        Assert.Contains("test -n \"$" + ApiClientIdVariable + "\"", step, StringComparison.Ordinal);
    }

    /// <summary>The body of one job of <c>deploy-prod.yml</c>.</summary>
    private static string WorkflowJob(string job)
    {
        var workflow = File.ReadAllText(FindRepoFile(Path.Combine(".github", "workflows", "deploy-prod.yml"))).ReplaceLineEndings("\n");
        var start = workflow.IndexOf($"\n  {job}:", StringComparison.Ordinal);
        Assert.True(start >= 0, $"deploy-prod.yml has no '{job}' job.");
        var next = workflow.IndexOf("\n  deploy-", start + 1, StringComparison.Ordinal);
        return next < 0 ? workflow[start..] : workflow[start..next];
    }

    /// <summary>One named step of a job of <c>deploy-prod.yml</c>, up to the next step.</summary>
    private static string WorkflowStep(string job, string name)
    {
        var body = WorkflowJob(job);
        var start = body.IndexOf($"- name: {name}", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The '{job}' job has no '{name}' step.");
        var next = body.IndexOf("\n      - name:", start + 1, StringComparison.Ordinal);
        return next < 0 ? body[start..] : body[start..next];
    }

    private static Dictionary<string, string> BicepStateSettings() =>
        StateSetting().Matches(ReadDeployFile("modules", "appService.bicep"))
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);

    [Fact]
    public void Appservice_bicep_reads_the_alias_the_reindex_tool_publishes_by_default()
    {
        // The tool's --alias default lives on ReindexHostOptions (SmartDocs.Operations).
        Assert.Equal(ReindexAlias, new ReindexHostOptions().Alias);
        Assert.Equal(ReindexAlias, BicepStateSettings()["SmartDocs__Generations__Alias"]);
    }

    [Theory]
    [InlineData("deploy-staging")]
    [InlineData("deploy-prod")]
    public void The_deployment_runs_the_reindex_job_over_the_state_root_the_api_reads(string job)
    {
        var body = WorkflowJob(job);

        var run = ReindexJobRun().Match(body);
        Assert.True(run.Success, $"The '{job}' job does not run SmartDocs.Reindex with --state and --alias.");
        var state = run.Groups["state"].Value;
        Assert.Equal("/home/smartdocs", state);

        // The agreed layout: {state}/registry and {state}/generations, read by the API.
        var settings = BicepStateSettings();
        Assert.Equal($"{state}/registry", settings["SmartDocs__Registry__Directory"]);
        Assert.Equal($"{state}/generations", settings["SmartDocs__Generations__Directory"]);
        Assert.Equal(settings["SmartDocs__Generations__Alias"], run.Groups["alias"].Value);

        // The tool writes exactly those folders under the same --state root.
        var layout = new ReindexStateLayout(state);
        Assert.Equal(settings["SmartDocs__Registry__Directory"], layout.Registry.Replace('\\', '/'));
        Assert.Equal(settings["SmartDocs__Generations__Directory"], layout.Generations.Replace('\\', '/'));
    }

    [Theory]
    [InlineData("deploy-staging")]
    [InlineData("deploy-prod")]
    public void The_reindex_job_moves_the_azure_search_alias_the_api_reads(string job)
    {
        // AzureReference reads the azure-search-alias pointer. Without --azure-search the tool
        // would move a file pointer no AzureReference instance reads.
        using (var host = new ApiTestHost("Production", AppServiceSettings(AzureSearchBackend), headerAuth: false))
        {
            var pointer = Assert.Single(host.Services.GetRequiredService<CompositionReport>().Checks, c => c.Name == "generation-pointer");
            Assert.StartsWith("'azure-search-alias' over the alias", pointer.Detail, StringComparison.Ordinal);
        }

        var step = WorkflowStep(job, "Run the reindex job on the shared /home mount");
        var line = Assert.Single(step.Split('\n'), l => ReindexJobRun().IsMatch(l));
        Assert.Matches(@"--azure-search\s+""?\$\{?SEARCH_ENDPOINT\}?", line);
        Assert.Contains("properties.outputs.searchEndpoint.value", step, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("deploy-staging")]
    [InlineData("deploy-prod")]
    public void The_reindex_job_fails_the_deployment_on_a_non_zero_exit_code(string job)
    {
        // Kudu's /api/command answers 200 with the command's ExitCode in the body.
        var step = WorkflowStep(job, "Run the reindex job on the shared /home mount");

        Assert.Contains("set -euo pipefail", step, StringComparison.Ordinal);
        Assert.Matches(@"jq -r '\.ExitCode'", step);
        Assert.Matches(@"\[ ""\$exit_code"" = ""0"" \] \|\| exit 1", step);
    }

    [Fact]
    public void Appservice_bicep_runs_the_AzureReference_composition()
    {
        var match = CompositionSetting().Match(ReadDeployFile("modules", "appService.bicep"));

        Assert.True(match.Success, "appService.bicep does not write SmartDocs__Composition.");
        Assert.Equal(nameof(SmartDocsComposition.AzureReference), match.Groups[1].Value);
    }

    [Fact]
    public void The_bicep_settings_compose_a_valid_AzureReference()
    {
        using var host = new ApiTestHost("Production", AppServiceSettings(AzureSearchBackend), headerAuth: false);

        var report = host.Services.GetRequiredService<CompositionReport>();

        Assert.Equal(SmartDocsComposition.AzureReference, report.Composition);
        Assert.True(report.IsValid, string.Join("; ", report.Checks.Where(c => !c.Passed).Select(c => c.Detail)));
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
