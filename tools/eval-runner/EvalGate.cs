using System.Globalization;
using SmartDocs.Evaluation;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>Process exit codes of the eval runner.</summary>
internal static class ExitCodes
{
    /// <summary>The run completed and no gate rule blocked.</summary>
    public const int Pass = 0;

    /// <summary>A gate rule blocked: a regression against the baseline.</summary>
    public const int Block = 1;

    /// <summary>The comparison could not be made: bad arguments, missing or mismatched baseline.</summary>
    public const int Invalid = 2;
}

/// <summary>
/// Absolute tolerances, each named after the quantity it compares. A drop is
/// <c>baseline − current</c>; the gate blocks when a drop is strictly greater
/// than its tolerance.
/// </summary>
/// <remarks>
/// These are a backstop to the paired significance tests, not a quality bar, and
/// they only make sense against the set size: on the 40-case HR set one case
/// going from about 0.8 to 0 moves a mean by about 0.02, so the 0.03 tolerances
/// let one such case through and block two. See tools/eval-runner/README.md,
/// "Why absolute tolerances at all, and why these".
/// </remarks>
/// <param name="MaxHitRateDrop">Tolerated drop in hit-rate@K (share of answerable cases whose top K contains a gold document).</param>
/// <param name="MaxFaithfulnessDrop">Tolerated drop in mean generated-answer faithfulness (unanswered = 0).</param>
/// <param name="MaxAnswerRateDrop">Tolerated drop in answer rate.</param>
/// <param name="Alpha">Significance level for McNemar's test on hit and answer flips.</param>
/// <param name="MaxCorrectnessDrop">Tolerated drop in mean reference correctness (unanswered = 0).</param>
internal sealed record GateThresholds(
    double MaxHitRateDrop = 0.02,
    double MaxFaithfulnessDrop = 0.03,
    double MaxAnswerRateDrop = 0.0,
    double Alpha = 0.05,
    double MaxCorrectnessDrop = 0.03);

/// <summary>
/// Compares a run against a baseline, case by case, and decides whether to block.
/// </summary>
/// <remarks>
/// <para>The comparison is refused (<see cref="ExitCodes.Invalid"/>) when the
/// baseline's schema, generator, judge, K or corpus fingerprint differ from the
/// run, or when the two do not hold exactly the same case ids.</para>
/// <para>It blocks (<see cref="ExitCodes.Block"/>) when any of these holds:</para>
/// <list type="bullet">
///   <item>the paired bootstrap CI of the per-case faithfulness delta lies entirely below zero;</item>
///   <item>the paired bootstrap CI of the per-case reference-correctness delta lies entirely below zero;</item>
///   <item>McNemar's test on retrieval-hit flips is significant and regressions outnumber fixes;</item>
///   <item>McNemar's test on answered/unanswered flips is significant and regressions outnumber fixes;</item>
///   <item>a drop in hit-rate, faithfulness, correctness or answer rate exceeds its <see cref="GateThresholds"/> tolerance.</item>
/// </list>
/// </remarks>
internal static class EvalGate
{
    public const int BootstrapSeed = 20_260_622; // fixed seed → reproducible confidence intervals.

