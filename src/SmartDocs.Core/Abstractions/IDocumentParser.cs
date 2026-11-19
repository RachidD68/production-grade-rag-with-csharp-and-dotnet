using SmartDocs.Core.Documents;

namespace SmartDocs.Core.Abstractions;

/// <summary>
/// The output of a parser: the document, its revision and the page map (one locator
/// per page, for paged sources; empty otherwise).
/// </summary>
/// <param name="Document">The parsed document.</param>
/// <param name="Revision">The revision the bytes represent.</param>
/// <param name="PageMap">Character ranges of each page, for paged sources.</param>
public sealed record ParsedDocument(Document Document, DocumentRevision Revision, IReadOnlyList<EvidenceLocator> PageMap);

/// <summary>
/// Turns source bytes into a <see cref="ParsedDocument"/> (Chapter 7). The parser's
/// <see cref="Identity"/> is part of the revision fingerprint, so a parser upgrade
/// produces a new document version.
/// </summary>
public interface IDocumentParser
{
    /// <summary>The parser's name and version.</summary>
    ParserIdentity Identity { get; }

    /// <summary>True when this parser handles <paramref name="sourceUri"/> / <paramref name="mediaType"/>.</summary>
    bool CanParse(string sourceUri, string? mediaType);

    /// <summary>Parse <paramref name="content"/> as one revision of a tenant's document.</summary>
    Task<ParsedDocument> ParseAsync(
        string tenantId,
        long sourceSequence,
        string sourceUri,
        Stream content,
        CancellationToken cancellationToken = default);
}
