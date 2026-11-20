using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Security.Authorization;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// End-to-end tests of POST /api/ask and /api/ask/stream over the OfflineDemo
/// composition: the demo corpus, the reported strategy, reranking, the response cache,
/// budget enforcement and citation grounding. Offline: the chat client and the
/// embedding generator are test doubles (<see cref="ApiTestHost"/>). The caller-scoped
/// cases swap the fixed demo principal for <see cref="ClaimsRetrievalScopeFactory"/> over
/// the composition's in-memory entitlement source, so each test caller is a subject with
/// its own clearance.
/// </summary>
public sealed class AskEndpointCompositionTests
{
    private const string Question = "How many weeks of parental leave do new parents get?";

    private static readonly string[] Clearances = ["Public", "Internal", "Confidential"];

    /// <summary>
    /// OfflineDemo with one subject per clearance (<c>user-{clearance}</c> in
    /// <c>contoso-demo</c>) and the claims scope factory, so <see cref="HeaderAuthHandler"/>
    /// callers are scoped by their own entitlements.
    /// </summary>
    private static ApiTestHost CallerScopedHost(Dictionary<string, string?>? settings = null) =>
        new(settings: settings, configureServices: services =>
            services.AddSingleton<IRetrievalScopeFactory>(sp =>
            {
                var entitlements = sp.GetRequiredService<InMemoryEntitlementSource>();
                foreach (var clearance in Clearances)
                {
                    entitlements.Set(HeaderAuthHandler.DefaultTenant, HeaderAuthHandler.SubjectFor(clearance),
                        new Entitlements(new SecurityContext(clearance), ImmutableHashSet<string>.Empty));
                }
                return new ClaimsRetrievalScopeFactory(
                    entitlements, sp.GetRequiredService<IActiveGenerationPointer>(), new ClaimsRetrievalContextOptions());
            }));

    private static async Task<JsonElement> AskAsync(HttpClient client, string? clearance = null, string question = Question)
    {
        using var response = await SendAskAsync(client, clearance, question);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task<HttpResponseMessage> SendAskAsync(HttpClient client, string? clearance = null, string question = Question)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/ask", UriKind.Relative))
        {
            Content = JsonContent.Create(new { question }),
        };
        if (clearance is not null)
        {
            request.Headers.Add(HeaderAuthHandler.ClearanceHeader, clearance);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Strategy_reports_the_retriever_that_ran_even_when_the_graph_flag_is_on()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["Features:graph-retrieval.enabled"] = "true",
        });
        using var client = host.CreateClient();

        var body = await AskAsync(client);

