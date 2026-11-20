namespace SmartDocs.Core.Documents;

/// <summary>
/// Structured metadata that travels with every <see cref="Document"/> and
/// <see cref="DocumentChunk"/> through the pipeline. The schema matches the
/// YAML front-matter emitted by <c>tools/generate-dataset</c> and is the
/// foundation for Chapter 11 (Metadata Filtering and Query Construction).
/// </summary>
/// <param name="Id">Stable, dataset-unique identifier (e.g. <c>hr-001</c>).</param>
/// <param name="Silo">One of: hr-policies, technical-docs, financial-reports, legal-contracts, product-catalog, release-notes-tickets.</param>
/// <param name="Department">HR, Engineering, Finance, Legal, Product.</param>
/// <param name="Office">Montreal, Paris, Casablanca.</param>
/// <param name="ConfidentialityLevel">Public, Internal, Restricted, Confidential.</param>
/// <param name="DocumentType">Policy, ADR, Runbook, Reference, Report, Contract, Specification, ReleaseNote, Ticket.</param>
/// <param name="FiscalYear">Year of last revision; matches the document's content.</param>
/// <param name="Author">Free-text author name as it appears in front-matter.</param>
/// <param name="LastModified">Date of the last revision.</param>
/// <param name="Title">Human-readable title (matches the H1 in the document body).</param>
/// <remarks>
/// The four row stamps (<see cref="TenantId"/>, <see cref="AccessGroup"/>,
/// <see cref="DocumentVersion"/>, <see cref="IndexGeneration"/>) are init-only and
/// optional, so every existing <c>new DocumentMetadata(...)</c> call keeps compiling
/// and an unstamped row behaves exactly as before. They live here, not on the chunk,
/// because only <see cref="DocumentMetadata"/> members can be pre-filtered by the
/// Qdrant, Azure AI Search and pgvector filter compilers.
/// <para>
/// A blank (empty or whitespace) <see cref="TenantId"/> or <see cref="DocumentVersion"/> is
/// stored as <see langword="null"/>. Store payloads can carry <c>tenant_id: ""</c> (an unset
/// Qdrant payload field, an empty Azure AI Search or Postgres column), and
/// <see cref="StorageKey"/> refuses a blank tenant or version, so
/// <see cref="DocumentChunk.StorageKey"/> would otherwise throw on every read of such a row.
/// Both read like a missing stamp, and both fail closed: a <c>RetrievalContext</c> denies a
/// row without a tenant as unknown ownership, and the disclosure guard denies a row without a
/// version as unpublished.
/// </para>
/// <para>
/// <see cref="AccessGroup"/> and <see cref="IndexGeneration"/> are kept as given. They do not
/// feed <see cref="StorageKey"/>, and a missing access group means "every member of the
/// tenant": a blank one is a group no caller holds, so it stays denied rather than becoming
/// tenant-public.
/// </para>
/// </remarks>
public sealed record DocumentMetadata(
    string Id,
    string Silo,
    string Department,
    string Office,
    string ConfidentialityLevel,
    string DocumentType,
    int FiscalYear,
    string Author,
    DateOnly LastModified,
    string Title)
{
    /// <summary>
    /// The owning tenant. <see langword="null"/> means unknown ownership, which is
    /// denied under a <c>RetrievalContext</c>.
    /// </summary>
    public string? TenantId { get; init => field = NullIfBlank(value); }

    /// <summary>
    /// The single ACL grant a caller needs to see the row. <see langword="null"/>
    /// means every member of the tenant (within their clearance).
    /// </summary>
    public string? AccessGroup { get; init; }

    /// <summary>The <see cref="DocumentRevision.Version"/> of the indexed revision.</summary>
    public string? DocumentVersion { get; init => field = NullIfBlank(value); }

    /// <summary>
    /// The index generation the row was written into. An evidence and audit stamp:
    /// readers are pinned to a generation's physical index, so it is never filtered on.
    /// </summary>
    public string? IndexGeneration { get; init; }

    // A blank tenant or version would make StorageKey throw; never widen AccessGroup this way.
    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
