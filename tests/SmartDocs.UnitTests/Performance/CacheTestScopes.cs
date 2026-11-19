using SmartDocs.Performance.Caching;

namespace SmartDocs.UnitTests.Performance;

/// <summary>The cache scope most cache tests run under: one Internal caller of <see cref="Tenant"/>.</summary>
internal static class CacheTestScopes
{
    /// <summary>The tenant the shared scope belongs to; rows the tests cache are stamped with it.</summary>
    public const string Tenant = "tenant-a";

    /// <summary>An Internal caller of <see cref="Tenant"/>, pinned to generation g-1.</summary>
    public static ICacheScope Internal { get; } =
        new RetrievalContextCacheScope(new CacheScopeIsolationTests.FixedAccessor(CacheScopeIsolationTests.Ctx("Internal", tenant: Tenant)));
}
