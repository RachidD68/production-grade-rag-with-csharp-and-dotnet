// BROKEN ON PURPOSE (failure labs "cross-tenant-cache" and "stale-generation", Chapter 28).
//
// A copy of the cache scope SmartDocs shipped before the second edition
// (SecurityContextCacheScope with StaticIndexGeneration, src/SmartDocs.Performance/
// Caching/CacheScope.cs). It reproduces two real defects:
//
// 1. No tenant in the partition. The key digests clearance, office, silo and the
//    index generation. Two tenants whose users hold the same clearance share one
//    partition, so the same question from tenant B is a hit on tenant A's answer.
//    The hit check (Permits) reuses the routing SecurityContext filter, which has no
//    tenant either, so it passes the foreign answer.
// 2. A generation captured once. The host read the generation at startup and passed
//    it to every scope it built, like StaticIndexGeneration("gen-0"). Publishing a
//    new generation does not change the partition, so answers built from the old
//    index keep being served until their TTL runs out.
//
// The fix is RetrievalContextCacheScope (src/SmartDocs.Performance/Caching): the
// partition is the request's RetrievalContext.PartitionKey (tenant, clearance,
// office, silo, ACL policy version, the generation pinned at request start, groups),
// and the cache reauthorizes every hit through the IDisclosureGuard. Never compose
// this type outside the lab.
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Hashing;
using SmartDocs.Performance.Caching;

namespace SmartDocs.FailureLabs.Broken;

/// <summary>
/// The pre-second-edition cache partition: the caller's clearance, office and silo plus
/// a generation the host captured once. No tenant, no request context. Broken by design;
/// reference only.
/// </summary>
internal sealed class LegacySecurityContextCacheScope : ICacheScope
{
    private readonly SecurityContext? _security;

    public LegacySecurityContextCacheScope(SecurityContext? security, string capturedGeneration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capturedGeneration);
        _security = security;
        PartitionKey = security is null || string.IsNullOrWhiteSpace(security.ClearanceLevel)
            ? null
            : KeyDigest.Of(
                "scope:security:v1",
                security.ClearanceLevel,
                string.IsNullOrWhiteSpace(security.Office) ? string.Empty : security.Office,
                string.IsNullOrWhiteSpace(security.Silo) ? string.Empty : security.Silo,
                capturedGeneration);
    }

    public string? PartitionKey { get; }

    // The legacy scope had no request context, so a cache built on it has nothing to
    // reauthorize a hit against: it falls back to Permits.
    public RetrievalContext? Context => null;

    public bool Permits(DocumentMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return _security is not null && _security.ToFilter().Matches(metadata);
    }
}
