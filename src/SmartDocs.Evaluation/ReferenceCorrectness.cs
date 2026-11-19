using System.Globalization;
using System.Text.RegularExpressions;

namespace SmartDocs.Evaluation;

/// <summary>A number stated in a text, with the words that follow it (its unit, roughly).</summary>
/// <param name="Value">The numeric value: digits and number words are both read ("twenty" = 20, "$1,500" = 1500).</param>
/// <param name="Context">
/// Up to three normalized content words that follow the number in the same clause
/// ("twenty paid vacation days" → paid, vacation, day). Two quantities are about
/// the same thing when their contexts share a word.
/// </param>
/// <param name="Clause">
/// The other content words of the number's clause, units and the number itself
/// excluded ("submit the form within 3 days" gives submit, form). Used only when
/// the contexts share nothing but a unit word such as "day".
/// </param>
public sealed record Quantity(decimal Value, IReadOnlySet<string> Context, IReadOnlySet<string> Clause)
{
    /// <summary>The value in invariant form, e.g. <c>1500</c>.</summary>
    public string Display => ReferenceCorrectness.Canonical(Value);
}

/// <summary>How well an answer agrees with a reference answer.</summary>
/// <param name="TokenF1">Token-level F1 between the normalized answer and reference, in [0, 1].</param>
/// <param name="NumbersConsistent">
/// <see langword="false"/> when the answer states a number that contradicts a
/// number the reference states about the same thing.
/// </param>
/// <param name="Contradictions">One human-readable line per contradicting number.</param>
public sealed record CorrectnessAssessment(double TokenF1, bool NumbersConsistent, IReadOnlyList<string> Contradictions)
{
    /// <summary>The correctness score: <see cref="TokenF1"/>, or 0 when a number contradicts the reference.</summary>
    public double Score => NumbersConsistent ? TokenF1 : 0.0;
}

/// <summary>
/// A deterministic, offline reference-correctness check: does the generated
/// answer say what the hand-written reference answer says?
/// </summary>
/// <remarks>
/// <para>Two parts, both computed on the same normalized tokens (lower-cased,
/// punctuation, articles and <c>[Source N]</c>-style markers removed, every
/// number — digits or words — rewritten to one canonical token, so
/// <c>"$1,500"</c> and <c>"fifteen hundred dollars"</c> agree):</para>
/// <list type="number">
///   <item><b>Token F1</b> (SQuAD style): the harmonic mean of the share of answer
///   tokens found in the reference and the share of reference tokens found in
///   the answer, counting repeated tokens.</item>
///   <item><b>Number consistency</b>: every number the answer states is paired
///   with the reference numbers whose following words overlap with its own
///   ("thirty days" with "twenty days"). When the only shared word is a bare
///   unit ("day", "week", "dollar"...), the two clauses must also share another
///   content word, unless one of them has none: "submit the form within 3 days"
///   is not compared with "twenty paid vacation days". If there are comparable
///   reference numbers and none has the same value, the answer contradicts the
///   reference and the score is 0, however many words match. Numbers the
///   reference says nothing comparable about are not judged. "One" used as a
///   pronoun ("no one", "any one", "one of") is a word, not a number.</item>
/// </list>
/// <para>Known limit (a false negative): an answer number is cleared by
/// <em>any</em> comparable reference number with the same value, even one the
/// reference states about something else. Against "twenty paid vacation days;
/// up to thirty days total with carry-over", the answer "you get thirty days"
/// passes. The check catches a quantity the reference never states, not every
/// misattributed one.</para>
/// <para>Word overlap with the <em>sources</em> (faithfulness) cannot see a wrong
/// quantity: "thirty paid vacation days" shares every word but one with a
/// passage that says twenty. This check compares against the reference instead,
/// and treats numbers as facts rather than as one token among many. It is a
/// stand-in for a model-graded equivalence check, not a replacement.</para>
/// </remarks>
public static partial class ReferenceCorrectness
{
    private const int ContextWindow = 3;

