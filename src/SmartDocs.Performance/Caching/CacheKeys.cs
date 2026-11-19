using SmartDocs.Core.Hashing;

namespace SmartDocs.Performance.Caching;

/// <summary>
/// Key-building helpers shared by the caches. Keys carry digests, never raw user
/// text: a question can contain personal data, and key names are visible to
/// monitoring tools and are not covered by any erasure path.
/// </summary>
internal static class CacheKeys
{
    /// <summary>The query normalization every cache layer agrees on.</summary>
    public static string NormalizeQuery(string query) => query.Trim().ToLowerInvariant();

    /// <summary>
    /// Lower-case hex SHA-256 of the length-prefixed concatenation of
    /// <paramref name="parts"/>. Length prefixes make the encoding injective, so no
    /// choice of field values (e.g. one containing a delimiter) can make two
    /// different tuples produce the same digest input. Delegates to
    /// <see cref="KeyDigest.Of"/>, the digest the whole stack shares.
    /// </summary>
    public static string Digest(params string[] parts) => KeyDigest.Of(parts);
}
