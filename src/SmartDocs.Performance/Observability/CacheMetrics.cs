using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace SmartDocs.Performance.Observability;

/// <summary>
/// Cache lookup telemetry (Ch 21). Every response-, retrieval- and embedding-cache
/// lookup increments <c>smartdocs.cache.lookups</c> tagged with
/// <c>cache.layer</c> (<c>response</c>, <c>retrieval</c>, <c>embedding</c>) and
/// <c>cache.outcome</c> (<c>hit</c>, <c>miss</c>, <c>bypass</c>), and tags the
/// current span with the same outcome, so a dashboard can tell a hit from a miss
/// and see how often a cache is bypassed for want of an access scope.
/// </summary>
public static class CacheMetrics
{
    /// <summary>The meter name telemetry wiring subscribes to.</summary>
    public const string MeterName = "SmartDocs.Cache";

    /// <summary>The lookup counter's instrument name.</summary>
    public const string LookupsInstrument = "smartdocs.cache.lookups";

    /// <summary>Outcome tag value: served from the cache.</summary>
    public const string Hit = "hit";

    /// <summary>Outcome tag value: not in the cache; the inner component ran.</summary>
    public const string Miss = "miss";

    /// <summary>Outcome tag value: the cache was skipped (no access scope, or an uncacheable request).</summary>
    public const string Bypass = "bypass";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Lookups = Meter.CreateCounter<long>(
        LookupsInstrument,
        unit: "{lookup}",
        description: "Cache lookups by layer and outcome.");

    /// <summary>Record one lookup on <paramref name="layer"/> with <paramref name="outcome"/>.</summary>
    /// <param name="layer">The cache layer, e.g. <c>response</c>.</param>
    /// <param name="outcome">One of <see cref="Hit"/>, <see cref="Miss"/>, <see cref="Bypass"/>.</param>
    public static void RecordLookup(string layer, string outcome)
    {
        Lookups.Add(
            1,
            new KeyValuePair<string, object?>("cache.layer", layer),
            new KeyValuePair<string, object?>("cache.outcome", outcome));
        Activity.Current?.SetTag($"smartdocs.cache.{layer}", outcome);
    }
}
