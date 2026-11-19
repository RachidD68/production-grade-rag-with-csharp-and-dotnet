using System.Text.Json.Serialization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Generation.Citations;

/// <summary>
/// What is known about one <c>[Source N]</c> marker. Parsing a marker proves
/// only that the model <em>wrote</em> it; it says nothing about whether the
/// source supports the claim. So every parsed citation starts as
/// <see cref="Unverified"/>, and only a real verification step
/// (<see cref="ICitationVerifier"/>) may move it to <see cref="Supported"/> or
/// <see cref="Unsupported"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CitationStatus>))]
public enum CitationStatus
{
    /// <summary>The marker resolved to a source, but nobody has checked that the source supports the claim. The default.</summary>
    Unverified = 0,

    /// <summary>A verifier judged that the cited source supports the claim.</summary>
    Supported = 1,

    /// <summary>A verifier judged that the cited source does not support the claim.</summary>
    Unsupported = 2,

    /// <summary>The marker points at a source number that was not in the context (e.g. <c>[Source 99]</c> with three sources).</summary>
    InvalidMarker = 3,

    /// <summary>
    /// At audit time the cited chunk no longer matches the evidence pinned when
    /// the answer was produced (its text hash differs, or the chunk is gone).
    /// </summary>
    ChangedSinceAnswer = 4,

    /// <summary>
    /// On a replayed answer (explanation panel, audit replay, conversation history),
    /// the caller may no longer see the cited row: another tenant's row, a revoked
    /// grant, a clearance change or an unpublished version. The claim text and title
    /// are blanked; the evidence pin is kept. Set only by <see cref="CitationReauthorizer"/>.
    /// </summary>
    Withheld = 5,
}

/// <summary>Wire labels for <see cref="CitationStatus"/> (the legacy <c>Confidence</c> string).</summary>
public static class CitationStatusLabels
{
    /// <summary>The upper-case label for <paramref name="status"/>, e.g. <c>"UNVERIFIED"</c>.</summary>
    public static string ToLabel(this CitationStatus status) => status switch
    {
        CitationStatus.Supported => "SUPPORTED",
        CitationStatus.Unsupported => "UNSUPPORTED",
        CitationStatus.InvalidMarker => "INVALID_MARKER",
        CitationStatus.ChangedSinceAnswer => "CHANGED_SINCE_ANSWER",
        CitationStatus.Withheld => "WITHHELD",
        _ => "UNVERIFIED",
    };

    /// <summary>
    /// Parse a label produced by <see cref="ToLabel"/> (case-insensitive).
    /// Anything unrecognized maps to <see cref="CitationStatus.Unverified"/> —
    /// an unknown label is never read as support.
    /// </summary>
    public static CitationStatus Parse(string? label) => label?.Trim().ToUpperInvariant() switch
    {
        "SUPPORTED" => CitationStatus.Supported,
        "UNSUPPORTED" => CitationStatus.Unsupported,
        "INVALID_MARKER" => CitationStatus.InvalidMarker,
        "CHANGED_SINCE_ANSWER" => CitationStatus.ChangedSinceAnswer,
        "WITHHELD" => CitationStatus.Withheld,
        _ => CitationStatus.Unverified,
    };
}

/// <summary>
/// One claim in the answer paired with the source its <c>[Source N]</c> marker
/// points at, plus the <em>evidence pin</em>: the chunk text hash, offsets and
/// (when known) document version exactly as they were placed in the prompt.
/// A chunk id alone is not evidence — positional ids such as
/// <c>{DocumentId}#{ChunkIndex}</c> survive a re-ingest even when the text
/// under them changes — so an auditor compares the pin, not the id, against the
/// current chunk (<see cref="CitationEvidence.Check"/>). <see cref="Evidence"/>
/// projects the pin as an <see cref="EvidenceIdentity"/>.
/// </summary>
public sealed record Citation
{
    /// <summary>Create a citation with an explicit <see cref="CitationStatus"/> and optional evidence pin.</summary>
    /// <param name="ClaimText">The sentence the marker annotates, with the markers stripped.</param>
    /// <param name="SourceIndex">The 1-based <c>N</c> of <c>[Source N]</c>.</param>
    /// <param name="ChunkId">Cited chunk id, or <see cref="string.Empty"/> for an <see cref="CitationStatus.InvalidMarker"/>.</param>
    /// <param name="DocumentId">Parent document id, or empty for an invalid marker.</param>
    /// <param name="Title">Parent document title, or empty for an invalid marker.</param>
    /// <param name="Status">What is known about the citation; see <see cref="CitationStatus"/>.</param>
    /// <param name="ContentSha256">Lowercase hex SHA-256 of the chunk text that was in the prompt; null when not pinned.</param>
    /// <param name="StartCharOffset">Inclusive offset of the chunk in the parent document's content, as retrieved.</param>
    /// <param name="EndCharOffset">Exclusive offset of the chunk in the parent document's content, as retrieved.</param>
    /// <param name="DocumentVersion">Version of the parent document (<see cref="DocumentMetadata.DocumentVersion"/>); null for an unstamped row.</param>
    /// <param name="ProvenanceSignature">The chunk's ingest-time provenance signature, as retrieved (null when unsigned).</param>
    [JsonConstructor]
    public Citation(
        string ClaimText,
        int SourceIndex,
        string ChunkId,
        string DocumentId,
        string Title,
        CitationStatus Status,
        string? ContentSha256 = null,
        int? StartCharOffset = null,
        int? EndCharOffset = null,
        string? DocumentVersion = null,
        string? ProvenanceSignature = null)
    {
        this.ClaimText = ClaimText;
        this.SourceIndex = SourceIndex;
        this.ChunkId = ChunkId;
        this.DocumentId = DocumentId;
        this.Title = Title;
        this.Status = Status;
        this.ContentSha256 = ContentSha256;
        this.StartCharOffset = StartCharOffset;
        this.EndCharOffset = EndCharOffset;
        this.DocumentVersion = DocumentVersion;
        this.ProvenanceSignature = ProvenanceSignature;
    }

