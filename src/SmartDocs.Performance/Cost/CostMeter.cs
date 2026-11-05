using System.Diagnostics.Metrics;

namespace SmartDocs.Performance.Cost;

/// <summary>
/// Per-token pricing (USD) for one deployed model, used to turn token usage into a
/// dollar figure. Prices are per single token (the published $/1M figure divided by
/// 1,000,000); build one from published per-million figures with
/// <see cref="FromPerMillionTokens"/>, or look one up in a configuration-bound
/// <see cref="TokenPriceTable"/>.
/// <para>
/// There is deliberately no built-in default price. List prices differ by model,
/// region, deployment type and date, so a constant that matches one small model
/// silently under- or over-counts every other one. Every cost decorator and the
/// budget governor take a price explicitly.
/// </para>
/// </summary>
/// <param name="InputPerToken">USD cost of one uncached input (prompt) token.</param>
/// <param name="OutputPerToken">USD cost of one output (completion) token, reasoning tokens included.</param>
/// <param name="EmbeddingPerToken">USD cost of one embedding-input token.</param>
public sealed record TokenPricing(
    double InputPerToken,
    double OutputPerToken,
    double EmbeddingPerToken)
{
    /// <summary>
    /// USD cost of one input token served from the provider's prompt cache. When
    /// <see langword="null"/>, cached input is billed at <see cref="InputPerToken"/>
    /// (the conservative choice: it can only over-count).
    /// </summary>
    public double? CachedInputPerToken { get; init; }

    /// <summary>The deployment (or model) these prices belong to, when known.</summary>
    public string? Deployment { get; init; }

    /// <summary>The date the prices were read from their source, when known.</summary>
    public DateOnly? PriceDate { get; init; }

    /// <summary>Where the prices were read from (a URL or a contract reference), when known.</summary>
    public string? Source { get; init; }

    /// <summary>
    /// Build a <see cref="TokenPricing"/> from published USD-per-million-token figures.
    /// </summary>
    /// <param name="inputPerMillion">USD per 1M uncached input tokens.</param>
    /// <param name="outputPerMillion">USD per 1M output tokens.</param>
    /// <param name="embeddingPerMillion">USD per 1M embedding-input tokens.</param>
    /// <param name="cachedInputPerMillion">USD per 1M cached input tokens, or <see langword="null"/> to bill cached input at the input rate.</param>
    /// <returns>The equivalent per-token pricing.</returns>
    public static TokenPricing FromPerMillionTokens(
        double inputPerMillion,
        double outputPerMillion,
        double embeddingPerMillion = 0,
        double? cachedInputPerMillion = null)
        => new(inputPerMillion / 1_000_000, outputPerMillion / 1_000_000, embeddingPerMillion / 1_000_000)
        {
            CachedInputPerToken = cachedInputPerMillion / 1_000_000,
        };

    /// <summary>
    /// The USD cost of one chat call. <paramref name="cachedInputTokens"/> is part of
    /// <paramref name="inputTokens"/> (the Microsoft.Extensions.AI
    /// <c>UsageDetails</c> convention) and is billed at the cached rate.
    /// </summary>
    /// <param name="inputTokens">Total input tokens, cached ones included.</param>
    /// <param name="cachedInputTokens">The subset of input tokens read from the prompt cache.</param>
    /// <param name="outputTokens">Output tokens.</param>
    /// <returns>The cost in USD.</returns>
    public double ChatCost(long inputTokens, long cachedInputTokens, long outputTokens)
    {
        var cached = Math.Clamp(cachedInputTokens, 0, Math.Max(inputTokens, 0));
        var uncached = Math.Max(inputTokens, 0) - cached;
        return (uncached * InputPerToken)
            + (cached * (CachedInputPerToken ?? InputPerToken))
            + (Math.Max(outputTokens, 0) * OutputPerToken);
    }
}

/// <summary>
/// The shared <see cref="Meter"/> and cost <see cref="Counter{T}"/> the cost
/// decorators emit to (Ch 21). One process-wide meter named
/// <c>SmartDocs.Cost</c>; every recorded measurement is tagged with the tenant
/// so spend can be sliced per customer in the dashboard. Subscribe via
/// <see cref="Observability.SmartDocsTelemetry.AddSmartDocsTelemetry"/>.
/// </summary>
public static class CostMeter
{
    /// <summary>The meter name external listeners subscribe to.</summary>
    public const string MeterName = "SmartDocs.Cost";

    /// <summary>The tag key carrying the tenant id on every cost measurement.</summary>
    public const string TenantTag = "tenant";

    /// <summary>The tag key carrying the deployment name on unpriced-token measurements.</summary>
    public const string DeploymentTag = "deployment";

    /// <summary>The name of the counter that records tokens consumed with no known price.</summary>
    public const string UnpricedTokensInstrument = "smartdocs.cost.unpriced_tokens";

    private static readonly Meter Meter = new(MeterName);

    /// <summary>USD cost counter. Increment with the dollar cost of each LLM/embedding call, tagged by tenant.</summary>
    public static readonly Counter<double> CostUsd =
        Meter.CreateCounter<double>("smartdocs.cost.usd", unit: "USD", description: "LLM and embedding spend in USD.");

    /// <summary>
    /// Tokens consumed on a deployment that has no configured price. Their cost is
    /// unknown, so they are counted here instead of being priced at a guess; a
    /// non-zero value on the dashboard means the price table is incomplete.
    /// </summary>
    public static readonly Counter<long> UnpricedTokens =
        Meter.CreateCounter<long>(
            UnpricedTokensInstrument,
            unit: "{token}",
            description: "Tokens consumed on a deployment with no configured price (cost unknown).");

    /// <summary>Record <paramref name="costUsd"/> against <paramref name="tenant"/>.</summary>
    public static void RecordCost(double costUsd, string tenant)
    {
        if (costUsd <= 0)
        {
            return;
        }
        CostUsd.Add(costUsd, new KeyValuePair<string, object?>(TenantTag, tenant));
    }

    /// <summary>
    /// Record <paramref name="tokens"/> whose cost is unknown because
    /// <paramref name="deployment"/> has no configured price.
    /// </summary>
    public static void RecordUnpricedTokens(long tokens, string tenant, string deployment)
    {
        if (tokens <= 0)
        {
            return;
        }
        UnpricedTokens.Add(
            tokens,
            new KeyValuePair<string, object?>(TenantTag, tenant),
            new KeyValuePair<string, object?>(DeploymentTag, deployment));
    }
}
