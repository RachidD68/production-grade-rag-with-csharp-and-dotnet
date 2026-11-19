namespace SmartDocs.Ingestion.Events;

/// <summary>
/// A change-feed event signaling that a document was created, edited, or deleted
/// and must be re-ingested (Ch 22). Carries the tenant for tenant-scoped handling
/// and a monotonically increasing <see cref="Version"/> for ordering: the re-ingest drops
/// any event whose version is at or below the source sequence the document registry
/// recorded for (generation, tenant, document). That makes out-of-order and duplicate
/// delivery safe; with a durable registry it stays safe across restarts. The event carries
/// no content: re-ingest always reads the document's current source, so a replayed old
/// event re-indexes current content, not old content.
/// </summary>
/// <param name="DocumentId">The id of the document that changed.</param>
/// <param name="TenantId">The tenant the document belongs to.</param>
/// <param name="Version">
/// The source's change number at the time of the change (the revision's
/// <c>SourceSequence</c>). Strictly increasing per (tenant, document); used for
/// sequence-guarded ordering. It is not the content version, which is a fingerprint.
/// </param>
public sealed record DocumentChanged(string DocumentId, string TenantId, long Version);
