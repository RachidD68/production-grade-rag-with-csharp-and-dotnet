using System.Text.RegularExpressions;

namespace SmartDocs.Core.Offline;

/// <summary>
/// The tiny, deterministic text helpers shared by the offline clients:
/// content-word extraction and citation-marker stripping. A copy of the eval
/// runner's helpers (same word and citation rules), so the offline gate's
/// baseline does not move when the runner switches to the Core clients.
/// </summary>
internal static partial class TextTokens
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "you", "your", "per", "with", "from", "into", "this", "that",
        "how", "what", "when", "where", "who", "which", "can", "does", "get", "has", "have",
        "much", "many", "each", "any", "our", "its", "was", "were", "will", "not",
    };

    /// <summary>
    /// Lower-cased words of three or more characters that are not stop words.
    /// Citation markers such as <c>[Source 2]</c> are removed first so they never
    /// count as evidence.
    /// </summary>
    public static HashSet<string> ContentWords(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in WordRegex().Matches(StripCitations(text).ToLowerInvariant()))
        {
            if (m.Value.Length > 2 && !StopWords.Contains(m.Value))
            {
                words.Add(m.Value);
            }
        }
        return words;
    }

    /// <summary>Remove <c>[Source N]</c> markers.</summary>
    public static string StripCitations(string text) => CitationRegex().Replace(text, " ");

    /// <summary>The 1-based source numbers cited in <paramref name="text"/>, in order of first appearance.</summary>
    public static IReadOnlyList<int> CitedSources(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var cited = new List<int>();
        foreach (Match m in CitationRegex().Matches(text))
        {
            var n = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (!cited.Contains(n))
            {
                cited.Add(n);
            }
        }
        return cited;
    }

    [GeneratedRegex(@"[a-z0-9]+(?:-[a-z0-9]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"\[Source (\d{1,4})\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationRegex();
}