    private static readonly HashSet<string> Articles = new(StringComparer.Ordinal) { "a", "an", "the" };

    private static readonly HashSet<string> ContextFillers = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "per", "to", "and", "or", "in", "on", "at", "for", "each", "every",
        "up", "than", "plus", "by", "with", "is", "are", "be", "within", "before", "after", "from",
        "into", "until", "about", "over", "under", "least", "most",
    };

    private static readonly Dictionary<string, int> Units = new(StringComparer.Ordinal)
    {
        ["zero"] = 0,
        ["one"] = 1,
        ["two"] = 2,
        ["three"] = 3,
        ["four"] = 4,
        ["five"] = 5,
        ["six"] = 6,
        ["seven"] = 7,
        ["eight"] = 8,
        ["nine"] = 9,
        ["ten"] = 10,
        ["eleven"] = 11,
        ["twelve"] = 12,
        ["thirteen"] = 13,
        ["fourteen"] = 14,
        ["fifteen"] = 15,
        ["sixteen"] = 16,
        ["seventeen"] = 17,
        ["eighteen"] = 18,
        ["nineteen"] = 19,
        ["twenty"] = 20,
        ["thirty"] = 30,
        ["forty"] = 40,
        ["fifty"] = 50,
        ["sixty"] = 60,
        ["seventy"] = 70,
        ["eighty"] = 80,
        ["ninety"] = 90,
    };

    private static readonly Dictionary<string, long> Scales = new(StringComparer.Ordinal)
    {
        ["hundred"] = 100,
        ["thousand"] = 1_000,
        ["million"] = 1_000_000,
        ["billion"] = 1_000_000_000,
    };

    /// <summary>Unit words: sharing only one of these does not make two quantities comparable on its own.</summary>
    private static readonly HashSet<string> UnitWords = new(StringComparer.Ordinal)
    {
        "day", "week", "month", "year", "hour", "minute", "time", "dollar", "cent", "percent",
    };

    /// <summary>Words that carry no topic in a clause (pronouns, modals, common verbs), singularized.</summary>
    private static readonly HashSet<string> ClauseStopwords = new(StringComparer.Ordinal)
    {
        "you", "your", "i", "we", "our", "they", "their", "it", "its", "this", "that", "can", "may",
        "must", "will", "should", "shall", "do", "doe", "not", "no", "get", "have", "ha", "need", "only",
    };

    /// <summary>Words before "one" that make it a pronoun ("no one", "any one").</summary>
    private static readonly HashSet<string> PronounDeterminers = new(StringComparer.Ordinal)
    {
        "no", "any", "every", "some", "each", "which", "this", "that",
    };

    /// <summary>Token F1, number consistency and the combined score of <paramref name="answer"/> against <paramref name="reference"/>.</summary>
    public static CorrectnessAssessment Assess(string answer, string reference)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(reference);

        var answerTokens = Tokenize(answer);
        var referenceTokens = Tokenize(reference);
        var f1 = F1(Words(answerTokens), Words(referenceTokens));

        var referenceQuantities = Quantities(referenceTokens);
        var contradictions = new List<string>();
        foreach (var q in Quantities(answerTokens))
        {
            var comparable = referenceQuantities.Where(r => Comparable(q, r)).ToList();
            if (comparable.Count > 0 && !comparable.Any(r => r.Value == q.Value))
            {
                contradictions.Add(
                    $"answer states {q.Display} ({string.Join(' ', q.Context)}) where the reference states " +
                    string.Join(" or ", comparable.Select(r => r.Display)));
            }
        }
        return new CorrectnessAssessment(f1, contradictions.Count == 0, contradictions);
    }

    /// <summary>
    /// Two quantities are about the same thing when their following words share
    /// a word; when the shared words are all units, their clauses must also share
    /// a content word (or one clause must have none to compare).
    /// </summary>
    private static bool Comparable(Quantity answer, Quantity reference)
    {
        var shared = answer.Context.Intersect(reference.Context, StringComparer.Ordinal).ToList();
        if (shared.Count == 0)
        {
            return false;
        }
        if (shared.Any(w => !UnitWords.Contains(w)))
        {
            return true;
        }
        return answer.Clause.Count == 0 || reference.Clause.Count == 0 || answer.Clause.Overlaps(reference.Clause);
    }

    /// <summary>Token-level F1 between the normalized texts; 0 when either side has no tokens.</summary>
    public static double TokenF1(string answer, string reference)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(reference);
        return F1(Words(Tokenize(answer)), Words(Tokenize(reference)));
    }

    /// <summary>The normalized tokens F1 is computed on (numbers in canonical form).</summary>
    public static IReadOnlyList<string> NormalizedTokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Words(Tokenize(text));
    }

    /// <summary>Every number stated in <paramref name="text"/>, in order, with its following words.</summary>
    public static IReadOnlyList<Quantity> ExtractQuantities(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Quantities(Tokenize(text));
    }

    internal static string Canonical(decimal value) =>
        value.ToString("0.############################", CultureInfo.InvariantCulture);

    // ---- tokenization ------------------------------------------------------

    private enum Kind
    {
        Word,
        Number,
        Boundary,
    }

    private readonly record struct Token(Kind Kind, string Text, decimal Value = 0);

    private static List<Token> Tokenize(string text)
    {
        var cleaned = MarkerRegex().Replace(text.ToLowerInvariant(), " ")
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("’", string.Empty, StringComparison.Ordinal);

        var raw = new List<Token>();
        foreach (Match m in TokenRegex().Matches(cleaned))
        {
            if (m.Groups["num"].Success)
            {
                var s = m.Groups["num"].Value;
                var dollars = s.StartsWith('$');
                var percent = s.EndsWith('%');
                var digits = s.Trim('$', '%').Replace(",", string.Empty, StringComparison.Ordinal);
                if (decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v))
                {
                    raw.Add(new Token(Kind.Number, Canonical(v), v));
                    if (dollars)
                    {
                        raw.Add(new Token(Kind.Word, "dollars"));
                    }
                    if (percent)
                    {
                        raw.Add(new Token(Kind.Word, "percent"));
                    }
                }
            }
            else if (m.Groups["word"].Success)
            {
                raw.Add(new Token(Kind.Word, m.Groups["word"].Value));
            }
            else
            {
                raw.Add(new Token(Kind.Boundary, m.Value));
            }
        }
        return FoldNumberWords(raw);
    }

    /// <summary>Replace each run of number words ("fifteen hundred", "one hundred and twenty") by one number token.</summary>
    private static List<Token> FoldNumberWords(List<Token> raw)
    {
        var result = new List<Token>(raw.Count);
        int i = 0;
        while (i < raw.Count)
        {
            if (!IsNumberWord(raw[i]) || Scales.ContainsKey(raw[i].Text) || IsPronounOne(raw, i))
            {
                result.Add(raw[i]);
                i++;
                continue;
            }

            long total = 0, current = 0;
            while (i < raw.Count)
            {
                var t = raw[i];
                if (t.Kind == Kind.Word && Units.TryGetValue(t.Text, out var unit))
                {
                    current += unit;
                }
                else if (t.Kind == Kind.Word && Scales.TryGetValue(t.Text, out var scale))
                {
                    if (scale == 100)
                    {
                        current = (current == 0 ? 1 : current) * 100;
                    }
                    else
                    {
                        total += (current == 0 ? 1 : current) * scale;
                        current = 0;
                    }
                }
                else if (!JoinsRun(raw, i, current))
                {
                    break;
                }
                i++;
            }
            decimal value = total + current;
            result.Add(new Token(Kind.Number, Canonical(value), value));
        }
        return result;
    }

    /// <summary>"one hundred and twenty": an "and" between number words joins the run.</summary>
    private static bool JoinsRun(List<Token> raw, int i, long current) =>
        raw[i] is { Kind: Kind.Word, Text: "and" } && current > 0 && i + 1 < raw.Count && IsNumberWord(raw[i + 1]);

    /// <summary>"no one", "any one", "one of": a standalone "one" that is a pronoun, not a count.</summary>
    private static bool IsPronounOne(List<Token> raw, int i)
    {
        if (raw[i] is not { Kind: Kind.Word, Text: "one" } || (i + 1 < raw.Count && IsNumberWord(raw[i + 1])))
        {
            return false;
        }
        bool afterDeterminer = i > 0 && raw[i - 1].Kind == Kind.Word && PronounDeterminers.Contains(raw[i - 1].Text);
        bool beforeOf = i + 1 < raw.Count && raw[i + 1] is { Kind: Kind.Word, Text: "of" };
        return afterDeterminer || beforeOf;
    }

    private static bool IsNumberWord(Token t) =>
        t.Kind == Kind.Word && (Units.ContainsKey(t.Text) || Scales.ContainsKey(t.Text));

    private static List<string> Words(List<Token> tokens) =>
        [.. tokens.Where(t => t.Kind != Kind.Boundary && !Articles.Contains(t.Text)).Select(t => t.Text)];

    private static List<Quantity> Quantities(List<Token> tokens)
    {
        var quantities = new List<Quantity>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != Kind.Number)
            {
                continue;
            }
            var context = new HashSet<string>(StringComparer.Ordinal);
            for (int j = i + 1; j < tokens.Count && context.Count < ContextWindow; j++)
            {
                if (tokens[j].Kind != Kind.Word)
                {
                    break; // the next number or the end of the clause
                }
                if (!ContextFillers.Contains(tokens[j].Text))
                {
                    context.Add(Singular(tokens[j].Text));
                }
            }
            quantities.Add(new Quantity(tokens[i].Value, context, ClauseWords(tokens, i)));
        }
        return quantities;
    }

    /// <summary>The content words between the boundaries around token <paramref name="index"/>, units and numbers excluded.</summary>
    private static HashSet<string> ClauseWords(List<Token> tokens, int index)
    {
        int start = index;
        while (start > 0 && tokens[start - 1].Kind != Kind.Boundary)
        {
            start--;
        }
        var words = new HashSet<string>(StringComparer.Ordinal);
        for (int j = start; j < tokens.Count && tokens[j].Kind != Kind.Boundary; j++)
        {
            if (tokens[j].Kind != Kind.Word)
            {
                continue;
            }
            var w = Singular(tokens[j].Text);
            if (!ContextFillers.Contains(tokens[j].Text) && !ClauseStopwords.Contains(w) && !UnitWords.Contains(w))
            {
                words.Add(w);
            }
        }
        return words;
    }

    private static string Singular(string word) =>
        word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) ? word[..^1] : word;

    private static double F1(List<string> answer, List<string> reference)
    {
        if (answer.Count == 0 || reference.Count == 0)
        {
            return 0.0;
        }
        var counts = reference.GroupBy(t => t, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        int shared = 0;
        foreach (var token in answer)
        {
            if (counts.TryGetValue(token, out var left) && left > 0)
            {
                counts[token] = left - 1;
                shared++;
            }
        }
        if (shared == 0)
        {
            return 0.0;
        }
        double precision = (double)shared / answer.Count;
        double recall = (double)shared / reference.Count;
        return 2 * precision * recall / (precision + recall);
    }

    /// <summary>Bracketed markers such as <c>[Source 2]</c> or <c>[1]</c>.</summary>
    [GeneratedRegex(@"\[[^\]]{0,40}\]", RegexOptions.CultureInvariant)]
    private static partial Regex MarkerRegex();

    [GeneratedRegex(
        @"(?<num>\$?\d{1,3}(?:,\d{3})+(?:\.\d+)?%?|\$?\d+(?:\.\d+)?%?)|(?<word>[a-z]+)|[.;:!?,]",
        RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();
}