    public static int Compare(EvalBaseline baseline, EvalRunReport current, GateThresholds thresholds, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(thresholds);
        ArgumentNullException.ThrowIfNull(output);

        if (Validate(baseline, current) is { } problem)
        {
            output.WriteLine($"GATE: INVALID — {problem}");
            output.WriteLine("Re-record the baseline with --write-baseline after reviewing the change.");
            return ExitCodes.Invalid;
        }

        // Pair by case id, in the current run's order.
        var byId = baseline.Cases.ToDictionary(c => c.CaseId, StringComparer.Ordinal);
        var paired = current.Cases.Select(c => (Base: byId[c.CaseId], Cur: c)).ToList();
        // Hits, answers and faithfulness only mean something where an answer exists;
        // correctness covers every case (abstaining on an unanswerable case scores 1).
        var answerable = paired.Where(p => !p.Cur.ExpectAbstain).ToList();
        if (answerable.Count == 0)
        {
            answerable = paired;
        }

        var faithfulness = StatisticalSignificance.PairedBootstrapDelta(
            [.. answerable.Select(p => p.Base.Faithfulness)], [.. answerable.Select(p => p.Cur.Faithfulness)], BootstrapSeed);
        var correctness = StatisticalSignificance.PairedBootstrapDelta(
            [.. paired.Select(p => p.Base.Correctness)], [.. paired.Select(p => p.Cur.Correctness)], BootstrapSeed);
        var hitFlips = StatisticalSignificance.McNemar(
            [.. answerable.Select(p => p.Base.Hit)], [.. answerable.Select(p => p.Cur.Hit)]);
        var answerFlips = StatisticalSignificance.McNemar(
            [.. answerable.Select(p => p.Base.Status == AnswerStatus.Answered)], [.. answerable.Select(p => p.Cur.Answered)]);

        output.WriteLine("--- Comparison against baseline (paired by case id) ---");
        output.WriteLine($"Faithfulness delta (candidate - baseline): {Signed(faithfulness.Delta)}  " +
                         $"95% CI {Ci(faithfulness.Interval)} " +
                         $"({(faithfulness.IsSignificant ? "excludes zero — significant" : "straddles zero — within noise")})");
        output.WriteLine($"Correctness delta (candidate - baseline):  {Signed(correctness.Delta)}  " +
                         $"95% CI {Ci(correctness.Interval)} " +
                         $"({(correctness.IsSignificant ? "excludes zero — significant" : "straddles zero — within noise")})");
        output.WriteLine($"Retrieval hit flips (McNemar): {Flips(hitFlips, thresholds.Alpha)}");
        output.WriteLine($"Answered flips (McNemar):      {Flips(answerFlips, thresholds.Alpha)}");

        var changed = paired.Where(p => p.Base.Hit != p.Cur.Hit
                                        || p.Base.Status != p.Cur.Status
                                        || Math.Abs(p.Base.Faithfulness - p.Cur.Faithfulness) > 1e-9
                                        || Math.Abs(p.Base.Correctness - p.Cur.Correctness) > 1e-9).ToList();
        foreach (var (b, c) in changed)
        {
            output.WriteLine(
                $"  changed {c.CaseId}: hit {b.Hit}->{c.Hit}, status {b.Status}->{c.Status}, " +
                $"faithfulness {Fixed(b.Faithfulness)}->{Fixed(c.Faithfulness)}, " +
                $"correctness {Fixed(b.Correctness)}->{Fixed(c.Correctness)}");
            foreach (var contradiction in c.Contradictions ?? [])
            {
                output.WriteLine($"    {contradiction}");
            }
        }

        double hitRateDrop = answerable.Average(p => p.Base.Hit ? 1.0 : 0.0) - answerable.Average(p => p.Cur.Hit ? 1.0 : 0.0);
        double faithfulnessDrop = answerable.Average(p => p.Base.Faithfulness) - answerable.Average(p => p.Cur.Faithfulness);
        double correctnessDrop = paired.Average(p => p.Base.Correctness) - paired.Average(p => p.Cur.Correctness);
        double answerRateDrop = answerable.Average(p => p.Base.Status == AnswerStatus.Answered ? 1.0 : 0.0)
                                - answerable.Average(p => p.Cur.Answered ? 1.0 : 0.0);
        output.WriteLine(
            $"Drops: hit-rate {Signed(hitRateDrop)} (max {Fixed(thresholds.MaxHitRateDrop)}), " +
            $"faithfulness {Signed(faithfulnessDrop)} (max {Fixed(thresholds.MaxFaithfulnessDrop)}), " +
            $"correctness {Signed(correctnessDrop)} (max {Fixed(thresholds.MaxCorrectnessDrop)}), " +
            $"answer-rate {Signed(answerRateDrop)} (max {Fixed(thresholds.MaxAnswerRateDrop)})");
        output.WriteLine();

        var blocks = new List<string>();
        if (faithfulness.IsSignificantRegression)
        {
            blocks.Add("faithfulness regressed and the paired delta's CI lies below zero");
        }
        if (correctness.IsSignificantRegression)
        {
            blocks.Add("reference correctness regressed and the paired delta's CI lies below zero");
        }
        if (IsSignificantRegression(hitFlips, thresholds.Alpha))
        {
            blocks.Add("retrieval hits regressed (McNemar significant, more regressions than fixes)");
        }
        if (IsSignificantRegression(answerFlips, thresholds.Alpha))
        {
            blocks.Add("answered cases regressed (McNemar significant, more regressions than fixes)");
        }
        if (hitRateDrop > thresholds.MaxHitRateDrop + 1e-12)
        {
            blocks.Add("hit-rate dropped beyond --max-hit-rate-drop");
        }
        if (faithfulnessDrop > thresholds.MaxFaithfulnessDrop + 1e-12)
        {
            blocks.Add("faithfulness dropped beyond --max-faithfulness-drop");
        }
        if (correctnessDrop > thresholds.MaxCorrectnessDrop + 1e-12)
        {
            blocks.Add("reference correctness dropped beyond --max-correctness-drop");
        }
        if (answerRateDrop > thresholds.MaxAnswerRateDrop + 1e-12)
        {
            blocks.Add("answer rate dropped beyond --max-answer-rate-drop");
        }

        if (blocks.Count == 0)
        {
            output.WriteLine("GATE: PASS — no gate rule blocked.");
            return ExitCodes.Pass;
        }
        foreach (var reason in blocks)
        {
            output.WriteLine($"GATE: BLOCK — {reason}.");
        }
        return ExitCodes.Block;
    }

