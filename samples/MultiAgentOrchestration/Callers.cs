using System.Collections.Immutable;
using SmartDocs.Core.Authorization;

namespace RagInDotNet.Samples.Ch19_MultiAgentOrchestration;

/// <summary>
/// The sample's callers. A host builds the <see cref="RetrievalContext"/> once per request
/// from the authenticated principal (<c>IRetrievalScopeFactory</c>); the offline sample
/// builds it directly, for two tenants that share one index.
/// </summary>
public static class Callers
{
    /// <summary>The tenant whose HR corpus allows three remote days.</summary>
    public const string Contoso = "contoso";

    /// <summary>A second tenant in the same index, with its own remote-work policy.</summary>
    public const string Fabrikam = "fabrikam";

    /// <summary>The context of <paramref name="subjectId"/> in <paramref name="tenantId"/> for one request.</summary>
    public static RetrievalContext For(string tenantId, string subjectId, string requestId)
    {
        var security = new SecurityContext("Internal");
        var groups = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);
        return new RetrievalContext
        {
            TenantId = tenantId,
            SubjectId = subjectId,
            Security = security,
            Groups = groups,
            AclPolicyVersion = new Entitlements(security, groups).PolicyVersion,
            IndexGeneration = "g-1",
            PhysicalIndexName = OfflineIndex.IndexName,
            RequestId = requestId,
        };
    }
}
