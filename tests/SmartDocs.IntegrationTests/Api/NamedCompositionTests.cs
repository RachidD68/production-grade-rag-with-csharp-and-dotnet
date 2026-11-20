using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartDocs.Api.Composition;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Reranking;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// The three named compositions of SmartDocs.Api (Ch29): each starts with a complete
/// configuration and reports its checks and revocation SLA on <c>/health/composition</c>;
/// each missing requirement fails startup with a message naming it; OfflineDemo never runs
/// in Production; LocalReference refuses an anonymous <c>/api/ask</c>; and a retriever or
/// store registered around the composition is refused.
/// </summary>
public sealed class NamedCompositionTests : IDisposable
{
    private const string Question = "How many weeks of parental leave do new parents get?";

    private readonly CompositionFixture _files = new();

    public void Dispose() => _files.Dispose();

    private static string AllMessages(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }
        return string.Join(" | ", messages);
    }

    private static Exception StartupFailure(ApiTestHost host)
    {
        var ex = Record.Exception(() =>
        {
            using var client = host.CreateClient();
        });
        Assert.NotNull(ex);
        return ex;
    }

    private static async Task<JsonElement> CompositionReportAsync(ApiTestHost host)
    {
        using var client = host.CreateClient();
        using var response = await client.GetAsync(new Uri("/health/composition", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static HttpRequestMessage Ask(string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/ask", UriKind.Relative))
        {
            Content = JsonContent.Create(new { question = Question }),
        };
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        return request;
    }

    [Fact]
    public async Task OfflineDemo_is_the_development_default_and_reports_its_checks_and_sla()
    {
        using var host = new ApiTestHost();

        var report = await CompositionReportAsync(host);

        Assert.Equal("OfflineDemo", report.GetProperty("composition").GetString());
        Assert.True(report.GetProperty("isValid").GetBoolean());
        Assert.Equal("<= 30 s (entitlement cache TTL)", report.GetProperty("revocationSla").GetString());
        var checks = report.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Contains("entitlement-source", checks);
        Assert.Contains("vector-store", checks);
        Assert.Contains("retriever", checks);
    }

    [Fact]
    public async Task LocalReference_starts_with_a_complete_configuration()
    {
        using var host = new ApiTestHost("Staging", _files.Local(), headerAuth: false);

        var report = await CompositionReportAsync(host);

        Assert.Equal("LocalReference", report.GetProperty("composition").GetString());
        Assert.True(report.GetProperty("isValid").GetBoolean());
        Assert.Equal("<= 2 s file reload + 30 s entitlement cache TTL", report.GetProperty("revocationSla").GetString());
    }

    [Fact]
    public async Task AzureReference_starts_with_a_complete_configuration()
    {
        using var host = new ApiTestHost("Production", _files.Azure(), headerAuth: false);

        var report = await CompositionReportAsync(host);

        Assert.Equal("AzureReference", report.GetProperty("composition").GetString());
        Assert.True(report.GetProperty("isValid").GetBoolean());
        // The guard caches entitlements by subject, not by token: a fresh token with fewer
        // claims is honored only after the TTL, so the TTL adds to the token lifetime.
        Assert.Equal(
            "token lifetime + 30 s entitlement cache TTL (claims entitlement source: no server-side revocation)",
            report.GetProperty("revocationSla").GetString());
    }

    [Fact]
    public async Task The_entitlement_cache_ttl_is_configurable_and_is_the_stated_sla()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["SmartDocs:Authorization:EntitlementCacheTtl"] = "00:00:05",
        });

        var report = await CompositionReportAsync(host);

        Assert.Equal("<= 5 s (entitlement cache TTL)", report.GetProperty("revocationSla").GetString());
    }

    [Theory]
    [InlineData("SmartDocs:Registry:Directory")]
    [InlineData("SmartDocs:Generations:Directory")]
    [InlineData("SmartDocs:Authorization:EntitlementsFile")]
    [InlineData("SmartDocs:Authentication:Audience")]
    [InlineData("SmartDocs:Authentication:Issuer")]
    [InlineData("SmartDocs:Retrieval:Qdrant:Host")]
    public void Each_missing_LocalReference_requirement_fails_with_a_message_naming_it(string key)
    {
        var settings = _files.Local();
        settings.Remove(key);
        using var host = new ApiTestHost("Staging", settings, headerAuth: false);

        var ex = StartupFailure(host);

        Assert.IsType<CompositionValidationException>(ex);
        Assert.Contains(key, AllMessages(ex), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SmartDocs:Cache:Redis:Host")]
    [InlineData("SmartDocs:Authentication:Authority")]
    [InlineData("SmartDocs:Registry:Directory")]
    [InlineData("SmartDocs:Retrieval:AzureSearch:IndexName")]
    public void Each_missing_AzureReference_requirement_fails_with_a_message_naming_it(string key)
    {
        var settings = _files.Azure();
        settings.Remove(key);
        using var host = new ApiTestHost("Production", settings, headerAuth: false);

        var ex = StartupFailure(host);

        Assert.Contains(key, AllMessages(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void One_failed_start_names_every_failed_check()
    {
        var settings = _files.Local();
        settings.Remove("SmartDocs:Registry:Directory");
        settings["SmartDocs:Llm:Provider"] = "AzureOpenAI";
        settings["SmartDocs:Authorization:EntitlementSource"] = "claims";
        using var host = new ApiTestHost("Staging", settings, headerAuth: false);

        var ex = Assert.IsType<CompositionValidationException>(StartupFailure(host));

        var failed = ex.Report.Checks.Where(c => !c.Passed).Select(c => c.Name).ToList();
        Assert.Equal(["llm-provider", "document-registry", "entitlement-source", "ownership-index"], failed);
        Assert.All(failed, name => Assert.Contains(name, ex.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void OfflineDemo_is_refused_in_production()
    {
        using var host = new ApiTestHost("Production", new Dictionary<string, string?>
        {
            ["SmartDocs:Composition"] = "OfflineDemo",
        });

        var ex = Assert.IsType<CompositionValidationException>(StartupFailure(host));

        Assert.Contains("refused in the 'Production' environment", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalReference_is_refused_in_production()
    {
        using var host = new ApiTestHost("Production", _files.Local(), headerAuth: false);

        var ex = Assert.IsType<CompositionValidationException>(StartupFailure(host));

        Assert.Contains("environment", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Outside_development_the_composition_must_be_named()
    {
        using var host = new ApiTestHost("Staging");

        Assert.Contains("SmartDocs:Composition", AllMessages(StartupFailure(host)), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_composition_is_refused()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?> { ["SmartDocs:Composition"] = "Cloudy" });

        Assert.Contains("'Cloudy' is not a composition", AllMessages(StartupFailure(host)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_signing_key_is_refused_outside_LocalReference()
    {
        var settings = _files.Azure();
        settings["SmartDocs:Authentication:SigningKey"] = CompositionFixture.SigningKey;
        using var host = new ApiTestHost("Production", settings, headerAuth: false);

        Assert.Contains("SmartDocs:Authentication:SigningKey", AllMessages(StartupFailure(host)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_anonymous_ask_is_401_under_LocalReference()
    {
        using var host = new ApiTestHost("Staging", _files.Local(), headerAuth: false);
        using var client = host.CreateClient();

        using var response = await client.SendAsync(Ask());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, host.Chat.Calls);
    }

    [Fact]
    public async Task A_token_caller_is_answered_from_the_generation_the_reindex_job_published()
    {
        var generation = await _files.PublishDemoCorpusAsync();
        using var host = new ApiTestHost("Staging", _files.Local(), _files.UsePublishedStore, headerAuth: false);
        using var client = host.CreateClient();

        using var response = await client.SendAsync(Ask(CompositionFixture.Token(CompositionFixture.Tenant, CompositionFixture.Alice)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("sources").GetArrayLength() > 0);
        Assert.Equal(generation.Id, body.RootElement.GetProperty("indexGeneration").GetString());
        var citation = Assert.Single(body.RootElement.GetProperty("citations").EnumerateArray());
        Assert.Equal(CompositionFixture.Tenant, citation.GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task A_token_whose_aud_is_the_client_id_is_accepted_when_it_is_a_valid_audience()
    {
        // Entra ID v2.0 access tokens carry the client id (a GUID) as 'aud', not the App ID URI.
        await _files.PublishDemoCorpusAsync();
        var settings = _files.Local();
        settings["SmartDocs:Authentication:ValidAudiences:0"] = CompositionFixture.ClientId;
        using var host = new ApiTestHost("Staging", settings, _files.UsePublishedStore, headerAuth: false);
        using var client = host.CreateClient();

        using var byClientId = await client.SendAsync(
            Ask(CompositionFixture.Token(CompositionFixture.Tenant, CompositionFixture.Alice, CompositionFixture.ClientId)));
        using var byUri = await client.SendAsync(Ask(CompositionFixture.Token(CompositionFixture.Tenant, CompositionFixture.Alice)));
        using var other = await client.SendAsync(
            Ask(CompositionFixture.Token(CompositionFixture.Tenant, CompositionFixture.Alice, "api://someone-else")));

        Assert.Equal(HttpStatusCode.OK, byClientId.StatusCode);
        Assert.Equal(HttpStatusCode.OK, byUri.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
    }

    [Fact]
    public async Task A_token_for_a_subject_the_entitlement_file_does_not_know_is_403()
    {
        await _files.PublishDemoCorpusAsync();
        using var host = new ApiTestHost("Staging", _files.Local(), _files.UsePublishedStore, headerAuth: false);
        using var client = host.CreateClient();

        using var response = await client.SendAsync(Ask(CompositionFixture.Token("fabrikam", CompositionFixture.Alice)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, host.Chat.Calls);
    }

    [Fact]
    public void An_unwrapped_hybrid_retriever_is_refused()
    {
        using var host = new ApiTestHost(configureServices: services =>
            services.AddSingleton<IRetriever>(new OwnIndexRetriever()));

        var ex = Assert.IsType<CompositionValidationException>(StartupFailure(host));

        Assert.Contains("OwnIndexRetriever", ex.Message, StringComparison.Ordinal);
        Assert.Contains("AddSmartDocsAuthorizingRetriever", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_reranking_middleware_around_an_unwrapped_retriever_is_refused()
    {
        using var host = new ApiTestHost(configureServices: services =>
            services.AddSingleton<IRetriever>(new RerankingMiddleware(new OwnIndexRetriever(), new NoOpReranker())));

        var ex = Assert.IsType<CompositionValidationException>(StartupFailure(host));

        Assert.Contains("OwnIndexRetriever", ex.Message, StringComparison.Ordinal);
        Assert.Contains("RerankingMiddleware", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_hosted_reranker_that_skips_the_disclosure_guard_is_refused()
    {
        // Built by hand without the guard: the LLM judge would see every candidate's text.
        using var host = new ApiTestHost(configureServices: services =>
            services.AddScoped<IRetriever>(sp => new RerankingMiddleware(
                sp.GetRequiredService<DenseRetriever>(), new LlmRerank(sp.GetRequiredService<IChatClient>()))));

        var ex = Assert.IsType<CompositionValidationException>(StartupFailure(host));

        Assert.Contains("reranker", ex.Message, StringComparison.Ordinal);
        Assert.Contains("IDisclosureGuard", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_composed_hosted_reranker_crosses_the_disclosure_guard()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?> { ["SmartDocs:Reranking:Mode"] = "llm" });

        var report = await CompositionReportAsync(host);

        Assert.True(report.GetProperty("isValid").GetBoolean());
        var reranker = Assert.Single(report.GetProperty("checks").EnumerateArray(), c => c.GetProperty("name").GetString() == "reranker");
        Assert.True(reranker.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public void A_retrieval_cache_around_an_unwrapped_retriever_is_refused()
    {
        using var host = new ApiTestHost(configureServices: services =>
            services.AddSingleton<IRetriever>(new RetrievalCache(
                new OwnIndexRetriever(),
                new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
                new NoPartitionScope())));

        var ex = Assert.IsType<CompositionValidationException>(StartupFailure(host));

        Assert.Contains("OwnIndexRetriever", ex.Message, StringComparison.Ordinal);
        Assert.Contains("RetrievalCache", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_vector_store_registered_after_the_composition_is_refused()
    {
        using var host = new ApiTestHost(configureServices: services =>
            services.AddSingleton<IVectorStore>(new InMemoryVectorStore("unguarded")));

        var ex = Assert.IsType<CompositionValidationException>(StartupFailure(host));

        Assert.Contains("vector-store", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>A cache scope without a partition (the cache bypasses).</summary>
    private sealed class NoPartitionScope : ICacheScope
    {
        public string? PartitionKey => null;

        public RetrievalContext? Context => null;

        public bool Permits(DocumentMetadata metadata) => false;
    }

    /// <summary>A retriever over an index of its own (a native hybrid, a graph), registered unwrapped.</summary>
    private sealed class OwnIndexRetriever : IRetriever
    {
        public string Strategy => "native-hybrid";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([]);
    }
}
