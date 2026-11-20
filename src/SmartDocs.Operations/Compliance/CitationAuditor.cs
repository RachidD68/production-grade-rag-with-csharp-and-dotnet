using SmartDocs.Core.Abstractions;
using SmartDocs.Generation.Citations;
using SmartDocs.Security.Abstractions;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// One link in the audit chain: a citation the answer made, resolved back to the
/// exact chunk it pointed at, with that chunk's provenance signature recomputed
/// and verified. The id types are the repo's real <see cref="string"/> chunk /
/// document ids (e.g. <c>"hr-001#0"</c>), not GUIDs.
/// </summary>
/// <param name="CitationN">The 1-based source number the answer cited (<c>[Source N]</c>).</param>
/// <param name="ChunkId">Stable id of the cited chunk.</param>
/// <param name="ChunkText">
/// The chunk's text as the store holds it <em>at audit time</em> (empty when the
/// chunk is gone, belongs to another tenant, or the marker was invalid). When <paramref name="Status"/> is
/// <see cref="CitationStatus.ChangedSinceAnswer"/> this is not the text the
/// answer saw; <paramref name="PinnedContentSha256"/> identifies that text.
/// </param>
/// <param name="DocumentId">Parent document id.</param>
/// <param name="SourceUri">Deep link back to the source document.</param>
/// <param name="ModifiedAt">The source document's last-modified date.</param>
/// <param name="ProvenanceSignature">The HMAC provenance signature recomputed over the current chunk (lowercase hex); empty when there is no chunk.</param>
/// <param name="SignatureValid">
/// <see langword="true"/> when the recomputed signature matches the one attached
/// at ingest <em>and</em> the chunk still matches the evidence pinned when the
/// answer was produced. Always <see langword="false"/> for an
/// <see cref="CitationStatus.InvalidMarker"/>, a missing chunk, or a
/// <see cref="CitationStatus.ChangedSinceAnswer"/> link: a re-ingest re-signs the
/// new text, so a valid HMAC alone does not prove the answer saw this text.
/// </param>
/// <param name="Status">
/// The link's status at audit time: <see cref="CitationStatus.InvalidMarker"/>
/// for a marker that pointed at no source, <see cref="CitationStatus.ChangedSinceAnswer"/>
/// when the chunk is gone, belongs to another tenant, or its text hash or document
/// version differs from the pinned one,
/// otherwise the status recorded with the citation (<see cref="CitationStatus.Unverified"/>
/// unless a verifier ran). See <see cref="CitationEvidence.Check"/>.
/// </param>
/// <param name="PinnedContentSha256">The chunk-text SHA-256 recorded with the answer; null for an unpinned (first-edition) citation.</param>
/// <param name="CurrentContentSha256">SHA-256 of the chunk text the store holds now; null when the chunk is gone or the marker was invalid.</param>
/// <param name="PinnedDocumentVersion">The document version recorded with the citation; null for an unstamped row.</param>
/// <param name="CurrentDocumentVersion">The document version of the chunk the store holds now; null when the chunk is gone or unstamped.</param>
/// <param name="PinnedIndexGeneration">The generation the cited row was read from when the answer was produced.</param>
/// <param name="CurrentIndexGeneration">The generation stamped on the chunk the store holds now.</param>
public sealed record ChainStep(
    int CitationN,
    string ChunkId,
    string ChunkText,
    string DocumentId,
    string SourceUri,
    DateTimeOffset ModifiedAt,
    string ProvenanceSignature,
    bool SignatureValid,
    CitationStatus Status = CitationStatus.Unverified,
    string? PinnedContentSha256 = null,
    string? CurrentContentSha256 = null,
    string? PinnedDocumentVersion = null,
    string? CurrentDocumentVersion = null,
    string? PinnedIndexGeneration = null,
    string? CurrentIndexGeneration = null)
{
    /// <summary>
    /// True when both generations are known and differ: the cited version was re-embedded
    /// into another generation since the answer. That alone does not change the evidence,
    /// so it does not change <see cref="Status"/> or <see cref="SignatureValid"/>; it is
    /// reported so an auditor can tell which index served the answer.
    /// </summary>
    public bool GenerationChanged =>
        PinnedIndexGeneration is not null
        && CurrentIndexGeneration is not null
        && !string.Equals(PinnedIndexGeneration, CurrentIndexGeneration, StringComparison.Ordinal);
}

