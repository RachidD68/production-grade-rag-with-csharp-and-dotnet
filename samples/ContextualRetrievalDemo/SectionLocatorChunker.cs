using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;

namespace RagInDotNet.Samples.ContextualRetrievalDemo;

/// <summary>
/// Wraps a chunker and stamps each chunk's <see cref="DocumentChunk.Locator"/>
/// with its offsets and its markdown section path, so passage-level qrels
/// (<c>documentId</c>, <c>sectionPath</c>) stay valid whatever the chunker.
/// </summary>
/// <remarks>
/// The section path is built from the <c>##</c> and <c>###</c> headings
/// (<c>Limits</c>, or <c>Limits/Hotels</c>); the <c>#</c> line is the document
/// title, not a section. A chunk belongs to the section in effect at its last
/// non-blank character, so a paragraph that follows its heading in a separate
/// chunk still gets that heading's path.
/// </remarks>
internal sealed class SectionLocatorChunker(IChunker inner) : IChunker
{
    private readonly IChunker _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public string Strategy => $"sections({_inner.Strategy})";

    public async IAsyncEnumerable<DocumentChunk> ChunkAsync(
        Document document,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var headings = Headings(document.Content);
        await foreach (var chunk in _inner.ChunkAsync(document, cancellationToken).ConfigureAwait(false))
        {
            yield return chunk with
            {
                Locator = new EvidenceLocator(
                    chunk.StartCharOffset, chunk.EndCharOffset,
                    SectionPath: SectionAt(headings, LastContentOffset(document.Content, chunk))),
            };
        }
    }

    /// <summary>Each heading line's offset and the section path it opens.</summary>
    internal static IReadOnlyList<(int Offset, string Path)> Headings(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var headings = new List<(int, string)>();
        string? h2 = null;
        int offset = 0;
        foreach (var line in content.Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                h2 = line[3..].Trim();
                headings.Add((offset, h2));
            }
            else if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                var h3 = line[4..].Trim();
                headings.Add((offset, h2 is null ? h3 : h2 + "/" + h3));
            }
            offset += line.Length + 1;
        }
        return headings;
    }

    private static int LastContentOffset(string content, DocumentChunk chunk)
    {
        int end = Math.Min(chunk.EndCharOffset, content.Length);
        while (end > chunk.StartCharOffset && char.IsWhiteSpace(content[end - 1]))
        {
            end--;
        }
        return Math.Max(end - 1, chunk.StartCharOffset);
    }

    private static string? SectionAt(IReadOnlyList<(int Offset, string Path)> headings, int offset)
    {
        string? path = null;
        foreach (var heading in headings)
        {
            if (heading.Offset > offset)
            {
                break;
            }
            path = heading.Path;
        }
        return path;
    }
}
