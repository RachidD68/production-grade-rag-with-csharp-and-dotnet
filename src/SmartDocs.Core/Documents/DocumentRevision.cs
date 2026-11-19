namespace SmartDocs.Core.Documents;

/// <summary>
/// One immutable revision of a source document (the Chapter 5 document contract).
/// </summary>
/// <remarks>
/// Ordering and identity are separate. <see cref="SourceSequence"/> orders revisions
/// (the source's own change number), and <see cref="Version"/> identifies the content
/// as indexed (<see cref="RevisionFingerprint.VersionOf"/>, the only version scheme).
/// Two events with different sequences and the same fingerprint are the same version,
/// so the second one is a no-op.
/// </remarks>
/// <param name="TenantId">The owning tenant.</param>
/// <param name="DocumentId">The document id, stable across revisions.</param>
/// <param name="SourceSequence">The source's monotonically increasing change number (<c>DocumentChanged.Version</c>).</param>
/// <param name="Version">Identity of the revision: <see cref="RevisionFingerprint.VersionOf"/>.</param>
/// <param name="ContentSha256">SHA-256 of the raw source bytes, lower-case hex.</param>
/// <param name="SourceUri">Where the bytes were read from.</param>
/// <param name="Parser">The parser that produced the text.</param>
/// <param name="AccessGroup">The ACL grant stamped on the revision's rows; an ACL change is a new version.</param>
/// <param name="ConfidentialityLevel">The confidentiality level stamped on the revision's rows.</param>
/// <param name="ObservedUtc">When the revision was observed.</param>
public sealed record DocumentRevision(
    string TenantId,
    string DocumentId,
    long SourceSequence,
    string Version,
    string ContentSha256,
    string SourceUri,
    ParserIdentity Parser,
    string? AccessGroup,
    string ConfidentialityLevel,
    DateTimeOffset ObservedUtc);
