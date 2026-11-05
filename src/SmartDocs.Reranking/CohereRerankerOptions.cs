namespace SmartDocs.Reranking;

/// <summary>
/// Settings for <see cref="CohereReranker"/>. Bind them in the host, for example
/// <c>services.Configure&lt;CohereRerankerOptions&gt;(configuration.GetSection("SmartDocs:Reranking:Cohere"))</c>;
/// <c>AddSmartDocsReranking()</c> reads them when <c>Reranking:Mode</c> is <c>cohere</c>.
/// The API key stays in the <c>COHERE_API_KEY</c> environment variable.
/// <para>
/// <strong>Scores are model-specific.</strong> Cohere's <c>relevance_score</c> is
/// calibrated per model, so scores from two model ids (or two versions of one
/// family) are not comparable. Changing <see cref="Model"/> invalidates any
/// tuned <c>Reranking:MinScore</c> floor, stored scores and evaluation baselines:
/// re-run the reranking evaluation and re-tune the floor before you compare
/// numbers. <see cref="CohereReranker.Implementation"/> carries the model id so
/// telemetry and eval reports can tell the cohorts apart.
/// </para>
/// </summary>
public sealed class CohereRerankerOptions
{
    /// <summary>The model id the book and the repo default to: <c>rerank-v3.5</c>.</summary>
    public const string DefaultModel = "rerank-v3.5";

    /// <summary>
    /// The Cohere rerank model id sent as <c>model</c> on the v2 Rerank endpoint.
    /// Defaults to <see cref="DefaultModel"/>. Use an id from Cohere's model list;
    /// the value is passed through unchanged.
    /// </summary>
    public string Model { get; set; } = DefaultModel;

    /// <summary>
    /// Optional per-document token budget (<c>max_tokens_per_doc</c>). Longer
    /// documents are truncated by the API. <see langword="null"/> (the default)
    /// omits the field so the API applies its own default.
    /// </summary>
    public int? MaxTokensPerDoc { get; set; }
}
