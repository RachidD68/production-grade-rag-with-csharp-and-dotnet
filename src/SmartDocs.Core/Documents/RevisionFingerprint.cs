using SmartDocs.Core.Hashing;

namespace SmartDocs.Core.Documents;

/// <summary>
/// Computes <see cref="DocumentRevision.Version"/>, the one document version scheme.
/// </summary>
public static class RevisionFingerprint
{
    /// <summary>
    /// <c>"sha-"</c> plus the first 16 hex characters of
    /// <c>KeyDigest.Of(contentSha256, parser.Name, parser.Version, tenantId, accessGroup ?? "", confidentialityLevel)</c>.
    /// The same content, parser and ACL stamps give the same version, so the
    /// revision is a no-op; an ACL-only change gives a new version.
    /// </summary>
    public static string VersionOf(
        string contentSha256,
        ParserIdentity parser,
        string tenantId,
        string? accessGroup,
        string confidentialityLevel)
    {
        ArgumentException.ThrowIfNullOrEmpty(contentSha256);
        ArgumentNullException.ThrowIfNull(parser);
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentNullException.ThrowIfNull(confidentialityLevel);

        var digest = KeyDigest.Of(contentSha256, parser.Name, parser.Version, tenantId, accessGroup ?? string.Empty, confidentialityLevel);
        return "sha-" + digest[..16];
    }
}
