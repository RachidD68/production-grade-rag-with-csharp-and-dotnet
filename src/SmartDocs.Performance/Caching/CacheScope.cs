using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Performance.Caching;

/// <summary>
/// The access partition a cached value belongs to (Ch 24). Every response-cache,
/// retrieval-cache and query-cache key embeds <see cref="PartitionKey"/>, so two
/// callers who may see different documents can never read each other's entries,
/// even when they ask the identical question.
/// <para>
/// When the caller's access context is unknown, <see cref="PartitionKey"/> is
/// <see langword="null"/> and the caches <em>bypass</em> themselves: they never
/// fall back to a shared, unpartitioned key.
/// </para>
/// </summary>
public interface ICacheScope
{
    /// <summary>
    /// An opaque, stable digest of every access input the cached value depends on
    /// (tenant, clearance, office, silo, groups, ACL policy version, index generation),
    /// or <see langword="null"/> when the scope cannot be determined and the cache
    /// must be bypassed.
    /// </summary>
    string? PartitionKey { get; }

    /// <summary>
    /// The request's <see cref="RetrievalContext"/>, or <see langword="null"/> when
    /// there is none. The caches pass it to <see cref="IDisclosureGuard"/> to
    /// reauthorize the sources of a hit.
    /// </summary>
    RetrievalContext? Context { get; }

    /// <summary>
    /// Defence in depth on a cache hit when no <see cref="IDisclosureGuard"/> is
    /// configured: <see langword="true"/> when the current caller may see a source
    /// with this <paramref name="metadata"/>. A hit that contains any source the
    /// caller may not see is treated as a miss.
    /// </summary>
    /// <param name="metadata">The metadata of a cached source chunk.</param>
    bool Permits(DocumentMetadata metadata);
}

/// <summary>
/// The <see cref="ICacheScope"/> of the current request, read from the ambient
/// <see cref="RetrievalContext"/>. The partition is
/// <see cref="RetrievalContext.PartitionKey"/>: tenant, clearance, office, silo,
/// sorted groups, ACL policy version and the pinned index generation. Two callers
/// share entries only when every one of those inputs is identical, so another tenant,
/// a revoked grant or a generation publish forces a miss.
/// </summary>
/// <remarks>
/// The accessor is read on every access, never captured, so one instance can serve
/// every request (singleton-safe). Outside a retrieval scope there is no context,
/// the partition is <see langword="null"/> and the caches bypass.
/// </remarks>
/// <param name="accessor">The ambient retrieval-context accessor.</param>
public sealed class RetrievalContextCacheScope(IRetrievalContextAccessor accessor) : ICacheScope
{
    private readonly IRetrievalContextAccessor _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));

    /// <inheritdoc />
    public string? PartitionKey => _accessor.Current?.PartitionKey;

    /// <inheritdoc />
    public RetrievalContext? Context => _accessor.Current;

    /// <inheritdoc />
    public bool Permits(DocumentMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return _accessor.Current is { } context && context.Permits(metadata);
    }
}

/// <summary>
/// An <see cref="ICacheScope"/> with no partition: every lookup bypasses the cache.
/// The safe default when a host has not registered a real scope.
/// </summary>
public sealed class BypassCacheScope : ICacheScope
{
    /// <summary>The shared instance.</summary>
    public static BypassCacheScope Instance { get; } = new();

    private BypassCacheScope()
    {
    }

    /// <inheritdoc />
    public string? PartitionKey => null;

    /// <inheritdoc />
    public RetrievalContext? Context => null;

    /// <inheritdoc />
    public bool Permits(DocumentMetadata metadata) => false;
}
