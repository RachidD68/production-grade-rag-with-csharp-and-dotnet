using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace SmartDocs.Performance.Cost;

/// <summary>
/// A <see cref="DelegatingChatClient"/> that reads token usage off each
/// <see cref="ChatResponse"/> and records the dollar cost on the
/// <see cref="CostMeter"/>, tagged by tenant (Ch 21 cost attribution). It is a
/// pure decorator — it never changes the request or the response, so it can be
/// layered anywhere in an <see cref="IChatClient"/> pipeline. Follows the
/// <c>EmbeddingCache</c> decorator precedent: wrap one inner collaborator, add a
/// single cross-cutting concern, leave the contract untouched.
/// <para>
/// The price is always explicit: either a <see cref="TokenPricing"/> or a lookup
/// of the metered deployment in a <see cref="TokenPriceTable"/>. Cached input
/// tokens (<see cref="UsageDetails.CachedInputTokenCount"/>) are billed at the
/// cached rate when the price has one.
/// </para>
/// </summary>
public sealed class CostTrackingChatClient : DelegatingChatClient
{
    private readonly TokenPricing? _pricing;
    private readonly string _tenant;
    private readonly string _deployment;

    /// <summary>Wrap <paramref name="inner"/>, attributing spend to <paramref name="tenant"/> at <paramref name="pricing"/>.</summary>
    /// <param name="inner">The chat client to delegate to.</param>
    /// <param name="tenant">The tenant id every cost measurement is tagged with.</param>
    /// <param name="pricing">The price of the model <paramref name="inner"/> calls. Required: there is no default price.</param>
    public CostTrackingChatClient(IChatClient inner, string tenant, TokenPricing pricing)
        : base(inner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentNullException.ThrowIfNull(pricing);
        _tenant = tenant;
        _pricing = pricing;
        _deployment = pricing.Deployment ?? "unspecified";
    }

    /// <summary>
    /// Wrap <paramref name="inner"/>, pricing its calls with the entry for
    /// <paramref name="deployment"/> in <paramref name="priceTable"/>.
    /// </summary>
    /// <param name="inner">The chat client to delegate to.</param>
    /// <param name="tenant">The tenant id every cost measurement is tagged with.</param>
    /// <param name="priceTable">The configuration-bound price table.</param>
    /// <param name="deployment">The deployment <paramref name="inner"/> calls.</param>
    /// <param name="logger">Receives the warning when the price is unknown and the table allows it.</param>
    /// <exception cref="InvalidOperationException">
    /// The deployment has no chat price and the table's
    /// <see cref="TokenPriceTable.UnknownPriceBehavior"/> is <see cref="UnknownPriceBehavior.Throw"/>.
    /// </exception>
    public CostTrackingChatClient(
        IChatClient inner,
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

        if (priceTable.TryGetChatPricing(deployment, out var pricing))
        {
            _pricing = pricing;
        }
        else if (priceTable.UnknownPriceBehavior == UnknownPriceBehavior.Throw)
        {
            _pricing = priceTable.GetRequiredChatPricing(deployment); // throws with a precise message
        }
        else
        {
            CostLog.UnknownPrice(logger, deployment, priceTable.Version);
        }
    }

    /// <summary><see langword="true"/> when calls are priced; <see langword="false"/> when their cost is recorded as unknown.</summary>
    public bool IsPriced => _pricing is not null;

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        RecordCost(response.Usage);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Usage normally arrives on the final streamed update; accumulate any
        // UsageContent we see and bill once the stream completes.
        UsageDetails? usage = null;
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken)
            .ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
            {
                if (content is UsageContent uc)
                {
                    usage ??= new UsageDetails();
                    usage.Add(uc.Details);
                }
            }

            yield return update;
        }

        RecordCost(usage);
    }

    private void RecordCost(UsageDetails? usage)
    {
        if (usage is null)
        {
            return;
        }
        var input = usage.InputTokenCount ?? 0;
        var cached = usage.CachedInputTokenCount ?? 0;
        var output = usage.OutputTokenCount ?? 0;

        if (_pricing is null)
        {
            CostMeter.RecordUnpricedTokens(input + output, _tenant, _deployment);
            return;
        }

        CostMeter.RecordCost(_pricing.ChatCost(input, cached, output), _tenant);
    }
}
