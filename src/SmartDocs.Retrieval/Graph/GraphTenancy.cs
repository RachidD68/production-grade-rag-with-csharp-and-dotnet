using SmartDocs.Core.Authorization;

namespace SmartDocs.Retrieval.Graph;

/// <summary>The tenant rule shared by the graph retrievers.</summary>
internal static class GraphTenancy
{
    /// <summary>
    /// <see langword="null"/> when there is no accessor (no tenant filter); the current
    /// context's tenant otherwise. An accessor with no current context denies the call.
    /// </summary>
    public static string? RequiredTenant(IRetrievalContextAccessor? accessor)
    {
        if (accessor is null)
        {
            return null;
        }
        return accessor.Current?.TenantId
            ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
    }

    /// <summary>Whether <paramref name="entity"/> may be shown for <paramref name="tenantId"/> (no filter when null).</summary>
    public static bool Belongs(GraphEntity entity, string? tenantId) =>
        tenantId is null || string.Equals(GraphProvenance.TenantOf(entity), tenantId, StringComparison.Ordinal);
}
