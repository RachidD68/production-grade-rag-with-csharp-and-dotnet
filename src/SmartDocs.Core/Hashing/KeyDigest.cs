using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SmartDocs.Core.Hashing;

/// <summary>
/// The one digest every SmartDocs key is built with: lower-case hex SHA-256 of the
/// length-prefixed concatenation of the parts. Cache keys, partition keys, ACL
/// policy versions, revision fingerprints and stamped storage keys all use it.
/// </summary>
/// <remarks>
/// Each part is written as <c>{length}:{part}|</c>. The length prefix makes the
/// encoding injective: no choice of values (one containing <c>|</c>, <c>:</c>,
/// <c>/</c> or <c>@</c>, say) can make two different tuples produce the same
/// digest input.
/// </remarks>
public static class KeyDigest
{
    /// <summary>Lower-case hex SHA-256 of the length-prefixed <paramref name="parts"/>.</summary>
    public static string Of(params string[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var builder = new StringBuilder();
        foreach (var part in parts)
        {
            ArgumentNullException.ThrowIfNull(part, nameof(parts));
            builder.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part).Append('|');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }
}
