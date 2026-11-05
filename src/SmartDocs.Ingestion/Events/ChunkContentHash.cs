using System.Security.Cryptography;
using System.Text;

namespace SmartDocs.Ingestion.Events;

/// <summary>
/// The content hash the re-ingest path records for every chunk it indexes: lower-case
/// hex SHA-256 over the UTF-8 bytes of <see cref="SmartDocs.Core.Documents.DocumentChunk.Text"/>.
/// </summary>
/// <remarks>
/// Positional chunk ids (<c>{DocumentId}#{ChunkIndex}</c>) stay resolvable across a
/// re-ingest, but the text under an id can change. Two chunks with the same id are the
/// same evidence only when their hashes are equal. Anything that pins evidence (a
/// citation, an audit record) should store this hash at retrieval time and compare it
/// later, rather than trusting the id alone.
/// </remarks>
public static class ChunkContentHash
{
    /// <summary>Compute the lower-case hex SHA-256 of <paramref name="text"/> (UTF-8).</summary>
    public static string Compute(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
