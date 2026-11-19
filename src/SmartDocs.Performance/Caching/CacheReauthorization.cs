using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Performance.Observability;

namespace SmartDocs.Performance.Caching;

/// <summary>
/// The hit and write rules shared by <see cref="ResponseCache"/>,
/// <see cref="RetrievalCache"/> and <see cref="QueryCache"/> (Ch 24, §6).
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description>With an <see cref="IDisclosureGuard"/>, every hit is reauthorized at the
///   cache's boundary under the request's <see cref="RetrievalContext"/>; any denial is a miss.</description></item>
///   <item><description>Before a write, the fresh sources go through the same guard call: an entry is not
///   stored when <see cref="DisclosureResult.EntitlementsChanged"/> is set (the partition key is stale)
///   or when anything was denied.</description></item>
///   <item><description>Without a guard, a hit is re-checked with <see cref="ICacheScope.Permits"/>
///   (metadata only), and writes are not checked.</description></item>
/// </list>
/// </remarks>
internal static class CacheReauthorization
{
    /// <summary>
    /// True when the scope can serve this cache: it has a partition, and, when a guard is
    /// configured, a context to reauthorize against. Otherwise the cache bypasses.
    /// </summary>
    public static bool HasPartition(ICacheScope scope, IDisclosureGuard? guard, out string partition)
    {
        partition = scope.PartitionKey ?? string.Empty;
        return partition.Length > 0 && (guard is null || scope.Context is not null);
    }

    /// <summary>
    /// True when every cached source may still be disclosed to the caller. A false
    /// answer is recorded on <c>smartdocs.cache.reauth_denied</c>; the caller treats the
    /// hit as a miss and evicts the entry.
    /// </summary>
    public static async ValueTask<bool> PermitsHitAsync(
        ICacheScope scope,
        IDisclosureGuard? guard,
        DisclosureBoundary boundary,
        string layer,
        IReadOnlyList<RetrievalResult> sources,
        CancellationToken cancellationToken)
    {
        bool permitted;
        if (guard is null)
        {
            permitted = sources.All(s => scope.Permits(s.Chunk.Metadata));
        }
        else if (scope.Context is { } context)
        {
            var result = await guard.AuthorizeAsync(boundary, context, sources, cancellationToken).ConfigureAwait(false);
            permitted = result.Denied.Count == 0 && result.Permitted.Count == sources.Count;
        }
        else
        {
            permitted = false;
        }

        if (!permitted)
        {
            CacheMetrics.RecordReauthDenied(layer);
        }
        return permitted;
    }

    /// <summary>
    /// True when a fresh value may be stored under the request's partition. With a
    /// guard, false when the entitlements changed since the context was built (the
    /// partition key no longer describes the caller) or when any source is denied.
    /// </summary>
    public static async ValueTask<bool> MayWriteAsync(
        ICacheScope scope,
        IDisclosureGuard? guard,
        DisclosureBoundary boundary,
        IReadOnlyList<RetrievalResult> sources,
        CancellationToken cancellationToken)
    {
        if (guard is null)
        {
            return true;
        }
        if (scope.Context is not { } context)
        {
            return false;
        }
        var result = await guard.AuthorizeAsync(boundary, context, sources, cancellationToken).ConfigureAwait(false);
        return !result.EntitlementsChanged && result.Denied.Count == 0;
    }
}
