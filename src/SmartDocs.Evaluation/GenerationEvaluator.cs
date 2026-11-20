using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;

namespace SmartDocs.Evaluation;

/// <summary>Per-query faithfulness assessment.</summary>
/// <param name="Query">The question that was asked.</param>
/// <param name="Answer">The answer that was graded.</param>
/// <param name="SupportedClaims">Claims the judge graded SUPPORTED.</param>
/// <param name="PartiallySupportedClaims">Claims graded PARTIALLY_SUPPORTED (half credit).</param>
/// <param name="NotSupportedClaims">Claims graded NOT_SUPPORTED.</param>
/// <param name="FaithfulnessScore">
/// (supported + 0.5 × partial) / claims, in [0, 1]. An unanswered query
/// (empty or whitespace answer) scores 0 — never 1 — so an outage that returns
/// empty strings lowers the score instead of raising it.
/// </param>
public sealed record FaithfulnessAssessment(
    string Query,
    string Answer,
    int SupportedClaims,
    int PartiallySupportedClaims,
    int NotSupportedClaims,
    double FaithfulnessScore)
{
    /// <summary>
    /// <see langword="false"/> when the answer was empty or whitespace. Such a
    /// query has no claims to grade; report it through
    /// <see cref="GenerationEvaluator.AnswerRate"/> next to the faithfulness mean.
    /// </summary>
    public bool IsAnswered { get; init; } = true;
}

/// <summary>
/// LLM-as-judge faithfulness scorer. Asks the chat client to grade each
/// sentence in the answer against the retrieved context as
/// SUPPORTED / PARTIALLY_SUPPORTED / NOT_SUPPORTED, then aggregates.
/// </summary>
public sealed class GenerationEvaluator
{
    private readonly IChatClient _judge;

    public GenerationEvaluator(IChatClient judge)
    {
        ArgumentNullException.ThrowIfNull(judge);
        _judge = judge;
    }

    /// <summary>
    /// When <see langword="true"/>, a verdict that is none of SUPPORTED,
    /// PARTIALLY_SUPPORTED or NOT_SUPPORTED throws <see cref="FormatException"/>
    /// instead of counting as partial support, so a caller can record the case
    /// as a judge error rather than as a score. A response with no text at all is
    /// unparsable too. Default <see langword="false"/>.
    /// </summary>
    public bool RejectUnparsableVerdicts { get; init; }

    /// <summary>
    /// Grade <paramref name="answer"/> against <paramref name="sources"/>. An
    /// empty or whitespace answer is not sent to the judge: it is returned as
    /// unanswered (<see cref="FaithfulnessAssessment.IsAnswered"/> =
    /// <see langword="false"/>) with a score of 0. A non-empty answer too short
    /// to split into sentences is graded as a single claim.
    /// </summary>
    public async Task<FaithfulnessAssessment> AssessAsync(
        string query,
        string answer,
        IReadOnlyList<RetrievalResult> sources,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(sources);

        if (string.IsNullOrWhiteSpace(answer))
        {
            return new FaithfulnessAssessment(query, answer, 0, 0, 0, 0.0) { IsAnswered = false };
        }

        var sentences = SplitSentences(answer);
        if (sentences.Count == 0)
        {
            sentences = [answer.Trim()];
        }

        var contextBlock = string.Join("\n",
            sources.Select((s, i) => $"[Source {i + 1}] {s.Chunk.Text}"));

        int supported = 0, partial = 0, notSupported = 0;
        foreach (var sentence in sentences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prompt =
                $"Grade the claim against the context. Reply EXACTLY one token: " +
                $"SUPPORTED, PARTIALLY_SUPPORTED, or NOT_SUPPORTED.\n\n" +
                $"Context:\n{contextBlock}\n\nClaim: {sentence}";
            var response = await _judge.GetResponseAsync(prompt, cancellationToken: cancellationToken).ConfigureAwait(false);
            switch (ParseVerdict(response.Text, RejectUnparsableVerdicts))
            {
                case ClaimVerdict.Supported:
                    supported++;
                    break;
                case ClaimVerdict.NotSupported:
                    notSupported++;
                    break;
                default:
                    partial++;
                    break;
            }
        }
        var total = sentences.Count;
        var score = (supported + 0.5 * partial) / total;
        return new FaithfulnessAssessment(query, answer, supported, partial, notSupported, score);
    }

    /// <summary>
    /// The share of <paramref name="assessments"/> that carried an answer
    /// (<see cref="FaithfulnessAssessment.IsAnswered"/>). Report it next to the
    /// faithfulness mean: faithfulness alone cannot tell "grounded" from
    /// "said nothing". Returns 0 for an empty list.
    /// </summary>
    public static double AnswerRate(IReadOnlyCollection<FaithfulnessAssessment> assessments)
    {
        ArgumentNullException.ThrowIfNull(assessments);
        return assessments.Count == 0
            ? 0
            : (double)assessments.Count(a => a.IsAnswered) / assessments.Count;
    }

    /// <summary>
    /// Read one judge reply. A reply that is none of the three labels, including a
    /// <see langword="null"/> or empty one, counts as partial support, or throws
    /// <see cref="FormatException"/> when <paramref name="rejectUnparsable"/> is set.
    /// </summary>
    internal static ClaimVerdict ParseVerdict(string? judgeText, bool rejectUnparsable)
    {
        var verdict = (judgeText ?? string.Empty).Trim().ToUpperInvariant();
        if (verdict.StartsWith("SUPPORTED", StringComparison.Ordinal))
        {
            return ClaimVerdict.Supported;
        }
        if (verdict.StartsWith("NOT_SUPPORTED", StringComparison.Ordinal))
        {
            return ClaimVerdict.NotSupported;
        }
        if (!rejectUnparsable || verdict.StartsWith("PARTIALLY_SUPPORTED", StringComparison.Ordinal))
        {
            return ClaimVerdict.PartiallySupported;
        }
        throw new FormatException(judgeText is null
            ? "The judge returned no text, which is not SUPPORTED, PARTIALLY_SUPPORTED or NOT_SUPPORTED."
            : $"The judge returned '{Shorten(verdict)}', which is not SUPPORTED, PARTIALLY_SUPPORTED or NOT_SUPPORTED.");
    }

    private static string Shorten(string verdict) => verdict.Length <= 40 ? verdict : verdict[..40] + "...";

    private static List<string> SplitSentences(string text) =>
        [.. text
            .Split(['.', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 3)];
}

/// <summary>The judge's grade of one claim.</summary>
internal enum ClaimVerdict
{
    Supported,
    PartiallySupported,
    NotSupported,
}
