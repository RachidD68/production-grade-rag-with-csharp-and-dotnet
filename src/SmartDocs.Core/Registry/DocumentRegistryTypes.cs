using SmartDocs.Core.Documents;

namespace SmartDocs.Core.Registry;

/// <summary>
/// The registry key of one document: a document id is unique only within a tenant,
/// and a registry entry is unique only within an index generation.
/// </summary>
/// <param name="IndexGeneration">The generation the document is indexed into.</param>
/// <param name="TenantId">The owning tenant.</param>
/// <param name="DocumentId">The document id.</param>
public readonly record struct DocumentKey(string IndexGeneration, string TenantId, string DocumentId);

/// <summary>
/// The document-scope lifecycle: prepare, validate, publish, collect. A superseded
/// revision never comes back (unlike a retired index generation, which can be rolled back).
/// </summary>
public enum PublicationState
{
    /// <summary>Rows written under their storage keys, invisible to readers.</summary>
    Prepared,

    /// <summary>The prepared rows passed validation.</summary>
    Validated,

    /// <summary>The revision readers see.</summary>
    Published,

    /// <summary>Replaced by a newer published revision (or tombstoned); rows await collection.</summary>
    Superseded,

    /// <summary>Rows deleted.</summary>
    Collected,

    /// <summary>Validation failed; rows await collection.</summary>
    Rejected,
}

/// <summary>Whether a registry survives a process restart.</summary>
public enum RegistryDurability
{
    /// <summary>In memory only: a restart forgets every record.</summary>
    Volatile,

    /// <summary>Persisted: a restart reloads every record.</summary>
    Durable,
}

/// <summary>One chunk of a revision, as written to the vector store.</summary>
/// <param name="ChunkId">The chunk id.</param>
/// <param name="StorageKey">The row's storage key.</param>
/// <param name="ContentSha256">SHA-256 of the chunk text.</param>
/// <param name="Locator">Where the chunk sits in the source.</param>
public sealed record ChunkManifestEntry(string ChunkId, StorageKey StorageKey, string ContentSha256, EvidenceLocator Locator);

/// <summary>One revision of a document with its publication state and chunk manifest.</summary>
/// <param name="Revision">The document revision.</param>
/// <param name="State">Where the revision is in the lifecycle.</param>
/// <param name="Chunks">Every row the revision wrote.</param>
/// <param name="StateChangedUtc">When <paramref name="State"/> was last set.</param>
/// <param name="RejectionReason">Why validation rejected the revision, when it did.</param>
public sealed record RevisionEntry(
    DocumentRevision Revision,
    PublicationState State,
    IReadOnlyList<ChunkManifestEntry> Chunks,
    DateTimeOffset StateChangedUtc,
    string? RejectionReason = null);

/// <summary>The <see cref="RevisionEntry.RejectionReason"/> values the registry itself writes.</summary>
public static class RejectionReasons
{
    /// <summary>
    /// A pending revision replaced by another version of the same source event (the event was
    /// redelivered and chunked differently, for example after a chunker change).
    /// </summary>
    public const string SupersededByRechunk = "superseded-by-rechunk";
}

/// <summary>Everything the registry knows about one document in one generation.</summary>
/// <param name="Key">The registry key.</param>
/// <param name="Revision">The record's compare-and-swap counter; 0 means the record does not exist.</param>
/// <param name="LastSourceSequence">The highest source sequence seen; older or equal events are stale.</param>
/// <param name="PublishedVersion">The version readers see; <see langword="null"/> when none or tombstoned.</param>
/// <param name="Tombstoned">True after a delete or an erasure.</param>
/// <param name="Revisions">Every revision not yet forgotten, oldest first.</param>
/// <param name="UpdatedUtc">When the record last changed.</param>
public sealed record DocumentRecord(
    DocumentKey Key,
    long Revision,
    long LastSourceSequence,
    string? PublishedVersion,
    bool Tombstoned,
    IReadOnlyList<RevisionEntry> Revisions,
    DateTimeOffset UpdatedUtc);

/// <summary>The outcome of a registry write.</summary>
/// <param name="Succeeded">True when the write was applied.</param>
/// <param name="Revision">The record revision after the write, or the current one when it was refused.</param>
/// <param name="Conflict">
/// Why the write was refused: <c>revision</c> (the expected revision is stale),
/// <c>stale-sequence</c>, <c>not-found</c>, <c>unknown-version</c>,
/// <c>not-validated</c>, <c>invalid-transition</c> or <c>version-published</c>.
/// </param>
public sealed record RegistryWriteResult(bool Succeeded, long Revision, string? Conflict = null);