    /// <summary>
    /// First-edition shape: a citation labelled with a free-form confidence
    /// string. The label is parsed with <see cref="CitationStatusLabels.Parse"/>
    /// (unknown labels become <see cref="CitationStatus.Unverified"/>), except
    /// that the first-edition default <c>"SUPPORTED"</c> is read as
    /// <see cref="CitationStatus.Unverified"/>: a label is not a verification,
    /// and only an <see cref="ICitationVerifier"/> (via
    /// <see cref="CitationPipeline.VerifyAsync"/>) may produce
    /// <see cref="CitationStatus.Supported"/>. A first-edition JSON row (which
    /// has a <c>Confidence</c> but no <c>Status</c>) likewise deserializes as
    /// <see cref="CitationStatus.Unverified"/>, whatever its label. The evidence
    /// pin is left empty. Prefer the <see cref="CitationStatus"/> overload, or
    /// <see cref="CitationPipeline.ExtractCitations"/>.
    /// </summary>
    public Citation(
        string ClaimText,
        int SourceIndex,
        string ChunkId,
        string DocumentId,
        string Title,
        string Confidence)
        : this(ClaimText, SourceIndex, ChunkId, DocumentId, Title, FromLegacyLabel(Confidence))
    {
    }

    private static CitationStatus FromLegacyLabel(string? label) =>
        CitationStatusLabels.Parse(label) is var status && status == CitationStatus.Supported
            ? CitationStatus.Unverified
            : status;

    /// <summary>The sentence the marker annotates, with the markers stripped.</summary>
    public string ClaimText { get; init; }

    /// <summary>The 1-based <c>N</c> of <c>[Source N]</c>.</summary>
    public int SourceIndex { get; init; }

    /// <summary>Cited chunk id, or empty for an invalid marker.</summary>
    public string ChunkId { get; init; }

    /// <summary>Parent document id, or empty for an invalid marker.</summary>
    public string DocumentId { get; init; }

    /// <summary>Parent document title, or empty for an invalid marker.</summary>
    public string Title { get; init; }

    /// <summary>What is known about the citation. Defaults to <see cref="CitationStatus.Unverified"/>.</summary>
    public CitationStatus Status { get; init; }

    /// <summary>Lowercase hex SHA-256 of the chunk text as it was placed in the prompt.</summary>
    public string? ContentSha256 { get; init; }

    /// <summary>Inclusive offset of the chunk in the parent document's content, as retrieved.</summary>
    public int? StartCharOffset { get; init; }

    /// <summary>Exclusive offset of the chunk in the parent document's content, as retrieved.</summary>
    public int? EndCharOffset { get; init; }

    /// <summary>The parent document version (<see cref="DocumentMetadata.DocumentVersion"/>) of the cited row, as retrieved; null for an unstamped row.</summary>
    public string? DocumentVersion { get; init; }

    /// <summary>The chunk's provenance signature as retrieved (null when unsigned).</summary>
    public string? ProvenanceSignature { get; init; }

    /// <summary>The cited row's owning tenant (<see cref="DocumentMetadata.TenantId"/>) as retrieved; null for an unstamped row.</summary>
    public string? TenantId { get; init; }

    /// <summary>The generation the cited row was written into (<see cref="DocumentMetadata.IndexGeneration"/>) as retrieved.</summary>
    public string? IndexGeneration { get; init; }

