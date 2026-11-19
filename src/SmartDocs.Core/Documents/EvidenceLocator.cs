namespace SmartDocs.Core.Documents;

/// <summary>
/// A rectangle on a page, normalized to 0..1 with the origin at the top-left corner,
/// so it survives a change of rendering resolution.
/// </summary>
/// <param name="X">Left edge, 0..1 of the page width.</param>
/// <param name="Y">Top edge, 0..1 of the page height.</param>
/// <param name="Width">Width, 0..1 of the page width.</param>
/// <param name="Height">Height, 0..1 of the page height.</param>
public sealed record RegionBox(double X, double Y, double Width, double Height);

/// <summary>
/// Where a piece of evidence sits in its source document: character offsets always,
/// and the page, the region on the page and the section path when the parser knows
/// them (Chapter 7).
/// </summary>
/// <param name="StartCharOffset">Inclusive UTF-16 offset into the document content.</param>
/// <param name="EndCharOffset">Exclusive UTF-16 offset into the document content.</param>
/// <param name="PageNumber">1-based page number, for paged sources.</param>
/// <param name="Region">The region on <paramref name="PageNumber"/>, when known.</param>
/// <param name="SectionPath">Heading path such as <c>Leave/Remote work</c>, when known.</param>
public sealed record EvidenceLocator(
    int StartCharOffset,
    int EndCharOffset,
    int? PageNumber = null,
    RegionBox? Region = null,
    string? SectionPath = null);