        // No graph retriever is composed, so the label must not claim one.
        Assert.Equal("dense", body.GetProperty("strategy").GetString());
    }

    [Fact]
    public async Task Demo_corpus_has_one_document_per_snippet_with_exact_offsets()
    {
        using var host = new ApiTestHost();
        using var client = host.CreateClient();   // starts the host: OfflineDemo seeds its generation
        var store = host.Services.GetRequiredService<IVectorStore>();
        var embeddings = host.Services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
        var query = await embeddings.GenerateAsync(["parental leave"]);

        // The reader store answers only inside a retrieval scope (here: the demo principal).
        await using var scope = await host.Services.GetRequiredService<IRetrievalScopeFactory>().BeginAsync(null, "demo-corpus-test");
        var all = await store.SearchAsync(query[0].Vector, topK: 50);

        Assert.Equal(5, all.Count);
        Assert.Equal(all.Count, all.Select(r => r.Chunk.DocumentId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(all, r =>
        {
            Assert.Equal(0, r.Chunk.StartCharOffset);
            Assert.Equal(r.Chunk.Text.Length, r.Chunk.EndCharOffset);
            Assert.Equal(r.Chunk.DocumentId, r.Chunk.Metadata.Id);
            // Published, not just indexed: every row carries its tenant, version and generation.
            Assert.Equal("contoso-demo", r.Chunk.Metadata.TenantId);
            Assert.StartsWith("sha-", r.Chunk.Metadata.DocumentVersion, StringComparison.Ordinal);
            Assert.Equal(scope.Context.IndexGeneration, r.Chunk.Metadata.IndexGeneration);
        });

        // Same fact as tools/eval-runner/EvalCorpus.cs (hr-parental): sixteen weeks.
        var parental = Assert.Single(all, r => r.Chunk.Text.Contains("Parental leave", StringComparison.Ordinal));
        Assert.Contains("16 weeks", parental.Chunk.Text, StringComparison.Ordinal);
        Assert.Equal("hr-parental", parental.Chunk.DocumentId);
    }

    [Fact]
    public async Task Ask_returns_sources_in_context_and_parsed_citations_separately()
    {
        using var host = new ApiTestHost();
        using var client = host.CreateClient();

        var body = await AskAsync(client);

        var sources = body.GetProperty("sources");
        Assert.True(sources.GetArrayLength() > 0);
        var documentIds = sources.EnumerateArray().Select(s => s.GetProperty("documentId").GetString()).ToList();
        Assert.Equal(documentIds.Count, documentIds.Distinct(StringComparer.Ordinal).Count());

        var citation = Assert.Single(body.GetProperty("citations").EnumerateArray());
        Assert.Equal(1, citation.GetProperty("sourceIndex").GetInt32());
        Assert.Equal(
            sources[0].GetProperty("chunkId").GetString(),
            citation.GetProperty("chunkId").GetString());

        // The answer is stamped with the request and the generation it was retrieved from.
        Assert.False(string.IsNullOrEmpty(body.GetProperty("requestId").GetString()));
        Assert.StartsWith("g-", body.GetProperty("indexGeneration").GetString(), StringComparison.Ordinal);
        Assert.Equal("contoso-demo", citation.GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task Stream_emits_a_citations_event_before_done()
    {
        using var host = new ApiTestHost();
        using var client = host.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/ask/stream", UriKind.Relative))
        {
            Content = JsonContent.Create(new { question = Question }),
        };
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        var events = text.Split('\n')
            .Where(l => l.StartsWith("event:", StringComparison.Ordinal))
            .Select(l => l["event:".Length..].Trim())
            .ToList();
        Assert.Contains("sources", events);
        Assert.Contains("citations", events);
        Assert.True(events.IndexOf("citations") < events.IndexOf("done"), string.Join(",", events));
    }

    [Fact]
    public async Task Stream_citations_and_done_carry_the_request_id_and_the_index_generation()
    {
        using var host = new ApiTestHost();
        using var client = host.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/ask/stream", UriKind.Relative))
        {
            Content = JsonContent.Create(new { question = Question }),
        };
        using var response = await client.SendAsync(request);
        var frames = SseFrames(await response.Content.ReadAsStringAsync());

        // Parity with /api/ask: the same request id and pinned generation as RagResponse.
        using var done = JsonDocument.Parse(Assert.Single(frames, f => f.Event == "done").Data);
        var requestId = done.RootElement.GetProperty("requestId").GetString();
        var generation = done.RootElement.GetProperty("indexGeneration").GetString();
        Assert.False(string.IsNullOrEmpty(requestId));
        Assert.StartsWith("g-", generation, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(done.RootElement.GetProperty("queryId").GetString()));

        using var citations = JsonDocument.Parse(Assert.Single(frames, f => f.Event == "citations").Data);
        Assert.Equal(requestId, citations.RootElement.GetProperty("requestId").GetString());
        Assert.Equal(generation, citations.RootElement.GetProperty("indexGeneration").GetString());
        Assert.Single(citations.RootElement.GetProperty("citations").EnumerateArray());
    }

    /// <summary>Parse an SSE body into (event, data) frames.</summary>
    private static List<(string Event, string Data)> SseFrames(string body)
    {
        var frames = new List<(string, string)>();
        string? ev = null;
        var data = new List<string>();
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                if (ev is not null)
                {
                    frames.Add((ev, string.Join('\n', data)));
                }
                ev = null;
                data.Clear();
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                ev = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data.Add(line["data:".Length..].TrimStart());
            }
        }
        if (ev is not null)
        {
            frames.Add((ev, string.Join('\n', data)));
        }
        return frames;
    }

    [Fact]
    public async Task Configured_reranker_runs_and_is_reported()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["SmartDocs:Reranking:Mode"] = "llm",
        });
        using var client = host.CreateClient();

        var body = await AskAsync(client);

        Assert.Equal("dense+rerank(llm-as-judge)", body.GetProperty("strategy").GetString());
        // Five candidates scored by the LLM judge, plus the generation call.
        Assert.Equal(6, host.Chat.Calls);
    }

    [Fact]
    public async Task Reranking_flag_switches_the_configured_reranker_off_per_request()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["SmartDocs:Reranking:Mode"] = "llm",
            ["Features:reranking.enabled"] = "false",
        });
        using var client = host.CreateClient();

        var body = await AskAsync(client);

        Assert.Equal("dense", body.GetProperty("strategy").GetString());
        Assert.Equal(1, host.Chat.Calls);
    }

    [Fact]
    public async Task Response_cache_never_shares_an_answer_across_clearances()
    {
        using var host = CallerScopedHost(new Dictionary<string, string?>
        {
            ["SmartDocs:Cache:Response:Enabled"] = "true",
            ["SmartDocs:Cache:Response:PromptTemplateVersion"] = "test-v1",
        });
        using var client = host.CreateClient();

        await AskAsync(client, clearance: "Confidential");
        Assert.Equal(1, host.Chat.Calls);

        // Same question, lower clearance: a different partition, so a miss.
        await AskAsync(client, clearance: "Internal");
        Assert.Equal(2, host.Chat.Calls);

        // Same clearance again: served from that caller's partition.
        var repeat = await AskAsync(client, clearance: "Confidential");
        Assert.Equal(2, host.Chat.Calls);
        Assert.StartsWith("cached:", repeat.GetProperty("strategy").GetString(), StringComparison.Ordinal);

        // An anonymous caller has no retrieval context: refused before retrieval or the cache.
        using var anonymous = await SendAskAsync(client);
        Assert.Equal(HttpStatusCode.Forbidden, anonymous.StatusCode);
        Assert.Equal(2, host.Chat.Calls);
    }

    [Fact]
    public async Task Retrieval_is_prefiltered_by_the_callers_clearance()
    {
        using var host = CallerScopedHost();
        using var client = host.CreateClient();

        // The demo corpus is all "Internal": a Public caller may see none of it.
        var publicCaller = await AskAsync(client, clearance: "Public");
        var internalCaller = await AskAsync(client, clearance: "Internal");

        Assert.Equal(0, publicCaller.GetProperty("sources").GetArrayLength());
        Assert.True(internalCaller.GetProperty("sources").GetArrayLength() > 0);
    }

    [Fact]
    public async Task A_caller_of_another_tenant_sees_none_of_the_demo_tenant()
    {
        using var host = CallerScopedHost();
        using var client = host.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/ask", UriKind.Relative))
        {
            Content = JsonContent.Create(new { question = Question }),
        };
        request.Headers.Add(HeaderAuthHandler.ClearanceHeader, "Confidential");
        request.Headers.Add(HeaderAuthHandler.TenantHeader, "fabrikam");
        using var response = await client.SendAsync(request);

        // fabrikam has no entitled subject: no context, so no retrieval at all.
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, host.Chat.Calls);
    }

    [Fact]
    public async Task An_entitled_caller_of_another_tenant_is_answered_with_none_of_the_demo_tenant()
    {
        using var host = new ApiTestHost(configureServices: services =>
            services.AddSingleton<IRetrievalScopeFactory>(sp =>
            {
                // fabrikam has an entitled subject with the highest clearance, and owns nothing.
                var entitlements = sp.GetRequiredService<InMemoryEntitlementSource>();
                entitlements.Set("fabrikam", HeaderAuthHandler.SubjectFor("Confidential"),
                    new Entitlements(new SecurityContext("Confidential"), ImmutableHashSet<string>.Empty));
                return new ClaimsRetrievalScopeFactory(
                    entitlements, sp.GetRequiredService<IActiveGenerationPointer>(), new ClaimsRetrievalContextOptions());
            }));
        using var client = host.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/ask", UriKind.Relative))
        {
            Content = JsonContent.Create(new { question = Question }),
        };
        request.Headers.Add(HeaderAuthHandler.ClearanceHeader, "Confidential");
        request.Headers.Add(HeaderAuthHandler.TenantHeader, "fabrikam");
        using var response = await client.SendAsync(request);

        // A context is begun (200), but every contoso-demo row is denied before the prompt.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, body.RootElement.GetProperty("sources").GetArrayLength());
        // The test double always answers "[Source 1]": with no source it resolves to nothing.
        Assert.All(body.RootElement.GetProperty("citations").EnumerateArray(), c =>
        {
            Assert.Equal("InvalidMarker", c.GetProperty("status").GetString());
            Assert.Equal(string.Empty, c.GetProperty("chunkId").GetString());
        });
        Assert.DoesNotContain(HeaderAuthHandler.DefaultTenant, body.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retrieval_cache_is_composed_and_reported()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["SmartDocs:Cache:Retrieval:Enabled"] = "true",
        });
        using var client = host.CreateClient();

        var body = await AskAsync(client);

        Assert.Equal("cached(dense)", body.GetProperty("strategy").GetString());
    }

    [Fact]
    public async Task Budget_enforcement_runs_with_a_configured_price_table()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["Features:budget.enforcement.enabled"] = "true",
            ["SmartDocs:Pricing:Version"] = "test-prices",
            ["SmartDocs:Pricing:Deployments:offline-extractive:InputPerMillionTokens"] = "1",
            ["SmartDocs:Pricing:Deployments:offline-extractive:OutputPerMillionTokens"] = "2",
            ["SmartDocs:Pricing:Deployments:offline-extractive:PriceDate"] = "2026-11-01",
            ["SmartDocs:Pricing:Deployments:offline-extractive:Source"] = "test fixture",
        });
        using var client = host.CreateClient();

        var body = await AskAsync(client);

        Assert.Equal("dense", body.GetProperty("strategy").GetString());
    }

    [Fact]
    public void Budget_enforcement_without_a_price_table_fails_at_startup()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["Features:budget.enforcement.enabled"] = "true",
        });

        var ex = Record.Exception(() =>
        {
            using var client = host.CreateClient();
        });

        Assert.NotNull(ex);
    }
}
