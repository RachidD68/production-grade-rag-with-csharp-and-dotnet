using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SmartDocs.Performance.Cost;

/// <summary>
/// What a cost decorator does when the deployment it meters has no entry in the
/// <see cref="TokenPriceTable"/>.
/// </summary>
public enum UnknownPriceBehavior
{
    /// <summary>Refuse to build the decorator (fail fast at composition time). The default.</summary>
    Throw,

    /// <summary>
    /// Log a warning, record the tokens on
    /// <see cref="CostMeter.UnpricedTokens"/> and record no USD figure: the cost
    /// is marked unknown instead of being priced at another model's rate.
    /// </summary>
    WarnAndRecordUnknown,
}

/// <summary>
/// The prices of one deployment, in USD per million tokens, as bound from
/// configuration. Every entry carries the date the prices were read and their
/// source, because list prices change and a cost figure is only as good as the
/// date behind it.
/// </summary>
public sealed class DeploymentPriceOptions
{
    /// <summary>USD per 1M uncached input tokens. Required for a chat deployment.</summary>
    public double? InputPerMillionTokens { get; set; }

    /// <summary>USD per 1M cached input tokens. Optional; cached input is billed at the input rate when absent.</summary>
    public double? CachedInputPerMillionTokens { get; set; }

    /// <summary>USD per 1M output tokens. Required for a chat deployment.</summary>
    public double? OutputPerMillionTokens { get; set; }

    /// <summary>USD per 1M embedding-input tokens. Required for an embedding deployment.</summary>
    public double? EmbeddingPerMillionTokens { get; set; }

    /// <summary>The date the prices were read from <see cref="Source"/> (ISO <c>yyyy-MM-dd</c>). Required.</summary>
    public DateOnly? PriceDate { get; set; }

    /// <summary>Where the prices come from: a pricing-page URL or a contract reference. Required.</summary>
    public string? Source { get; set; }
}

/// <summary>
/// The configuration shape of the price table, bound from
/// <see cref="SectionName"/> (<c>SmartDocs:Pricing</c>):
/// <code>
/// "SmartDocs": {
///   "Pricing": {
///     "Version": "2026-11-05",
///     "UnknownPriceBehavior": "Throw",
///     "Deployments": {
///       "my-chat-deployment": {
///         "InputPerMillionTokens": 0.0, "CachedInputPerMillionTokens": 0.0,
///         "OutputPerMillionTokens": 0.0,
///         "PriceDate": "2026-11-05", "Source": "https://azure.microsoft.com/pricing/..."
///       },
///       "my-embedding-deployment": {
///         "EmbeddingPerMillionTokens": 0.0,
///         "PriceDate": "2026-11-05", "Source": "https://azure.microsoft.com/pricing/..."
///       }
///     }
///   }
/// }
/// </code>
/// Keys under <see cref="Deployments"/> are deployment names (what the client is
/// configured with), not model family names. The figures above are placeholders:
/// read the real ones from the provider's pricing page for your region and
/// deployment type, and record the date.
/// </summary>
public sealed class TokenPricingOptions
{
    /// <summary>The configuration section the table binds from.</summary>
    public const string SectionName = "SmartDocs:Pricing";

    /// <summary>A label for this revision of the table (e.g. a date or a contract version). Required.</summary>
    public string? Version { get; set; }

    /// <summary>What to do when a metered deployment has no price. Defaults to <see cref="UnknownPriceBehavior.Throw"/>.</summary>
    public UnknownPriceBehavior UnknownPriceBehavior { get; set; } = UnknownPriceBehavior.Throw;

    /// <summary>Prices per deployment name (case-insensitive).</summary>
    public Dictionary<string, DeploymentPriceOptions> Deployments { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// A dated, versioned, validated table of per-deployment token prices (Ch 21 cost
/// attribution, Ch 25 budget enforcement). It replaces the former hard-coded
/// default price: a decorator asks the table for the price of the deployment it
/// meters, and a missing price is either a startup failure or an explicitly
/// unknown cost, never a silent fallback to another model's rate.
/// <para>
/// The table is immutable once built. A later revision can swap it behind the
/// same lookups (for example a store keyed by tenant or price version) without
/// changing the decorators.
/// </para>
/// </summary>
public sealed class TokenPriceTable
{
    private readonly Dictionary<string, DeploymentPriceOptions> _entries;

    /// <summary>Build and validate a table from bound options.</summary>
    /// <param name="options">The bound options.</param>
    /// <exception cref="InvalidOperationException">An entry is missing its date or source, or holds a negative or non-finite price.</exception>
    public TokenPriceTable(TokenPricingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.Version))
        {
            throw new InvalidOperationException(
                $"{TokenPricingOptions.SectionName}:Version is required so every cost figure can be traced to a dated price revision.");
        }

        _entries = new Dictionary<string, DeploymentPriceOptions>(StringComparer.OrdinalIgnoreCase);
        foreach (var (deployment, entry) in options.Deployments ?? [])
        {
            Validate(deployment, entry);
            _entries[deployment] = entry;
        }

        Version = options.Version;
        UnknownPriceBehavior = options.UnknownPriceBehavior;
    }

    /// <summary>The table revision label.</summary>
    public string Version { get; }

    /// <summary>What a decorator does when a deployment has no price.</summary>
    public UnknownPriceBehavior UnknownPriceBehavior { get; }

    /// <summary>The deployment names that have a price.</summary>
    public IReadOnlyCollection<string> Deployments => _entries.Keys;

