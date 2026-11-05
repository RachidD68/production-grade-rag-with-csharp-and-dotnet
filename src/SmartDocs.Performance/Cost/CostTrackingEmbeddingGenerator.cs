using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace SmartDocs.Performance.Cost;

/// <summary>
/// A <see cref="DelegatingEmbeddingGenerator{TInput,TEmbedding}"/> that reads
/// token usage off each <see cref="GeneratedEmbeddings{TEmbedding}"/> batch and
/// records the dollar cost on the <see cref="CostMeter"/>, tagged by tenant
/// (Ch 21 cost attribution). Index-time embedding is a real, often-overlooked
/// line item; this decorator makes it visible per tenant without touching the
/// generation path. The sibling of <see cref="CostTrackingChatClient"/>; like it,
/// it takes the price explicitly and never falls back to a default.
/// </summary>
public sealed class CostTrackingEmbeddingGenerator
    : DelegatingEmbeddingGenerator<string, Embedding<float>>
{
    private readonly TokenPricing? _pricing;
    private readonly string _tenant;
    private readonly string _deployment;

    /// <summary>Wrap <paramref name="inner"/>, attributing embedding spend to <paramref name="tenant"/> at <paramref name="pricing"/>.</summary>
    /// <param name="inner">The embedding generator to delegate to.</param>
    /// <param name="tenant">The tenant id every cost measurement is tagged with.</param>
    /// <param name="pricing">The price of the embedding model <paramref name="inner"/> calls. Required: there is no default price.</param>
    public CostTrackingEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> inner,
        string tenant,
        TokenPricing pricing)
        : base(inner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentNullException.ThrowIfNull(pricing);
        _tenant = tenant;
        _pricing = pricing;
        _deployment = pricing.Deployment ?? "unspecified";
    }

    /// <summary>
    /// Wrap <paramref name="inner"/>, pricing its batches with the embedding entry
    /// for <paramref name="deployment"/> in <paramref name="priceTable"/>.
    /// </summary>
    /// <param name="inner">The embedding generator to delegate to.</param>
    /// <param name="tenant">The tenant id every cost measurement is tagged with.</param>
    /// <param name="priceTable">The configuration-bound price table.</param>
    /// <param name="deployment">The embedding deployment <paramref name="inner"/> calls.</param>
    /// <param name="logger">Receives the warning when the price is unknown and the table allows it.</param>
    /// <exception cref="InvalidOperationException">
    /// The deployment has no embedding price and the table's
    /// <see cref="TokenPriceTable.UnknownPriceBehavior"/> is <see cref="UnknownPriceBehavior.Throw"/>.
    /// </exception>
    public CostTrackingEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> inner,
        string tenant,
        TokenPriceTable priceTable,
        string deployment,
        ILogger? logger = null)
        : base(inner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentNullException.ThrowIfNull(priceTable);
        ArgumentException.ThrowIfNullOrWhiteSpace(deployment);
        _tenant = tenant;
        _deployment = deployment;

        if (priceTable.TryGetEmbeddingPricing(deployment, out var pricing))
        {
            _pricing = pricing;
        }
        else if (priceTable.UnknownPriceBehavior == UnknownPriceBehavior.Throw)
        {
            _pricing = priceTable.GetRequiredEmbeddingPricing(deployment); // throws with a precise message
        }
        else
        {
            CostLog.UnknownPrice(logger, deployment, priceTable.Version);
        }
    }

    /// <summary><see langword="true"/> when batches are priced; <see langword="false"/> when their cost is recorded as unknown.</summary>
    public bool IsPriced => _pricing is not null;

    /// <inheritdoc />
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var result = await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);

        var inputTokens = result.Usage?.InputTokenCount ?? result.Usage?.TotalTokenCount ?? 0;
        if (_pricing is null)
        {
            CostMeter.RecordUnpricedTokens(inputTokens, _tenant, _deployment);
        }
        else
        {
            CostMeter.RecordCost(inputTokens * _pricing.EmbeddingPerToken, _tenant);
        }

        return result;
    }
}
