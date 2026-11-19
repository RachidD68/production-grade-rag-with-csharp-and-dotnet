using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;

namespace SmartDocs.Ingestion.Publication;

/// <summary>Reference (not printed): tuning for <see cref="DocumentPublicationService"/>.</summary>
public sealed record PublicationOptions
{
    /// <summary>
    /// How long superseded (and rejected or abandoned) rows stay before
    /// <see cref="DocumentPublicationService.CollectAsync"/> deletes them, so requests that
    /// started on the previous version can finish. Default 5 minutes.
    /// </summary>
    public TimeSpan CollectGracePeriod { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The most chunks one document may have; validation rejects more. Default 10,000.</summary>
    public int MaxChunksPerDocument { get; init; } = 10_000;
}

/// <summary>Reference (not printed): the result of <see cref="DocumentPublicationService.PrepareAsync"/>.</summary>
/// <param name="Key">The registry key.</param>
/// <param name="Revision">The revision that was prepared.</param>
/// <param name="Rows">The stamped, embedded rows written under their storage keys (empty for a no-op).</param>
/// <param name="RegistryRevision">The record revision after the prepare was recorded.</param>
/// <param name="IsNoOp">
/// True when the revision's fingerprint equals the published version: nothing was embedded
/// or written, and only the source sequence was recorded.
/// </param>
public sealed record PreparedDocument(
    DocumentKey Key,
    DocumentRevision Revision,
    IReadOnlyList<EmbeddedChunk> Rows,
    long RegistryRevision,
    bool IsNoOp);

/// <summary>Reference (not printed): the result of <see cref="DocumentPublicationService.ValidateAsync"/>.</summary>
/// <param name="IsValid">True when every check passed.</param>
/// <param name="Problems">One line per failed check.</param>
public sealed record ValidationReport(bool IsValid, IReadOnlyList<string> Problems);

/// <summary>Reference (not printed): the result of a publish or an unpublish.</summary>
/// <param name="Key">The registry key.</param>
/// <param name="PublishedVersion">The version readers now see; <see langword="null"/> after an unpublish.</param>
/// <param name="PreviousVersion">The version readers saw before.</param>
/// <param name="SupersededStorageKeys">The rows of the previous version, now awaiting collection.</param>
/// <param name="Unchanged">True when nothing changed (a no-op revision, or already unpublished).</param>
public sealed record PublishOutcome(
    DocumentKey Key,
    string? PublishedVersion,
    string? PreviousVersion,
    IReadOnlyList<StorageKey> SupersededStorageKeys,
    bool Unchanged);

/// <summary>Reference (not printed): the result of <see cref="DocumentPublicationService.CollectAsync"/>.</summary>
/// <param name="Key">The registry key.</param>
/// <param name="DeletedStorageKeys">The rows deleted from the generation's store.</param>
public sealed record CollectOutcome(DocumentKey Key, IReadOnlyList<StorageKey> DeletedStorageKeys);

/// <summary>
/// A revision arrived with a source sequence at or below the one the registry already
/// recorded for the document: a stale or duplicate event. The caller logs it and drops it.
/// </summary>
public sealed class StaleRevisionException : InvalidOperationException
{
    /// <summary>Create the exception.</summary>
    public StaleRevisionException(DocumentKey key, long sourceSequence, long lastSourceSequence)
        : base($"Revision {sourceSequence} of '{key.TenantId}/{key.DocumentId}' in '{key.IndexGeneration}' is stale: the registry has already seen sequence {lastSourceSequence}.")
    {
        Key = key;
        SourceSequence = sourceSequence;
        LastSourceSequence = lastSourceSequence;
    }

    /// <summary>The document.</summary>
    public DocumentKey Key { get; }

    /// <summary>The refused sequence.</summary>
    public long SourceSequence { get; }

    /// <summary>The sequence the registry had already recorded.</summary>
    public long LastSourceSequence { get; }
}