    /// <summary>
    /// The evidence this citation pins, as an <see cref="EvidenceIdentity"/>: a
    /// <em>projection</em> over <see cref="TenantId"/>, <see cref="DocumentId"/>,
    /// <see cref="DocumentVersion"/>, <see cref="ContentSha256"/>, the offsets,
    /// <see cref="ChunkId"/> and <see cref="IndexGeneration"/>. It is computed on every
    /// access and never serialized, so there is one stored copy of each field and the
    /// projection cannot disagree with them. Null when the citation carries no pin
    /// (<see cref="ContentSha256"/> is null: a first-edition row or an invalid marker).
    /// The locator holds the offsets only (missing offsets read as 0); the page, region
    /// and section of the chunk's own <see cref="DocumentChunk.Locator"/> are not pinned.
    /// So for a located chunk this projection is <em>not</em> equal, as a record, to the
    /// chunk's <see cref="EvidenceIdentity"/> (nor to its <see cref="AuditEntry.RetrievedEvidence"/>
    /// entry): match a citation against evidence with <see cref="CitationEvidence.Pins"/>
    /// (storage key plus content hash), never with record equality.
    /// </summary>
    [JsonIgnore]
    public EvidenceIdentity? Evidence => ContentSha256 is { } sha
        ? new EvidenceIdentity(
            TenantId,
            DocumentId,
            DocumentVersion,
            sha,
            new EvidenceLocator(StartCharOffset ?? 0, EndCharOffset ?? 0),
            ChunkId,
            IndexGeneration)
        : null;

    /// <summary>The legacy upper-case label of <see cref="Status"/>, e.g. <c>"UNVERIFIED"</c>.</summary>
    public string Confidence => Status.ToLabel();
}

/// <summary>
/// Evidence pinning helpers: hash what was retrieved, and later compare a
/// citation's pin with the chunk as it is now.
/// </summary>
public static class CitationEvidence
{
    /// <summary>Lowercase hex SHA-256 of the UTF-8 bytes of <paramref name="text"/>; delegates to <see cref="ContentHash.Sha256Hex(string)"/>.</summary>
    public static string Sha256(string text) => ContentHash.Sha256Hex(text);

    /// <summary>
    /// True when <paramref name="citation"/> pins <paramref name="evidence"/>: the same
    /// <see cref="StorageKey"/> (tenant, chunk id, document version) and the same
    /// <see cref="EvidenceIdentity.ContentSha256"/>. Replay and audit code must match a
    /// citation against <see cref="AuditEntry.RetrievedEvidence"/> or a current row this
    /// way. Record equality with <see cref="Citation.Evidence"/> also compares the locator,
    /// whose page, region and section the citation does not pin, and the generation,
    /// which a re-embedding of the same version changes. False for an unpinned citation.
    /// </summary>
    public static bool Pins(Citation citation, EvidenceIdentity evidence)
    {
        ArgumentNullException.ThrowIfNull(citation);
        ArgumentNullException.ThrowIfNull(evidence);
        return citation.Evidence is { } pinned
            && pinned.StorageKey == evidence.StorageKey
            && string.Equals(pinned.ContentSha256, evidence.ContentSha256, StringComparison.Ordinal);
    }

    /// <summary>
    /// Re-check <paramref name="citation"/> against <paramref name="current"/>,
    /// the chunk as the store holds it now. Returns
    /// <see cref="CitationStatus.ChangedSinceAnswer"/> when the chunk is gone, its
    /// id differs, its text hash differs from the pinned
    /// <see cref="Citation.ContentSha256"/>, or, when the citation pins them, its
    /// tenant (another tenant's row under the same chunk id) or its document version
    /// differs (an ACL-only change is a new version with the same text). The
    /// generation is not compared: re-embedding the same version into a new
    /// generation is the same evidence. <see cref="CitationStatus.Unverified"/>
    /// when the citation carries no pin (nothing to compare, so nothing is
    /// proven); otherwise the citation's own status, unchanged.
    /// <see cref="CitationStatus.InvalidMarker"/> is returned as is.
    /// </summary>
    public static CitationStatus Check(Citation citation, DocumentChunk? current)
    {
        ArgumentNullException.ThrowIfNull(citation);
        if (citation.Status == CitationStatus.InvalidMarker)
        {
            return CitationStatus.InvalidMarker;
        }
        if (citation.ContentSha256 is not { } pinned)
        {
            return CitationStatus.Unverified;
        }
        if (current is null
            || !string.Equals(current.ChunkId, citation.ChunkId, StringComparison.Ordinal)
            || (citation.TenantId is { } tenant && !string.Equals(current.Metadata.TenantId, tenant, StringComparison.Ordinal))
            || (citation.DocumentVersion is { } version && !string.Equals(current.Metadata.DocumentVersion, version, StringComparison.Ordinal))
            || !string.Equals(Sha256(current.Text), pinned, StringComparison.Ordinal))
        {
            return CitationStatus.ChangedSinceAnswer;
        }
        return citation.Status;
    }
}
