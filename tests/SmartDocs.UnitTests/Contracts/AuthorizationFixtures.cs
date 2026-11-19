using System.Collections.Immutable;
using SmartDocs.Core.Authorization;

namespace SmartDocs.UnitTests.Contracts;

/// <summary>Builders for the authorization contract tests.</summary>
internal static class AuthorizationFixtures
{
    public static Entitlements Grants(string clearance = "Internal", string? office = null, string? silo = null, params string[] groups) =>
        new(new SecurityContext(clearance, office, silo), groups.ToImmutableHashSet(StringComparer.Ordinal));

    public static RetrievalContext Context(
        string tenant = "tenant-a",
        string clearance = "Internal",
        string? office = null,
        string? silo = null,
        string[]? groups = null,
        string generation = "g-1",
        string physicalIndex = "smartdocs__g-1",
        string requestId = "req-1",
        string subject = "alice")
    {
        var entitlements = Grants(clearance, office, silo, groups ?? []);
        return new RetrievalContext
        {
            TenantId = tenant,
            SubjectId = subject,
            Security = entitlements.Security,
            Groups = entitlements.Groups,
            AclPolicyVersion = entitlements.PolicyVersion,
            IndexGeneration = generation,
            PhysicalIndexName = physicalIndex,
            RequestId = requestId,
        };
    }
}
