using System.Globalization;

namespace SmartDocs.Evaluation.Runs;

/// <summary>
/// Absolute tolerances, each named after the quantity it compares, plus the
/// McNemar significance level (reference). A drop is <c>baseline − candidate</c>;
/// the gate blocks when a drop is strictly greater than its tolerance. These
/// are the schema 3 gate's names and defaults, unchanged.
/// </summary>
/// <param name="MaxHitRateDrop">Tolerated drop in hit-rate@K.</param>
/// <param name="MaxFaithfulnessDrop">Tolerated drop in mean faithfulness (unanswered = 0).</param>
/// <param name="MaxAnswerRateDrop">Tolerated drop in answer rate.</param>
/// <param name="Alpha">Significance level of the three McNemar tests.</param>
/// <param name="MaxCorrectnessDrop">Tolerated drop in mean reference correctness (unanswered = 0).</param>
public sealed record GateThresholds(
    double MaxHitRateDrop = 0.02,
    double MaxFaithfulnessDrop = 0.03,
    double MaxAnswerRateDrop = 0.0,
    double Alpha = 0.05,
    double MaxCorrectnessDrop = 0.03);

/// <summary>What the gate decided.</summary>
/// <param name="ExitCode"><see cref="Pass"/>, <see cref="Block"/> or <see cref="Refused"/>.</param>
/// <param name="Blocks">Each regression rule that fired; empty when the comparison was refused.</param>
/// <param name="Refusals">Why the comparison could not be trusted; any refusal wins over a block.</param>
public sealed record GateVerdict(int ExitCode, IReadOnlyList<string> Blocks, IReadOnlyList<string> Refusals)
{
    /// <summary>No rule blocked.</summary>
    public const int Pass = 0;

    /// <summary>A regression rule blocked.</summary>
    public const int Block = 1;

    /// <summary>The runs cannot be compared, or the candidate cannot be trusted.</summary>
    public const int Refused = 2;
}

/// <summary>
/// The fail-closed gate over a <see cref="PairedComparison"/>.
/// </summary>
/// <remarks>
/// <para><b>Refusals (exit 2)</b>, checked first: an identity mismatch; any case
/// only in the baseline or only in the candidate (a dropped case cannot
/// silently improve a rate); any <see cref="CaseOutcome.JudgeError"/> in the candidate;
/// any <see cref="CaseOutcome.JudgeError"/> in the baseline (a case the baseline could
/// not grade has no reference outcome to compare against; rewrite the baseline).</para>
/// <para><b>Blocks (exit 1)</b>: the six schema 3 rules and their two bootstrap
/// companions, unchanged, plus McNemar on pass flips:</para>
/// <list type="bullet">
///   <item>the paired faithfulness or correctness delta's CI lies below zero;</item>
///   <item>McNemar on hit, answered or pass flips is significant with more regressions than fixes;</item>
///   <item>a hit-rate, faithfulness, correctness or answer-rate drop exceeds its tolerance.</item>
/// </list>
/// </remarks>
public static class PairedGate
{
    /// <summary>Decide on <paramref name="comparison"/> under <paramref name="thresholds"/>.</summary>
    public static GateVerdict Evaluate(PairedComparison comparison, GateThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentNullException.ThrowIfNull(thresholds);

        var refusals = new List<string>();
        if (comparison.IdentityMismatch is { } mismatch)
        {
            refusals.Add(mismatch);
        }
        if (comparison.OnlyInBaseline.Count > 0 || comparison.OnlyInCandidate.Count > 0)
        {
            refusals.Add(
                $"case ids differ (not in baseline: [{string.Join(", ", comparison.OnlyInCandidate)}]; " +
                $"only in baseline: [{string.Join(", ", comparison.OnlyInBaseline)}]).");
        }
        var judgeErrors = comparison.Pairs
            .Where(p => p.Candidate.Outcome == CaseOutcome.JudgeError)
            .Select(p => p.CaseId)
            .ToList();
        if (judgeErrors.Count > 0)
        {
            refusals.Add(string.Create(CultureInfo.InvariantCulture,
                $"this run has {judgeErrors.Count} judge error(s) [{string.Join(", ", judgeErrors)}]; a case the judge could not grade neither passes nor fails."));
        }
        var baselineJudgeErrors = comparison.Pairs
            .Where(p => p.Baseline.Outcome == CaseOutcome.JudgeError)
            .Select(p => p.CaseId)
            .ToList();
        if (baselineJudgeErrors.Count > 0)
        {
            refusals.Add(string.Create(CultureInfo.InvariantCulture,
                $"the baseline has {baselineJudgeErrors.Count} judge error(s) [{string.Join(", ", baselineJudgeErrors)}]; a case the baseline could not grade has no reference outcome. Rewrite the baseline."));
        }
        if (refusals.Count > 0)
        {
            return new GateVerdict(GateVerdict.Refused, [], refusals);
        }

        var blocks = new List<string>();
        if (comparison.FaithfulnessDelta.IsSignificantRegression)
        {
            blocks.Add("faithfulness regressed and the paired delta's CI lies below zero");
        }
        if (comparison.CorrectnessDelta.IsSignificantRegression)
        {
            blocks.Add("reference correctness regressed and the paired delta's CI lies below zero");
        }
        if (IsSignificantRegression(comparison.HitFlips, thresholds.Alpha))
        {
            blocks.Add("retrieval hits regressed (McNemar significant, more regressions than fixes)");
        }
        if (IsSignificantRegression(comparison.AnsweredFlips, thresholds.Alpha))
        {
            blocks.Add("answered cases regressed (McNemar significant, more regressions than fixes)");
        }
        if (IsSignificantRegression(comparison.PassFlips, thresholds.Alpha))
        {
            blocks.Add("case outcomes regressed (McNemar on pass flips significant, more regressions than fixes)");
        }
        if (Exceeds(comparison.HitRateDrop, thresholds.MaxHitRateDrop))
        {
            blocks.Add("hit-rate dropped beyond --max-hit-rate-drop");
        }
        if (Exceeds(comparison.FaithfulnessDrop, thresholds.MaxFaithfulnessDrop))
        {
            blocks.Add("faithfulness dropped beyond --max-faithfulness-drop");
        }
        if (Exceeds(comparison.CorrectnessDrop, thresholds.MaxCorrectnessDrop))
        {
            blocks.Add("reference correctness dropped beyond --max-correctness-drop");
        }
        if (Exceeds(comparison.AnswerRateDrop, thresholds.MaxAnswerRateDrop))
        {
            blocks.Add("answer rate dropped beyond --max-answer-rate-drop");
        }
        return new GateVerdict(blocks.Count == 0 ? GateVerdict.Pass : GateVerdict.Block, blocks, []);
    }

    private static bool IsSignificantRegression(McNemarResult r, double alpha) =>
        r.IsSignificant(alpha) && r.BaselinePassCandidateFail > r.BaselineFailCandidatePass;

    private static bool Exceeds(double drop, double tolerance) => drop > tolerance + 1e-12;
}
