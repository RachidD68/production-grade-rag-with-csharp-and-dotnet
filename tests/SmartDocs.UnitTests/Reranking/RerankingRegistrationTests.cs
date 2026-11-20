using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking;
using SmartDocs.Reranking.Authorization;
using SmartDocs.Reranking.DependencyInjection;

namespace SmartDocs.UnitTests.Reranking;

/// <summary>
/// DI contract of <c>AddSmartDocsReranking()</c>:
/// the retriever is reranked once however many times the extension is called,
/// and the Cohere model id comes from <see cref="CohereRerankerOptions"/>.
/// </summary>
public sealed class RerankingRegistrationTests
{
    [Fact]
    public async Task Calling_AddSmartDocsReranking_twice_still_reranks_once_per_retrieval()
    {
        var recorder = new CountingReranker();
        var services = new ServiceCollection();
        services.AddOptions<SmartDocsOptions>();
        services.AddSingleton<IRetriever>(new ConstantRetriever(10));
        services.AddSmartDocsReranking();
        services.AddSmartDocsReranking();
        services.AddSingleton<IReranker>(recorder);
        await using var sp = services.BuildServiceProvider();

        var retriever = sp.GetRequiredService<IRetriever>();
        await retriever.RetrieveAsync("query", topK: 3);

        Assert.Equal(1, recorder.Calls);
        Assert.Equal("stub+rerank(counting)", retriever.Strategy);
    }

    [Fact]
    public async Task An_external_reranker_without_a_disclosure_guard_is_refused()
    {
        var services = new ServiceCollection();
        services.AddOptions<SmartDocsOptions>();
        services.AddSingleton<IRetriever>(new ConstantRetriever(10));
        services.AddSmartDocsReranking();
        services.AddSingleton<IReranker>(new HostedReranker());
        await using var sp = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IRetriever>());

        Assert.Contains(nameof(IDisclosureGuard), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_external_reranker_with_a_disclosure_guard_is_wrapped()
    {
        var services = new ServiceCollection();
        services.AddOptions<SmartDocsOptions>();
        services.AddSingleton<IRetriever>(new ConstantRetriever(10));
        services.AddSingleton<IDisclosureGuard>(new PermitAllGuard());
        services.AddSingleton<IRetrievalContextAccessor>(new AmbientRetrievalContextAccessor());
        services.AddSmartDocsReranking();
        services.AddSingleton<IReranker>(new HostedReranker());
        await using var sp = services.BuildServiceProvider();

        var retriever = Assert.IsType<RerankingMiddleware>(sp.GetRequiredService<IRetriever>());

        Assert.IsType<AuthorizingReranker>(retriever.Reranker);
    }

    [Fact]
    public async Task Cohere_mode_sends_the_model_configured_in_CohereRerankerOptions()
    {
        const string ApiKeyVariable = "COHERE_API_KEY";
        var previousKey = Environment.GetEnvironmentVariable(ApiKeyVariable);
        if (string.IsNullOrWhiteSpace(previousKey))
        {
            Environment.SetEnvironmentVariable(ApiKeyVariable, "test-key-not-a-secret");
        }

        try
        {
            var handler = new CapturingHandler();
            var services = new ServiceCollection();
            services.AddOptions<SmartDocsOptions>().Configure(o => o.Reranking.Mode = "cohere");
            services.Configure<CohereRerankerOptions>(o => o.Model = "rerank-v3.5-configured");
            services.AddHttpClient("cohere").ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddSingleton<IRetriever>(new ConstantRetriever(3));
            // Cohere is a hosted reranker: the candidates cross the disclosure guard first.
            services.AddSingleton<IDisclosureGuard>(new PermitAllGuard());
            services.AddSingleton<IRetrievalContextAccessor>(new AmbientRetrievalContextAccessor());
            services.AddSmartDocsReranking();
            await using var sp = services.BuildServiceProvider();

            var reranker = sp.GetRequiredService<IReranker>();
            using (AmbientRetrievalContextAccessor.Begin(new RetrievalContext
            {
                TenantId = "tenant-a",
                SubjectId = "alice",
                Security = new SecurityContext("Internal"),
                AclPolicyVersion = "v1",
                IndexGeneration = "g-1",
                PhysicalIndexName = "smartdocs__g-1",
                RequestId = "req-1",
            }))
            {
                await sp.GetRequiredService<IRetriever>().RetrieveAsync("query", topK: 2);
            }

            Assert.Equal("cohere-rerank-v3.5-configured", reranker.Implementation);
            using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
            Assert.Equal("rerank-v3.5-configured", body.RootElement.GetProperty("model").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ApiKeyVariable, previousKey);
        }
    }

    private static DocumentChunk Chunk(string id)
    {
        var meta = new DocumentMetadata(id, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk(id + "#0", id, 0, "text " + id, 0, 6, meta);
    }

    private sealed class ConstantRetriever(int count) : IRetriever
    {
        public string Strategy => "stub";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RetrievalResult>>(
                [.. Enumerable.Range(0, Math.Min(count, topK)).Select(i => new RetrievalResult(Chunk($"d{i}"), 1.0 / (i + 1)))]);
    }

    /// <summary>A reranker whose candidates leave the process.</summary>
    private sealed class HostedReranker : IExternalReranker
    {
        public string Implementation => "hosted";

        public Task<IReadOnlyList<RetrievalResult>> RerankAsync(
            string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([.. candidates.Take(topK)]);
    }

    /// <summary>Permits every candidate (the boundary itself is tested in RerankerBoundaryTests).</summary>
    private sealed class PermitAllGuard : IDisclosureGuard
    {
        public ValueTask<DisclosureResult> AuthorizeAsync(
            DisclosureBoundary boundary,
            RetrievalContext context,
            IReadOnlyList<RetrievalResult> candidates,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new DisclosureResult(candidates, [], context, EntitlementsChanged: false));
    }

    private sealed class CountingReranker : IReranker
    {
        public int Calls { get; private set; }

        public string Implementation => "counting";

        public Task<IReadOnlyList<RetrievalResult>> RerankAsync(
            string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<RetrievalResult>>([.. candidates.Take(topK)]);
        }
    }

    /// <summary>Records each request body and answers with a fixed two-result rerank response.</summary>
    internal sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly List<string> _bodies = [];

        public IReadOnlyList<string> Bodies => _bodies;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"results":[{"index":1,"relevance_score":0.9},{"index":0,"relevance_score":0.4}]}""",
                    System.Text.Encoding.UTF8,
                    "application/json"),
            };
        }
    }
}
