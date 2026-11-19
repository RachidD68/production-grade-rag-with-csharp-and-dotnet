using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking.Authorization;

namespace SmartDocs.Reranking;

/// <summary>
/// Cohere Rerank API. Sends the query + candidate texts to Cohere's v2 Rerank
/// endpoint and replaces the score with the API's relevance_score. The model id
/// defaults to <c>rerank-v3.5</c> (<see cref="CohereRerankerOptions.DefaultModel"/>,
/// the single multilingual model in the v3.5 line and the book's default) and is
/// configurable through <see cref="CohereRerankerOptions"/>. Requires
/// <c>COHERE_API_KEY</c> in the environment OR an explicit constructor argument.
/// <para>
/// This is a hosted hop: every candidate text leaves the process, so the class is an
/// <see cref="IExternalReranker"/> and <see cref="RerankingMiddleware"/> puts an
/// <see cref="AuthorizingReranker"/> in front of it when a disclosure guard is composed.
/// A caller that uses it directly must authorize the candidates before calling
/// <see cref="RerankAsync"/>. Relevance scores are model-specific and are not
/// comparable across model ids or versions; see <see cref="CohereRerankerOptions"/>.
/// </para>
/// </summary>
public sealed class CohereReranker : IExternalReranker
{
    private static readonly Uri RerankEndpoint = new("https://api.cohere.com/v2/rerank");
    private readonly HttpClient _http;
    private readonly string _model;
    private readonly string _apiKey;
    private readonly int? _maxTokensPerDoc;

    /// <summary>Create the reranker for one model id.</summary>
    /// <param name="http">The HTTP client used to call the Rerank endpoint.</param>
    /// <param name="apiKey">The Cohere API key (bearer token).</param>
    /// <param name="model">The model id; defaults to <see cref="CohereRerankerOptions.DefaultModel"/>.</param>
    public CohereReranker(HttpClient http, string apiKey, string model = CohereRerankerOptions.DefaultModel)
        : this(http, apiKey, new CohereRerankerOptions { Model = model })
    {
    }

    /// <summary>Create the reranker from <see cref="CohereRerankerOptions"/> (model id, token budget).</summary>
    /// <param name="http">The HTTP client used to call the Rerank endpoint.</param>
    /// <param name="apiKey">The Cohere API key (bearer token).</param>
    /// <param name="options">The model id and the optional per-document token budget.</param>
    public CohereReranker(HttpClient http, string apiKey, CohereRerankerOptions options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Model, nameof(options));
        if (options.MaxTokensPerDoc is { } budget)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget, nameof(options));
        }
        _http = http;
        _apiKey = apiKey;
        _model = options.Model;
        _maxTokensPerDoc = options.MaxTokensPerDoc;
    }

    /// <summary>
    /// <c>cohere-</c> followed by the model id, so telemetry and evaluation reports
    /// keep scores from different models apart.
    /// </summary>
    public string Implementation => $"cohere-{_model}";

    public async Task<IReadOnlyList<RetrievalResult>> RerankAsync(
        string query,
        IReadOnlyList<RetrievalResult> candidates,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);
        if (candidates.Count == 0)
        {
            return Array.Empty<RetrievalResult>();
        }

        var request = new RerankRequest(
            Model: _model,
            Query: query,
            Documents: [.. candidates.Select(c => c.Chunk.Text)],
            TopN: Math.Min(topK, candidates.Count),
            MaxTokensPerDoc: _maxTokensPerDoc);

        using var msg = new HttpRequestMessage(HttpMethod.Post, RerankEndpoint)
        {
            Content = JsonContent.Create(request),
        };
        msg.Headers.Add("Authorization", $"Bearer {_apiKey}");

        using var response = await _http.SendAsync(msg, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<RerankResponse>(cancellationToken: cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Cohere returned empty rerank response");

        return [.. body.Results
            .OrderByDescending(r => r.RelevanceScore)
            .Select(r => new RetrievalResult(candidates[r.Index].Chunk, r.RelevanceScore))];
    }

    private sealed record RerankRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("documents")] IReadOnlyList<string> Documents,
        [property: JsonPropertyName("top_n")] int TopN,
        // Cohere's per-document token budget. Left null by default and omitted
        // from the wire payload so the API applies its own default; serialized
        // only when CohereRerankerOptions.MaxTokensPerDoc is set.
        [property: JsonPropertyName("max_tokens_per_doc")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? MaxTokensPerDoc = null);

    private sealed record RerankResponse(
        [property: JsonPropertyName("results")] IReadOnlyList<RerankResult> Results);

    private sealed record RerankResult(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("relevance_score")] double RelevanceScore);
}
