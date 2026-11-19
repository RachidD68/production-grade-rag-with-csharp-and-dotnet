using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// End-to-end tests of POST /api/ask and /api/ask/stream over the composed API:
/// the demo corpus, the reported strategy, reranking, the response cache,
/// budget enforcement and citation grounding. Offline: the chat client and the
/// embedding generator are test doubles (<see cref="ApiTestHost"/>).
/// </summary>
public sealed class AskEndpointCompositionTests
{
    private const string Question = "How many weeks of parental leave do new parents get?";

    private static async Task<JsonElement> AskAsync(HttpClient client, string? clearance = null, string question = Question)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/ask", UriKind.Relative))
        {
            Content = JsonContent.Create(new { question }),
        };
        if (clearance is not null)
        {
            request.Headers.Add(HeaderAuthHandler.ClearanceHeader, clearance);
        }

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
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
        var store = host.Services.GetRequiredService<IVectorStore>();
        var embeddings = host.Services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
        var query = await embeddings.GenerateAsync(["parental leave"]);

        var all = await store.SearchAsync(query[0].Vector, topK: 50);

        Assert.Equal(5, all.Count);
        Assert.Equal(all.Count, all.Select(r => r.Chunk.DocumentId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(all, r =>
        {
            Assert.Equal(0, r.Chunk.StartCharOffset);
            Assert.Equal(r.Chunk.Text.Length, r.Chunk.EndCharOffset);
            Assert.Equal(r.Chunk.DocumentId, r.Chunk.Metadata.Id);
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
        Assert.Contains("citations", events);
        Assert.True(events.IndexOf("citations") < events.IndexOf("done"), string.Join(",", events));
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
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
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

        // An anonymous caller has no partition: the cache is bypassed every time.
        await AskAsync(client);
        await AskAsync(client);
        Assert.Equal(4, host.Chat.Calls);
    }

    [Fact]
    public async Task Retrieval_is_prefiltered_by_the_callers_clearance()
    {
        using var host = new ApiTestHost();
        using var client = host.CreateClient();

        // The demo corpus is all "Internal": a Public caller may see none of it.
        var publicCaller = await AskAsync(client, clearance: "Public");
        var internalCaller = await AskAsync(client, clearance: "Internal");

        Assert.Equal(0, publicCaller.GetProperty("sources").GetArrayLength());
        Assert.True(internalCaller.GetProperty("sources").GetArrayLength() > 0);
    }

    [Fact]
    public async Task Retrieval_cache_is_composed_and_reported()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["SmartDocs:Cache:Retrieval:Enabled"] = "true",
        });
        using var client = host.CreateClient();

        var body = await AskAsync(client, clearance: "Internal");

        Assert.Equal("cached(dense)", body.GetProperty("strategy").GetString());
    }

    [Fact]
    public async Task Budget_enforcement_runs_with_a_configured_price_table()
    {
        using var host = new ApiTestHost(settings: new Dictionary<string, string?>
        {
            ["Features:budget.enforcement.enabled"] = "true",
            ["SmartDocs:Pricing:Version"] = "test-prices",
            ["SmartDocs:Pricing:Deployments:llama3.2:InputPerMillionTokens"] = "1",
            ["SmartDocs:Pricing:Deployments:llama3.2:OutputPerMillionTokens"] = "2",
            ["SmartDocs:Pricing:Deployments:llama3.2:PriceDate"] = "2026-11-01",
            ["SmartDocs:Pricing:Deployments:llama3.2:Source"] = "test fixture",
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
