using System.Text.Json;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking;

namespace SmartDocs.UnitTests.Reranking;

/// <summary>
/// Wire-level tests for <see cref="CohereReranker"/> over a capturing handler:
/// no network, no API key. They pin the default model id and show that the
/// model and the per-document token budget come from <see cref="CohereRerankerOptions"/>.
/// </summary>
public sealed class CohereRerankerTests
{
    private static RetrievalResult[] Candidates()
    {
        static DocumentChunk Chunk(string id)
        {
            var meta = new DocumentMetadata(id, "x", "x", "x", "Public", "Policy",
                2026, "x", new DateOnly(2026, 1, 1), "x");
            return new DocumentChunk(id + "#0", id, 0, "text " + id, 0, 6, meta);
        }

        return [new(Chunk("a"), 0.8), new(Chunk("b"), 0.7)];
    }

    [Fact]
    public async Task Default_model_stays_rerank_v3_5_and_max_tokens_is_omitted()
    {
        var handler = new RerankingRegistrationTests.CapturingHandler();
        using var http = new HttpClient(handler);
        var reranker = new CohereReranker(http, "test-key-not-a-secret");

        var results = await reranker.RerankAsync("q", Candidates(), topK: 2);

        Assert.Equal(CohereRerankerOptions.DefaultModel, "rerank-v3.5");
        Assert.Equal("cohere-rerank-v3.5", reranker.Implementation);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal("rerank-v3.5", body.RootElement.GetProperty("model").GetString());
        Assert.False(body.RootElement.TryGetProperty("max_tokens_per_doc", out _));
        Assert.Equal("b", results[0].Chunk.DocumentId);
    }

    [Fact]
    public async Task Options_supply_the_model_id_and_the_per_document_token_budget()
    {
        var handler = new RerankingRegistrationTests.CapturingHandler();
        using var http = new HttpClient(handler);
        var options = new CohereRerankerOptions { Model = "my-pinned-model", MaxTokensPerDoc = 1024 };
        var reranker = new CohereReranker(http, "test-key-not-a-secret", options);

        await reranker.RerankAsync("q", Candidates(), topK: 2);

        Assert.Equal("cohere-my-pinned-model", reranker.Implementation);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal("my-pinned-model", body.RootElement.GetProperty("model").GetString());
        Assert.Equal(1024, body.RootElement.GetProperty("max_tokens_per_doc").GetInt32());
    }
}
