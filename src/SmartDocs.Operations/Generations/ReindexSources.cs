using System.Runtime.CompilerServices;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;

namespace SmartDocs.Operations.Generations;

/// <summary>Reference: source readers for <see cref="ReindexCommands.BuildAsync"/>.</summary>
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
    public static async IAsyncEnumerable<BackfillDocument> FromDirectory(
        string directory,
        string tenantId,
        IChunker chunker,
        ParserIdentity parser,
        string? accessGroup = null,
        string confidentialityLevel = "Internal",
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(chunker);
        ArgumentNullException.ThrowIfNull(parser);
        ArgumentNullException.ThrowIfNull(confidentialityLevel);

        var files = Directory.EnumerateFiles(directory)
            .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();
        var silo = new DirectoryInfo(directory).Name;
        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