/// <summary>
/// The full, court-acceptable trace for one historical answer: the query id, the
/// answer text, and one <see cref="ChainStep"/> per citation, each carrying its
/// provenance-signature check and its evidence status.
/// </summary>
public sealed record AuditTrace(
    string QueryId,
    string Answer,
    IReadOnlyList<ChainStep> Chain);

/// <summary>
/// Traces a historical answer back through its citation chain to the source
/// chunks and proves each link. For a recorded query it pulls the
/// <see cref="AuditEntry"/> (query, answer, citations), resolves every cited
/// chunk by id, recomputes that chunk's provenance signature with the Ch 23
/// <see cref="IProvenanceSigner"/>, and compares it against the signature
/// attached at ingest. A mismatch (or a missing signature) flags the link as
/// tampered — the answer cited a chunk whose text no longer matches what the
/// trusted ingest path admitted.
/// <para>
/// The HMAC proves only "the trusted ingest path wrote this text", and a
/// re-ingest re-signs new text under the same positional chunk id. So when the
/// recorded citation carries an evidence pin (<see cref="Citation.ContentSha256"/>,
/// written by <see cref="CitationPipeline.ExtractCitations"/>), the auditor also
/// compares it with the current chunk and reports
/// <see cref="CitationStatus.ChangedSinceAnswer"/> (with both hashes, and
/// <c>SignatureValid = false</c>) when they differ. It compares the document
/// version too (an ACL-only change republishes the same text as a new version),
/// and reports the generation the answer read next to the current one
/// (<see cref="ChainStep.GenerationChanged"/>) without treating a re-embedding of the
/// same version as changed evidence. The chunk lookup is by id only, so a row of
/// another tenant under the cited id is traced as gone: its text, signature and
/// stamps are never shown. The tenant checked is the citation's
/// <see cref="Citation.TenantId"/>, or the audit row's <see cref="AuditEntry.TenantId"/>
/// for a first-edition citation that carries none; with neither, no tenant check is
/// possible. When both are set and disagree, the link is traced as gone: a citation
/// stamped with another tenant than its audit row is not trusted to name the evidence.
/// The canonical document record is likewise used only when its tenant is
/// the chunk's; otherwise the chunk's own metadata supplies the source uri and date.
/// Known limit: when the id-only lookup returns another tenant's row although the
/// caller's own row still exists, the link is reported as gone (a false
/// <see cref="CitationStatus.ChangedSinceAnswer"/>); closing it needs a
/// <see cref="Core.Documents.StorageKey"/>-aware lookup. Invalid markers are traced
/// as <see cref="CitationStatus.InvalidMarker"/> without a lookup. The audit
/// store holds the hash, not the text the answer saw; a trace cannot show that
/// text once the chunk was re-ingested.
/// </para>
/// </summary>
public sealed class CitationAuditor
{
    private readonly IAuditRecordStore _audit;
    private readonly IChunkLookup _chunks;
    private readonly IDocumentMetadataStore _documents;
    private readonly IProvenanceSigner _signer;

