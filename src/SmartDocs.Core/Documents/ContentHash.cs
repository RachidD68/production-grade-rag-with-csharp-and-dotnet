using System.Security.Cryptography;
using System.Text;

namespace SmartDocs.Core.Documents;

/// <summary>
/// The content hash used everywhere evidence is pinned: lower-case hex SHA-256.
/// <c>ChunkContentHash.Compute</c> (Ingestion) and <c>CitationEvidence.Sha256</c>
/// (Generation) delegate here.
/// </summary>
public static class ContentHash
{
    /// <summary>SHA-256 of the UTF-8 bytes of <paramref name="text"/>, lower-case hex.</summary>
    public static string Sha256Hex(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>SHA-256 of <paramref name="bytes"/>, lower-case hex.</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));
}
