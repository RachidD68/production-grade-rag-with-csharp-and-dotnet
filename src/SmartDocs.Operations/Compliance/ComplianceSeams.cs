using System.Collections.Concurrent;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// Read seam over the EU AI Act audit log. The Ch 24 <see cref="AuditLogger"/>
/// is write-only (it appends <see cref="AuditEntry"/> rows to an injected sink);
/// auditing a historical answer needs the inverse — fetch the row a given query
/// produced. In production this is a point read against the Cosmos container the
/// logger's sink writes to, keyed by query id. Offline we keep the rows in a
/// dictionary.
/// </summary>
public interface IAuditRecordStore
{
    /// <summary>
    /// Resolve the audit row recorded for <paramref name="queryId"/>, or
    /// <see langword="null"/> when no such row exists.
    /// </summary>
    Task<AuditEntry?> GetAsync(string queryId, CancellationToken cancellationToken = default);
}

/// <summary>
/// In-memory <see cref="IAuditRecordStore"/> for samples and tests. The
/// production adapter reads the same <see cref="AuditEntry"/> shape from the
/// Cosmos container the <see cref="AuditLogger"/> sink writes to.
/// </summary>
public sealed class InMemoryAuditRecordStore : IAuditRecordStore
{
    private readonly ConcurrentDictionary<string, AuditEntry> _rows = new(StringComparer.Ordinal);

    /// <summary>Record (or overwrite) the audit row for <paramref name="queryId"/>.</summary>
    public void Put(string queryId, AuditEntry entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        ArgumentNullException.ThrowIfNull(entry);
        _rows[queryId] = entry;
    }

    /// <summary>The placeholder that replaces redacted text.</summary>
    public const string RedactedText = "[redacted]";

    /// <summary>
    /// Redact every row about <paramref name="subjectId"/>: a row whose
    /// <see cref="AuditEntry.SubjectId"/> (the GDPR data subject) or
    /// <see cref="AuditEntry.UserId"/> (the authenticated principal, who is the data
    /// subject of their own questions) is that id. Query, response and citation claim
    /// text become <see cref="RedactedText"/>, citation titles are blanked, the section
    /// path of every <see cref="AuditEntry.RetrievedEvidence"/> locator is dropped (a
    /// document title or a section heading can name the subject), both ids are cleared,
    /// and the query, response and prompt hashes are dropped (a hash of a short query can
    /// be guessed back). Timestamps, tenant, retrieved chunk ids, the evidence identity
    /// (ids, versions, chunk-text hashes and offsets), citation targets and scores stay
    /// as the minimal record of system behaviour.
    /// Returns the number of rows redacted; a second call returns 0.
    /// </summary>
    public int RedactSubject(string subjectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        var redacted = 0;
        foreach (var (queryId, entry) in _rows)
        {
            if (!IsAbout(entry, subjectId))
            {
                continue;
            }
            var scrubbed = entry with
            {
                Query = RedactedText,
                Response = RedactedText,
                // A title or a section heading can name the subject: both go, the pin stays.
                Citations = [.. entry.Citations.Select(c => c with { ClaimText = RedactedText, Title = string.Empty })],
                RetrievedEvidence = entry.RetrievedEvidence is { } evidence
                    ? [.. evidence.Select(e => e with { Locator = e.Locator with { SectionPath = null } })]
                    : null,
                UserId = null,
                SubjectId = null,
                QuerySha256 = null,
                ResponseSha256 = null,
                PromptSha256 = null,
            };
            if (_rows.TryUpdate(queryId, scrubbed, entry))
            {
                redacted++;
            }
        }
        return redacted;
    }

    /// <summary>Count the rows still about <paramref name="subjectId"/> (as data subject or as principal).</summary>
    public int CountForSubject(string subjectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        return _rows.Values.Count(e => IsAbout(e, subjectId));
    }

    private static bool IsAbout(AuditEntry entry, string subjectId) =>
        string.Equals(entry.UserId, subjectId, StringComparison.Ordinal) ||
        string.Equals(entry.SubjectId, subjectId, StringComparison.Ordinal);

    public Task<AuditEntry?> GetAsync(string queryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        _rows.TryGetValue(queryId, out var entry);
        return Task.FromResult(entry);
    }
}

/// <summary>
/// By-id lookup over document metadata. <see cref="DocumentChunk.Metadata"/>
/// already denormalizes the parent <see cref="DocumentMetadata"/> onto every
/// chunk, so the auditor reads the source uri / modified-at straight off the
/// chunk; this seam exists for the cases that need the canonical document record
/// independent of any one chunk. Offline impl is a dictionary; production reads
/// the document container.
/// </summary>
public interface IDocumentMetadataStore
{
    /// <summary>
    /// Resolve the metadata for <paramref name="documentId"/>, or
    /// <see langword="null"/> when unknown.
    /// </summary>
    Task<DocumentMetadata?> GetAsync(string documentId, CancellationToken cancellationToken = default);
}

/// <summary>In-memory <see cref="IDocumentMetadataStore"/> for samples and tests.</summary>
public sealed class InMemoryDocumentMetadataStore : IDocumentMetadataStore
{
    private readonly ConcurrentDictionary<string, DocumentMetadata> _docs = new(StringComparer.Ordinal);

    /// <summary>Record (or overwrite) the metadata for its <see cref="DocumentMetadata.Id"/>.</summary>
    public void Put(DocumentMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        _docs[metadata.Id] = metadata;
    }

    /// <summary>
    /// Remove the record for <paramref name="documentId"/>; returns
    /// <see langword="false"/> when it was not present (the erasure path).
    /// </summary>
    public bool Remove(string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        return _docs.TryRemove(documentId, out _);
    }

    public Task<DocumentMetadata?> GetAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        _docs.TryGetValue(documentId, out var meta);
        return Task.FromResult(meta);
    }
}

/// <summary>
/// Maps a <see cref="DocumentMetadata"/> to the canonical source uri a citation
/// links back to. The default convention mirrors the MCP
/// <c>smartdocs://chunk/{id}</c> scheme used elsewhere in the book; production
/// can swap in a SharePoint / blob deep-link resolver.
/// </summary>
public static class SourceUriResolver
{
    /// <summary>Returns a stable <c>smartdocs://doc/{id}</c> uri for the document.</summary>
    public static string Resolve(DocumentMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return $"smartdocs://doc/{metadata.Id}";
    }
}
