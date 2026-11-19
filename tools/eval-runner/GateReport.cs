using System.Globalization;
using SmartDocs.Evaluation;
using SmartDocs.Evaluation.Runs;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>Process exit codes of the eval runner (the <see cref="GateVerdict"/> codes).</summary>
internal static class ExitCodes
{
    /// <summary>The run completed and no gate rule blocked.</summary>
    public const int Pass = GateVerdict.Pass;

    /// <summary>A gate rule blocked: a regression against the baseline.</summary>
    public const int Block = GateVerdict.Block;

    /// <summary>
    /// The comparison could not be made or trusted: bad arguments; a missing,
    /// malformed or mismatched baseline; a case in one run only; a judge error.
    /// </summary>
    public const int Invalid = GateVerdict.Refused;
}

/// <summary>
/// Prints a gate decision: <see cref="PairedComparer"/> pairs the run with the
/// baseline, <see cref="PairedGate"/> decides, and this class writes what both
/// found, case by case, in the form CI logs show.
/// </summary>
internal static class GateReport
{
    /// <summary>Compare <paramref name="candidate"/> with <paramref name="baseline"/>, print, and return the exit code.</summary>
    public static int Compare(EvalRunRecord baseline, EvalRunRecord candidate, GateThresholds thresholds, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(thresholds);
        ArgumentNullException.ThrowIfNull(output);

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, thresholds);
        if (verdict.ExitCode == GateVerdict.Refused)
        {
            foreach (var refusal in verdict.Refusals)
            {
                output.WriteLine($"GATE: INVALID — {refusal}");
            }
            output.WriteLine(comparison.Pairs.Any(p => p.Candidate.Outcome == CaseOutcome.JudgeError)
                && comparison.IdentityMismatch is null && comparison.OnlyInBaseline.Count == 0 && comparison.OnlyInCandidate.Count == 0
                ? "Fix the judge and run again; the gate does not grade around a case it could not score."
                : "Re-record the baseline with --write-baseline after reviewing the change.");
            return verdict.ExitCode;
        }

        Print(comparison, thresholds, output);
        if (verdict.Blocks.Count == 0)
        {
            output.WriteLine("GATE: PASS — no gate rule blocked.");
            return GateVerdict.Pass;
        }
        foreach (var reason in verdict.Blocks)
        {
            output.WriteLine($"GATE: BLOCK — {reason}.");
        }
        return verdict.ExitCode;
    }

    private static void Print(PairedComparison comparison, GateThresholds thresholds, TextWriter output)
    {
        output.WriteLine("--- Comparison against baseline (paired by case id) ---");
        output.WriteLine($"Faithfulness delta (candidate - baseline): {Delta(comparison.FaithfulnessDelta)}");
        output.WriteLine($"Correctness delta (candidate - baseline):  {Delta(comparison.CorrectnessDelta)}");
        output.WriteLine($"Retrieval hit flips (McNemar): {Flips(comparison.HitFlips, thresholds.Alpha)}");
        output.WriteLine($"Answered flips (McNemar):      {Flips(comparison.AnsweredFlips, thresholds.Alpha)}");
        output.WriteLine($"Pass flips (McNemar):          {Flips(comparison.PassFlips, thresholds.Alpha)}");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Unscored pairs: {comparison.UnscoredPairs} (left out of the deltas and pass flips); judge-error pairs: {comparison.JudgeErrorPairs}"));

        foreach (var (_, b, c) in comparison.Pairs.Where(p => Changed(p.Baseline, p.Candidate)))
        {
            output.WriteLine(
                $"  changed {c.CaseId}: hit {b.Hit}->{c.Hit}, answer {b.Answer}->{c.Answer}, outcome {b.Outcome}->{c.Outcome}, " +
                $"faithfulness {Fixed(b.Faithfulness)}->{Fixed(c.Faithfulness)}, " +
                $"correctness {Fixed(b.Correctness)}->{Fixed(c.Correctness)}");
            foreach (var contradiction in c.Contradictions ?? [])
            {
                output.WriteLine($"    {contradiction}");
            }
        }

        output.WriteLine(
            $"Drops: hit-rate {Signed(comparison.HitRateDrop)} (max {Fixed(thresholds.MaxHitRateDrop)}), " +
            $"faithfulness {Signed(comparison.FaithfulnessDrop)} (max {Fixed(thresholds.MaxFaithfulnessDrop)}), " +
            $"correctness {Signed(comparison.CorrectnessDrop)} (max {Fixed(thresholds.MaxCorrectnessDrop)}), " +
            $"answer-rate {Signed(comparison.AnswerRateDrop)} (max {Fixed(thresholds.MaxAnswerRateDrop)})");
        output.WriteLine();
    }

    private static bool Changed(EvalCaseRecord b, EvalCaseRecord c) =>
        b.Hit != c.Hit
        || b.Answer != c.Answer
        || b.Outcome != c.Outcome
        || Math.Abs(b.Faithfulness - c.Faithfulness) > 1e-9
        || Math.Abs(b.Correctness - c.Correctness) > 1e-9;

    private static string Delta(DeltaVerdict d) =>
        $"{Signed(d.Delta)}  95% CI {Ci(d.Interval)} " +
        $"({(d.IsSignificant ? "excludes zero — significant" : "straddles zero — within noise")})";

    private static string Flips(McNemarResult r, double alpha) =>
        $"regressions={r.BaselinePassCandidateFail}, fixes={r.BaselineFailCandidatePass}, " +
        $"p={r.PValue.ToString("F3", CultureInfo.InvariantCulture)} " +
        $"({(r.IsSignificant(alpha) ? "significant" : "not significant")})";

    private static string Signed(double v) => v.ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture);

    private static string Fixed(double v) => v.ToString("F3", CultureInfo.InvariantCulture);

    internal static string Ci(ConfidenceInterval ci) =>
        $"[{ci.Lower.ToString("F3", CultureInfo.InvariantCulture)}, {ci.Upper.ToString("F3", CultureInfo.InvariantCulture)}]";
}
