namespace SmartDocs.Core.Documents;

/// <summary>
/// A bounded slice of a <see cref="Document"/>'s text, ready to be embedded.
/// Carries enough provenance information to render a citation pointing back
/// at the source document.
/// </summary>
/// <param name="ChunkId">
/// Stable identifier of the form <c>{DocumentId}#{ChunkIndex}</c>.
/// </param>
/// <param name="DocumentId">The id of the parent <see cref="DocumentMetadata"/>.</param>
/// <param name="ChunkIndex">Zero-based ordinal of this chunk within the parent document.</param>
/// <param name="Text">The chunk's textual content.</param>
/// <param name="StartCharOffset">Inclusive UTF-16 character offset into the parent <see cref="Document.Content"/>.</param>
/// <param name="EndCharOffset">Exclusive UTF-16 character offset into the parent <see cref="Document.Content"/>.</param>
/// <param name="Metadata">A copy of the parent document's metadata, denormalized onto the chunk for filtering.</param>
public sealed record DocumentChunk(
    string ChunkId,
    string DocumentId,
    int ChunkIndex,
    string Text,
    int StartCharOffset,
    int EndCharOffset,
    DocumentMetadata Metadata)
{
    /// <summary>
    /// Optional provenance signature attached at ingest by IngestSanitizer;
    /// null until signed.
    /// </summary>
    public string? Provenance { get; init; }

    /// <summary>
    /// Where the chunk sits in its source: offsets plus, when the parser knows them,
    /// the page, a region on the page and the section path (Chapter 7).
    /// <see langword="null"/> means the offsets on the record are all there is.
    /// </summary>
    public EvidenceLocator? Locator { get; init; }

    /// <summary>
    /// The identity of the stored row:
    /// <c>new StorageKey(Metadata.TenantId, ChunkId, Metadata.DocumentVersion)</c>.
    /// Computed on every access, so a <c>with</c> copy never carries a stale key.
    /// </summary>
    public StorageKey StorageKey => new(Metadata.TenantId, ChunkId, Metadata.DocumentVersion);
}