    public CitationAuditor(
        IAuditRecordStore audit,
        IChunkLookup chunks,
        IDocumentMetadataStore documents,
        IProvenanceSigner signer)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(signer);
        _audit = audit;
        _chunks = chunks;
        _documents = documents;
        _signer = signer;
    }

    /// <summary>
    /// Build the <see cref="AuditTrace"/> for the recorded answer to
    /// <paramref name="queryId"/>.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No audit row exists for the query id.</exception>
    public async Task<AuditTrace> TraceAsync(string queryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);

        var entry = await _audit.GetAsync(queryId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"No audit record for query id '{queryId}'.");

        var steps = new List<ChainStep>(entry.Citations.Count);
        foreach (var citation in entry.Citations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            steps.Add(await BuildStepAsync(citation, entry.TenantId, cancellationToken).ConfigureAwait(false));
        }

        return new AuditTrace(queryId, entry.Response, steps);
    }

    private async Task<ChainStep> BuildStepAsync(Citation citation, string? rowTenant, CancellationToken cancellationToken)
    {
        if (citation.Status == CitationStatus.InvalidMarker || string.IsNullOrWhiteSpace(citation.ChunkId))
        {
            // The answer cited a source number that was not in its context (a
            // hallucinated marker). There is no chunk to resolve; record the link
            // as invalid instead of looking up an empty id.
            return new ChainStep(
                CitationN: citation.SourceIndex,
                ChunkId: citation.ChunkId,
                ChunkText: string.Empty,
                DocumentId: citation.DocumentId,
                SourceUri: string.Empty,
                ModifiedAt: default,
                ProvenanceSignature: string.Empty,
                SignatureValid: false,
                Status: CitationStatus.InvalidMarker,
                PinnedContentSha256: citation.ContentSha256,
                PinnedDocumentVersion: citation.DocumentVersion,
                PinnedIndexGeneration: citation.IndexGeneration);
        }

        var chunk = await _chunks.GetByIdAsync(citation.ChunkId, cancellationToken).ConfigureAwait(false);
        if (chunk is not null
            && citation.TenantId is { } citedTenant
            && rowTenant is not null
            && !string.Equals(citedTenant, rowTenant, StringComparison.Ordinal))
        {
            // The citation and its audit row name different tenants. Neither stamp can be
            // trusted over the other, and the row's reader must not see another tenant's
            // chunk: treat the evidence as gone.
            chunk = null;
        }
        if (chunk is not null
            && (citation.TenantId ?? rowTenant) is { } tenant
            && !string.Equals(chunk.Metadata.TenantId, tenant, StringComparison.Ordinal))
        {
            // Another tenant owns a row under the same positional id. It is not the
            // evidence the answer saw, and it must not be disclosed: treat it as gone.
            chunk = null;
        }
        if (chunk is null)
        {
            // The cited chunk is gone (erased, or never existed). Record the gap
            // explicitly rather than dropping the link.
            return new ChainStep(
                CitationN: citation.SourceIndex,
                ChunkId: citation.ChunkId,
                ChunkText: string.Empty,
                DocumentId: citation.DocumentId,
                SourceUri: $"smartdocs://doc/{citation.DocumentId}",
                ModifiedAt: default,
                ProvenanceSignature: string.Empty,
                SignatureValid: false,
                Status: CitationStatus.ChangedSinceAnswer,
                PinnedContentSha256: citation.ContentSha256,
                PinnedDocumentVersion: citation.DocumentVersion,
                PinnedIndexGeneration: citation.IndexGeneration);
        }

        // Prefer the canonical document record for the modified-at / source uri,
        // falling back to the metadata denormalized onto the chunk. The record store is
        // keyed by document id only, so another tenant's record under the same id is
        // ignored: it must not supply this trace's source uri or date.
        var canonical = await _documents.GetAsync(chunk.DocumentId, cancellationToken).ConfigureAwait(false);
        var doc = canonical is not null
            && string.Equals(canonical.TenantId, chunk.Metadata.TenantId, StringComparison.Ordinal)
                ? canonical
                : chunk.Metadata;
        var sourceUri = SourceUriResolver.Resolve(doc);
        var modifiedAt = new DateTimeOffset(doc.LastModified.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        // Positional ids survive a re-ingest even when the text under them
        // changes, and the trusted ingest path re-signs the new text — so the
        // HMAC alone cannot tell "same evidence" from "re-ingested". Compare the
        // evidence pinned with the answer against the chunk as it is now.
        // An unpinned (first-edition) citation keeps its recorded status.
        var status = citation.ContentSha256 is null
            ? citation.Status
            : CitationEvidence.Check(citation, chunk);

        var recomputed = _signer.Sign(chunk);
        var valid = status != CitationStatus.ChangedSinceAnswer
            && chunk.Provenance is { } attached
            && CryptographicEquals(attached, recomputed);

        return new ChainStep(
            CitationN: citation.SourceIndex,
            ChunkId: chunk.ChunkId,
            ChunkText: chunk.Text,
            DocumentId: chunk.DocumentId,
            SourceUri: sourceUri,
            ModifiedAt: modifiedAt,
            ProvenanceSignature: recomputed,
            SignatureValid: valid,
            Status: status,
            PinnedContentSha256: citation.ContentSha256,
            CurrentContentSha256: CitationEvidence.Sha256(chunk.Text),
            PinnedDocumentVersion: citation.DocumentVersion,
            CurrentDocumentVersion: chunk.Metadata.DocumentVersion,
            PinnedIndexGeneration: citation.IndexGeneration,
            CurrentIndexGeneration: chunk.Metadata.IndexGeneration);
    }

    private static bool CryptographicEquals(string a, string b) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(a),
            System.Text.Encoding.UTF8.GetBytes(b));
}
