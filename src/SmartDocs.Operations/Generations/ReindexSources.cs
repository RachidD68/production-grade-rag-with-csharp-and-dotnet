using System.Runtime.CompilerServices;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;

namespace SmartDocs.Operations.Generations;

/// <summary>Reference: source readers for a <c>build</c> (<see cref="ReindexSourceReader"/>).</summary>
/// <remarks>
/// The parser names the directory reader knows, and the file extensions each one reads:
/// <c>plain-text</c> reads <c>*.txt</c> and <c>*.md</c>; any <c>markdown*</c> name (for
/// example <c>markdown</c> or <c>markdown-frontmatter</c>) reads <c>*.md</c>. A file is
/// stamped with the FIRST parser of the spec's list that reads its extension; a file no
/// listed parser reads is not part of the source.
/// </remarks>
public static class ReindexSources
{
    private static readonly string[] Extensions = [".md", ".txt"];

    /// <summary>
    /// Every <c>*.md</c> and <c>*.txt</c> file at the top of <paramref name="directory"/>, in
    /// ordinal name order, as one document revision each: the file name without its
    /// extension is the document id, the file's last-write time (UTC ticks) is the source
    /// sequence, and <see cref="RevisionFingerprint.VersionOf"/> over the raw bytes, the
    /// parser and the ACL stamps is the version.
    /// </summary>
    /// <param name="directory">The source folder.</param>
    /// <param name="tenantId">The owning tenant of every document.</param>
    /// <param name="chunker">Splits each file into chunks (<c>{documentId}#{n}</c>).</param>
    /// <param name="parser">The parser identity recorded on every revision.</param>
    /// <param name="accessGroup">The ACL grant stamped on every row; <see langword="null"/> for every tenant member.</param>
    /// <param name="confidentialityLevel">The confidentiality level stamped on every row.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static IAsyncEnumerable<BackfillDocument> FromDirectory(
        string directory,
        string tenantId,
        IChunker chunker,
        ParserIdentity parser,
        string? accessGroup = null,
        string confidentialityLevel = "Internal",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parser);
        Check(directory, tenantId, chunker, confidentialityLevel);
        return ReadAsync(directory, tenantId, chunker, _ => parser, accessGroup, confidentialityLevel, cancellationToken);
    }

    /// <summary>
    /// Like <see cref="FromDirectory(string, string, IChunker, ParserIdentity, string?, string, CancellationToken)"/>,
    /// but each file is stamped with the first of <paramref name="parsers"/> (a generation
    /// spec's <see cref="IndexGenerationSpec.Parsers"/>) that reads its extension.
    /// </summary>
    /// <param name="directory">The source folder.</param>
    /// <param name="tenantId">The owning tenant of every document.</param>
    /// <param name="chunker">Splits each file into chunks (<c>{documentId}#{n}</c>).</param>
    /// <param name="parsers">The spec's parsers, in order of preference.</param>
    /// <param name="accessGroup">The ACL grant stamped on every row; <see langword="null"/> for every tenant member.</param>
    /// <param name="confidentialityLevel">The confidentiality level stamped on every row.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">
    /// The list is empty, or names a parser this reader does not know (thrown at once, before any file is read).
    /// </exception>
    public static IAsyncEnumerable<BackfillDocument> FromDirectory(
        string directory,
        string tenantId,
        IChunker chunker,
        IReadOnlyList<ParserIdentity> parsers,
        string? accessGroup = null,
        string confidentialityLevel = "Internal",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parsers);
        Check(directory, tenantId, chunker, confidentialityLevel);
        if (parsers.Count == 0)
        {
            throw new InvalidOperationException("The generation spec lists no parser: the directory source has nothing to read the files with.");
        }
        var byParser = parsers.Select(p => (Parser: p, Extensions: ExtensionsOf(p))).ToList();
        return ReadAsync(
            directory, tenantId, chunker,
            extension => byParser.FirstOrDefault(p => p.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)).Parser,
            accessGroup, confidentialityLevel, cancellationToken);
    }

    private static void Check(string directory, string tenantId, IChunker chunker, string confidentialityLevel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(chunker);
        ArgumentNullException.ThrowIfNull(confidentialityLevel);
    }

    private static string[] ExtensionsOf(ParserIdentity parser) => parser.Name switch
    {
        "plain-text" => [".txt", ".md"],
        _ when parser.Name.StartsWith("markdown", StringComparison.Ordinal) => [".md"],
        _ => throw new InvalidOperationException(
            $"The directory source has no parser '{parser.Name}' (version {parser.Version}); it reads plain-text (*.txt, *.md) and markdown* (*.md)."),
    };

    private static async IAsyncEnumerable<BackfillDocument> ReadAsync(
        string directory,
        string tenantId,
        IChunker chunker,
        Func<string, ParserIdentity?> parserFor,
        string? accessGroup,
        string confidentialityLevel,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var files = Directory.EnumerateFiles(directory)
            .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Select(f => (Path: f, Parser: parserFor(Path.GetExtension(f))))
            .Where(f => f.Parser is not null)
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();
        var silo = new DirectoryInfo(directory).Name;
        foreach (var (path, found) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parser = found!;
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            var written = File.GetLastWriteTimeUtc(path);
            var id = Path.GetFileNameWithoutExtension(path);
            var sha = ContentHash.Sha256Hex(bytes);
            var revision = new DocumentRevision(
                tenantId, id, written.Ticks,
                RevisionFingerprint.VersionOf(sha, parser, tenantId, accessGroup, confidentialityLevel),
                sha, new Uri(Path.GetFullPath(path)).AbsoluteUri, parser, accessGroup, confidentialityLevel,
                new DateTimeOffset(written, TimeSpan.Zero));
            var metadata = new DocumentMetadata(
                id, silo, "Unknown", "Unknown", confidentialityLevel, "Document", written.Year, "unknown", DateOnly.FromDateTime(written), id);

            List<DocumentChunk> chunks = [];
            await foreach (var chunk in chunker.ChunkAsync(new Document(metadata, text, path), cancellationToken).ConfigureAwait(false))
            {
                chunks.Add(chunk);
            }
            yield return new BackfillDocument(revision, chunks);
        }
    }
}