    private static string? Validate(EvalBaseline baseline, EvalRunReport current)
    {
        if (baseline.SchemaVersion != EvalBaseline.CurrentSchemaVersion)
        {
            return $"baseline schema version {baseline.SchemaVersion} is not {EvalBaseline.CurrentSchemaVersion}.";
        }
        if (baseline.Cases is null || baseline.Cases.Count == 0)
        {
            return "baseline holds no cases.";
        }
        if (!string.Equals(baseline.Generator, current.Generator, StringComparison.Ordinal))
        {
            return $"baseline generator '{baseline.Generator}' differs from this run's '{current.Generator}'.";
        }
        if (!string.Equals(baseline.Judge, current.Judge, StringComparison.Ordinal))
        {
            return $"baseline judge '{baseline.Judge}' differs from this run's '{current.Judge}'.";
        }
        if (baseline.K != current.K)
        {
            return $"baseline K={baseline.K} differs from this run's K={current.K}.";
        }
        if (!string.Equals(baseline.CorpusFingerprint, current.CorpusFingerprint, StringComparison.Ordinal))
        {
            return "baseline was recorded on a different corpus or gold set (fingerprint mismatch).";
        }

        var duplicate = baseline.Cases.GroupBy(c => c.CaseId, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            return $"baseline lists case '{duplicate.Key}' more than once.";
        }
        var baselineIds = baseline.Cases.Select(c => c.CaseId).ToHashSet(StringComparer.Ordinal);
        var currentIds = current.Cases.Select(c => c.CaseId).ToHashSet(StringComparer.Ordinal);
        var missing = currentIds.Except(baselineIds).Order(StringComparer.Ordinal).ToList();
        var extra = baselineIds.Except(currentIds).Order(StringComparer.Ordinal).ToList();
        if (missing.Count > 0 || extra.Count > 0)
        {
            return $"case ids differ (not in baseline: [{string.Join(", ", missing)}]; " +
                   $"only in baseline: [{string.Join(", ", extra)}]).";
        }
        return null;
    }

    private static bool IsSignificantRegression(McNemarResult r, double alpha) =>
        r.IsSignificant(alpha) && r.BaselinePassCandidateFail > r.BaselineFailCandidatePass;

    private static string Flips(McNemarResult r, double alpha) =>
        $"regressions={r.BaselinePassCandidateFail}, fixes={r.BaselineFailCandidatePass}, " +
        $"p={r.PValue.ToString("F3", CultureInfo.InvariantCulture)} " +
        $"({(r.IsSignificant(alpha) ? "significant" : "not significant")})";

    private static string Signed(double v) => v.ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture);

    private static string Fixed(double v) => v.ToString("F3", CultureInfo.InvariantCulture);

    internal static string Ci(ConfidenceInterval ci) =>
        $"[{ci.Lower.ToString("F3", CultureInfo.InvariantCulture)}, {ci.Upper.ToString("F3", CultureInfo.InvariantCulture)}]";
}
