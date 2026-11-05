using Microsoft.Extensions.Logging;

namespace SmartDocs.Performance.Cost;

/// <summary>Source-generated log messages for the cost decorators.</summary>
internal static partial class CostLog
{
    [LoggerMessage(
        EventId = 2101,
        Level = LogLevel.Warning,
        Message = "No price for deployment '{Deployment}' in price table '{Version}'; its cost is recorded as unknown (smartdocs.cost.unpriced_tokens) and excluded from smartdocs.cost.usd.")]
    private static partial void UnknownPriceCore(ILogger logger, string deployment, string version);

    public static void UnknownPrice(ILogger? logger, string deployment, string version)
    {
        if (logger is not null)
        {
            UnknownPriceCore(logger, deployment, version);
        }
    }
}
