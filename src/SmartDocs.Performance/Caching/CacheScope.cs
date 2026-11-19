using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.Performance.Caching;

/// <summary>
/// The access partition a cached value belongs to (Ch 21). Every response-cache
/// and retrieval-cache key embeds <see cref="PartitionKey"/>, so two callers who
/// may see different documents can never read each other's entries, even when
/// they ask the identical question.
/// <para>
/// Register one per request (scoped), built from the authenticated caller. When
/// the caller's access context is unknown, <see cref="PartitionKey"/> is
/// <see langword="null"/> and the caches <em>bypass</em> themselves — they never
/// fall back to a shared, unpartitioned key.
/// </para>
/// </summary>
public interface ICacheScope
{
    /// <summary>
    /// An opaque, stable digest of every access input the cached value depends on
    /// (clearance, office, silo, index generation, …), or <see langword="null"/>
    /// when the scope cannot be determined and the cache must be bypassed.
    /// </summary>
    string? PartitionKey { get; }

    /// <summary>
    /// Defence in depth on a cache hit: <see langword="true"/> when the current
    /// caller may see a source with this <paramref name="metadata"/>. A hit that
    /// contains any source the caller may not see is treated as a miss.
    /// </summary>
    /// <param name="metadata">The metadata of a cached source chunk.</param>
    bool Permits(DocumentMetadata metadata);
}

/// <summary>
/// Supplies the version of the index the caches read from. Embedded in every
/// partition key so a re-index (a new generation) makes every older entry
/// unreachable instead of serving it until its TTL expires.
/// </summary>
public interface IIndexGenerationSource
{
    /// <summary>The identifier of the index generation currently being served.</summary>
    string CurrentGeneration { get; }
}

/// <summary>
/// A fixed <see cref="IIndexGenerationSource"/>. The default until a host tracks
/// real index generations; bump <see cref="CurrentGeneration"/> (or register a
/// different source) on every re-index to retire older cache entries.
/// </summary>
/// <param name="generation">The generation identifier. Defaults to <see cref="DefaultGeneration"/>.</param>
public sealed class StaticIndexGeneration(string generation = StaticIndexGeneration.DefaultGeneration) : IIndexGenerationSource
{
    /// <summary>The generation used when none is configured.</summary>
    public const string DefaultGeneration = "gen-0";

    /// <inheritdoc />
    public string CurrentGeneration { get; } =
        string.IsNullOrWhiteSpace(generation) ? DefaultGeneration : generation;
}

/// <summary>
/// The <see cref="ICacheScope"/> derived from the caller's routing
/// <see cref="SecurityContext"/> (clearance ceiling, office and silo scope) and the
/// current index generation. Two callers share a partition only when every one
/// of those inputs is identical, so a clearance revocation or a re-index changes
/// the partition and forces a miss.
/// </summary>
public sealed class SecurityContextCacheScope : ICacheScope
{
    private readonly SecurityContext? _security;

    /// <summary>Create a scope for <paramref name="security"/>.</summary>
    /// <param name="security">
    /// The caller's security context, or <see langword="null"/> when it is unknown
    /// (the scope then has no partition and the caches bypass).
    /// </param>
    /// <param name="generation">
    /// The index-generation source. <see langword="null"/> uses
    /// <see cref="StaticIndexGeneration.DefaultGeneration"/>.
    /// </param>
    public SecurityContextCacheScope(SecurityContext? security, IIndexGenerationSource? generation = null)
    {
        _security = security;
        var indexGeneration = (generation ?? new StaticIndexGeneration()).CurrentGeneration;

        // The values are taken verbatim (ordinal, no case folding): SecurityContext
        // compares clearance levels case-sensitively, so "confidential" is NOT
        // "Confidential" there and must not share a partition here either. A blank
        // office/silo applies no filter, so it canonicalizes to the empty field.
        PartitionKey = security is null || string.IsNullOrWhiteSpace(security.ClearanceLevel)
            ? null
            : CacheKeys.Digest(
                "scope:security:v1",
                security.ClearanceLevel,
                string.IsNullOrWhiteSpace(security.Office) ? string.Empty : security.Office,
                string.IsNullOrWhiteSpace(security.Silo) ? string.Empty : security.Silo,
                indexGeneration);
    }

    /// <inheritdoc />
    public string? PartitionKey { get; }

    /// <inheritdoc />
    public bool Permits(DocumentMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return _security is not null && _security.ToFilter().Matches(metadata);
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
    public bool Permits(DocumentMetadata metadata) => false;
}
