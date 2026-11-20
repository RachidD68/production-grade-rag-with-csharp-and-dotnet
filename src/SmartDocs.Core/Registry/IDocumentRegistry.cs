using SmartDocs.Core.Documents;

namespace SmartDocs.Core.Registry;

/// <summary>
/// The read side of the document registry. Lock-free: many processes may read
/// while one writer appends.
/// </summary>
public interface IDocumentRegistryReader
{
    /// <summary>Whether the registry survives a restart.</summary>
    RegistryDurability Durability { get; }

    /// <summary>The record of <paramref name="key"/>, or <see langword="null"/> when there is none.</summary>
    Task<DocumentRecord?> GetAsync(DocumentKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// The published version of each key (<see langword="null"/> = none or tombstoned).
    /// One call per result page.
    /// </summary>
    Task<IReadOnlyDictionary<DocumentKey, string?>> GetPublishedVersionsAsync(
        IReadOnlyCollection<DocumentKey> keys,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The owning tenant of each storage key in <paramref name="indexGeneration"/>
    /// (<see langword="null"/> = unknown), read from the registry manifests, never from
    /// the vector-store payload. The independent ownership index behind TenantGuard. Batched.
    /// </summary>
    Task<IReadOnlyDictionary<StorageKey, string?>> GetOwnersAsync(
        string indexGeneration,
        IReadOnlyCollection<StorageKey> keys,
        CancellationToken cancellationToken = default);

    /// <summary>Every record in <paramref name="indexGeneration"/>, optionally for one tenant.</summary>
    IAsyncEnumerable<DocumentRecord> ListAsync(
        string indexGeneration,
        string? tenantId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The document registry: one record per (generation, tenant, document). Every write
/// is a compare-and-swap on <see cref="DocumentRecord.Revision"/>, where an expected
/// revision of 0 means "the record must not exist yet".
/// </summary>
public interface IDocumentRegistry : IDocumentRegistryReader
{
    /// <summary>
    /// Record a prepared revision. Refused with conflict <c>stale-sequence</c> when
    /// <c>prepared.Revision.SourceSequence</c> is not above <see cref="DocumentRecord.LastSourceSequence"/>.
    /// </summary>
    Task<RegistryWriteResult> RecordPreparedAsync(
        DocumentKey key,
        RevisionEntry prepared,
        long expectedRevision,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Record a revision of the same source event as a pending one, chunked to another version
    /// (a redelivered event after a chunker change). In one write, every
    /// <see cref="PublicationState.Prepared"/> or <see cref="PublicationState.Validated"/> revision
    /// at <c>prepared.Revision.SourceSequence</c> with another version becomes
    /// <see cref="PublicationState.Rejected"/> with reason <see cref="RejectionReasons.SupersededByRechunk"/>,
    /// and <paramref name="prepared"/> is recorded as prepared; when its version is the published
    /// one, nothing new is recorded. Refused with <c>stale-sequence</c> unless the sequence equals
    /// <see cref="DocumentRecord.LastSourceSequence"/>, such a pending revision exists, and no revision
    /// at that sequence was published.
    /// </summary>
    /// <remarks>
    /// Added in the second edition with a default body, so a registry written against the
    /// first-edition interface still compiles. The default throws
    /// <see cref="NotSupportedException"/>: such a registry cannot take a redelivered event that
    /// re-chunks to another version, and <c>DocumentPublicationService</c> surfaces that as the
    /// exception instead of silently recording a second pending revision. Before rethrowing, it
    /// deletes the re-chunked rows it had already upserted, so no unrecorded row is left in the
    /// store. Override it, in one
    /// atomic compare-and-swap like the other writes, to support re-chunked redeliveries;
    /// <see cref="InMemoryDocumentRegistry"/> and the file registry both do.
    /// </remarks>
    /// <exception cref="NotSupportedException">The registry does not override this member.</exception>
    Task<RegistryWriteResult> RecordRechunkedAsync(
        DocumentKey key,
        RevisionEntry prepared,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not implement {nameof(IDocumentRegistry)}.{nameof(RecordRechunkedAsync)}, so it cannot "
            + "record a redelivered event that was re-chunked to another version. Override the member to support re-chunked redeliveries.");

    /// <summary>Record that a sequence was seen without a new revision (unchanged fingerprint, a no-op).</summary>
    Task<RegistryWriteResult> AcknowledgeSequenceAsync(
        DocumentKey key,
        long sourceSequence,
        long expectedRevision,
        CancellationToken cancellationToken = default);

    /// <summary>Move one revision to <paramref name="state"/> (validate, reject, collect).</summary>
    Task<RegistryWriteResult> SetStateAsync(
        DocumentKey key,
        string version,
        PublicationState state,
        long expectedRevision,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>Publish a validated revision; the previous published revision becomes <see cref="PublicationState.Superseded"/>.</summary>
    Task<RegistryWriteResult> PublishAsync(
        DocumentKey key,
        string version,
        long expectedRevision,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete or erasure: the published revision becomes superseded, every prepared or validated
    /// revision becomes rejected (it can never publish after the tombstone), and
    /// <see cref="DocumentRecord.PublishedVersion"/> becomes null.
    /// </summary>
    Task<RegistryWriteResult> TombstoneAsync(
        DocumentKey key,
        long expectedRevision,
        CancellationToken cancellationToken = default);
}