    /// <summary>Bind a table from <paramref name="configuration"/>.</summary>
    /// <param name="configuration">The configuration root (or any parent of the section).</param>
    /// <param name="sectionName">The section to bind. Defaults to <see cref="TokenPricingOptions.SectionName"/>.</param>
    /// <returns>The validated table.</returns>
    /// <exception cref="InvalidOperationException">The section is missing or invalid.</exception>
    public static TokenPriceTable FromConfiguration(
        IConfiguration configuration,
        string sectionName = TokenPricingOptions.SectionName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var section = configuration.GetSection(sectionName);
        if (!section.Exists())
        {
            throw new InvalidOperationException(
                $"No price table found at configuration section '{sectionName}'. Configure the prices of every deployed model (with their date and source) before enabling cost metering or budget enforcement.");
        }

        var options = new TokenPricingOptions();
        section.Bind(options);
        return new TokenPriceTable(options);
    }

    /// <summary>Look up the chat price of <paramref name="deployment"/>.</summary>
    /// <param name="deployment">The deployment name.</param>
    /// <param name="pricing">The price when found; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the deployment has both an input and an output price.</returns>
    public bool TryGetChatPricing(string deployment, out TokenPricing? pricing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deployment);
        pricing = null;
        if (!_entries.TryGetValue(deployment, out var entry)
            || entry.InputPerMillionTokens is not { } input
            || entry.OutputPerMillionTokens is not { } output)
        {
            return false;
        }

        pricing = TokenPricing.FromPerMillionTokens(
            input, output, entry.EmbeddingPerMillionTokens ?? 0, entry.CachedInputPerMillionTokens)
            with
        {
            Deployment = deployment,
            PriceDate = entry.PriceDate,
            Source = entry.Source,
        };
        return true;
    }

    /// <summary>Look up the embedding price of <paramref name="deployment"/>.</summary>
    /// <param name="deployment">The deployment name.</param>
    /// <param name="pricing">The price when found; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the deployment has an embedding price.</returns>
    public bool TryGetEmbeddingPricing(string deployment, out TokenPricing? pricing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deployment);
        pricing = null;
        if (!_entries.TryGetValue(deployment, out var entry)
            || entry.EmbeddingPerMillionTokens is not { } embedding)
        {
            return false;
        }

        pricing = TokenPricing.FromPerMillionTokens(
            entry.InputPerMillionTokens ?? 0, entry.OutputPerMillionTokens ?? 0, embedding, entry.CachedInputPerMillionTokens)
            with
        {
            Deployment = deployment,
            PriceDate = entry.PriceDate,
            Source = entry.Source,
        };
        return true;
    }

    /// <summary>The chat price of <paramref name="deployment"/>, or an exception naming what is missing.</summary>
    /// <param name="deployment">The deployment name.</param>
    /// <returns>The price.</returns>
    /// <exception cref="InvalidOperationException">The deployment has no input and output price.</exception>
    public TokenPricing GetRequiredChatPricing(string deployment)
        => TryGetChatPricing(deployment, out var pricing)
            ? pricing!
            : throw MissingPrice(deployment, "InputPerMillionTokens and OutputPerMillionTokens");

    /// <summary>The embedding price of <paramref name="deployment"/>, or an exception naming what is missing.</summary>
    /// <param name="deployment">The deployment name.</param>
    /// <returns>The price.</returns>
    /// <exception cref="InvalidOperationException">The deployment has no embedding price.</exception>
    public TokenPricing GetRequiredEmbeddingPricing(string deployment)
        => TryGetEmbeddingPricing(deployment, out var pricing)
            ? pricing!
            : throw MissingPrice(deployment, "EmbeddingPerMillionTokens");

    private InvalidOperationException MissingPrice(string deployment, string fields) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"Price table '{Version}' has no {fields} for deployment '{deployment}'. Add it under {TokenPricingOptions.SectionName}:Deployments:{deployment} (with PriceDate and Source); a default price for a different model is never used."));

    private static void Validate(string deployment, DeploymentPriceOptions? entry)
    {
        if (string.IsNullOrWhiteSpace(deployment) || entry is null)
        {
            throw new InvalidOperationException("A price-table entry must have a deployment name and a body.");
        }

        if (entry.PriceDate is null || string.IsNullOrWhiteSpace(entry.Source))
        {
            throw new InvalidOperationException(
                $"Price-table entry '{deployment}' must carry PriceDate and Source so the figure can be checked and refreshed.");
        }

        double?[] prices =
        [
            entry.InputPerMillionTokens,
            entry.CachedInputPerMillionTokens,
            entry.OutputPerMillionTokens,
            entry.EmbeddingPerMillionTokens,
        ];

        if (prices.All(p => p is null))
        {
            throw new InvalidOperationException($"Price-table entry '{deployment}' has no price.");
        }

        if (prices.Any(p => p is { } v && (!double.IsFinite(v) || v < 0)))
        {
            throw new InvalidOperationException(
                $"Price-table entry '{deployment}' holds a negative or non-finite price.");
        }

        if (entry.CachedInputPerMillionTokens is not null && entry.InputPerMillionTokens is null)
        {
            throw new InvalidOperationException(
                $"Price-table entry '{deployment}' has a cached-input price but no input price.");
        }
    }
}

/// <summary>DI registration for the configuration-bound <see cref="TokenPriceTable"/>.</summary>
public static class TokenPricingRegistration
{
    /// <summary>
    /// Bind and validate the price table from <paramref name="configuration"/> and
    /// register it as a singleton. The table is built immediately, so a missing or
    /// malformed section fails at startup rather than on the first metered call.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="configuration">The configuration root.</param>
    /// <param name="sectionName">The section to bind. Defaults to <see cref="TokenPricingOptions.SectionName"/>.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddTokenPricing(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = TokenPricingOptions.SectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TokenPriceTable.FromConfiguration(configuration, sectionName));
        return services;
    }
}
