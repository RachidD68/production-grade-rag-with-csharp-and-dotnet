namespace SmartDocs.Core.Documents;

/// <summary>
/// What a citation, a cache entry or an audit row pins: enough to prove later that
/// the evidence shown is the evidence that was retrieved.
/// </summary>
/// <param name="TenantId">The owning tenant; <see langword="null"/> for an unstamped row.</param>
/// <param name="DocumentId">The source document.</param>
/// <param name="DocumentVersion">The document version the row was indexed from.</param>
/// <param name="ContentSha256">SHA-256 of the <em>chunk</em> text placed in the prompt.</param>
/// <param name="Locator">Where the chunk sits in the source.</param>
/// <param name="ChunkId">The chunk id.</param>
/// <param name="IndexGeneration">The generation the row was read from.</param>
public sealed record EvidenceIdentity(
    string? TenantId,
    string DocumentId,
    string? DocumentVersion,
    string ContentSha256,
    EvidenceLocator Locator,
    string ChunkId,
    string? IndexGeneration)
{
    /// <summary><c>new StorageKey(TenantId, ChunkId, DocumentVersion)</c>.</summary>
    public StorageKey StorageKey => new(TenantId, ChunkId, DocumentVersion);

    /// <summary>
    /// The identity of <paramref name="chunk"/>: its stamps, the hash of its text
    /// (computed now, never cached on the chunk) and its locator, falling back to the
    /// chunk's offsets.
    /// </summary>
    public static EvidenceIdentity From(DocumentChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        return new EvidenceIdentity(
            chunk.Metadata.TenantId,
            chunk.DocumentId,
            chunk.Metadata.DocumentVersion,
            ContentHash.Sha256Hex(chunk.Text),
            chunk.Locator ?? new EvidenceLocator(chunk.StartCharOffset, chunk.EndCharOffset),
            chunk.ChunkId,
            chunk.Metadata.IndexGeneration);
    }
}

/// <summary>Shorthands for <see cref="EvidenceIdentity.From"/>.</summary>
public static class EvidenceIdentityExtensions
{
    /// <summary>The evidence identity of <paramref name="chunk"/>.</summary>
    public static EvidenceIdentity ToEvidence(this DocumentChunk chunk) => EvidenceIdentity.From(chunk);

    /// <summary>The evidence identity of the chunk inside <paramref name="result"/>.</summary>
    public static EvidenceIdentity ToEvidence(this RetrievalResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return EvidenceIdentity.From(result.Chunk);
    }
}
