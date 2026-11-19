namespace SmartDocs.Core.Documents;

/// <summary>
/// The parser that turned source bytes into text, by name and version. It is part
/// of a revision's fingerprint: a new parser version re-chunks the same bytes.
/// </summary>
/// <param name="Name">Stable parser name, e.g. <c>markdown-frontmatter</c> or <c>pdfpig-text</c>.</param>
/// <param name="Version">The parser's own version, e.g. <c>2.0.0</c>.</param>
public sealed record ParserIdentity(string Name, string Version);
