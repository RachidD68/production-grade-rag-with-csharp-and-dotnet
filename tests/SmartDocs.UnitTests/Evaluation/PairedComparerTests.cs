using SmartDocs.Evaluation.Runs;
using static SmartDocs.UnitTests.Evaluation.EvalRecords;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>
/// <see cref="PairedComparer"/> and <see cref="PairedGate"/>: pairing by case id,
/// refusals, unscored and judge-error accounting, the three McNemar tests, and a
/// golden check that the schema 3 rules give the schema 3 verdict on the same input.
/// </summary>
public sealed class PairedComparerTests
{
    private static readonly GateThresholds Defaults = new();

    private static readonly GateThresholds Lenient = new(
        MaxHitRateDrop: 1, MaxFaithfulnessDrop: 1, MaxAnswerRateDrop: 1, MaxCorrectnessDrop: 1);

    [Fact]
    public void Pairs_are_matched_by_case_id_regardless_of_order()
    {
        var baseline = Run(Cases(12, i => Case($"c{i}", hit: i != 3, faithfulness: i == 3 ? 0.5 : 1.0)));
        var candidate = baseline with { Cases = [.. baseline.Cases.Reverse()] };

        var comparison = PairedComparer.Compare(baseline, candidate);

        Assert.Equal(12, comparison.Pairs.Count);
        Assert.All(comparison.Pairs, p => Assert.Equal(p.CaseId, p.Baseline.CaseId));
        Assert.All(comparison.Pairs, p => Assert.Equal(p.CaseId, p.Candidate.CaseId));
        Assert.Equal("c11", comparison.Pairs[0].CaseId); // the candidate's order
        Assert.Equal(0.0, comparison.HitRateDrop);
        Assert.Equal(0, PairedGate.Evaluate(comparison, Defaults).ExitCode);
    }

    [Fact]
    public void A_case_missing_from_the_candidate_is_refused()
    {
        var baseline = Run(Cases(12, i => Case($"c{i}")));
        var candidate = Run([.. baseline.Cases.Skip(1)]);

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Defaults);

        Assert.Equal(["c0"], comparison.OnlyInBaseline);
        Assert.Empty(comparison.OnlyInCandidate);
        Assert.Equal(GateVerdict.Refused, verdict.ExitCode);
        Assert.Contains(verdict.Refusals, r => r.Contains("case ids differ", StringComparison.Ordinal));
        Assert.Empty(verdict.Blocks);
    }

    [Fact]
    public void A_case_only_in_the_candidate_is_refused()
    {
        var baseline = Run(Cases(3, i => Case($"c{i}")));
        var candidate = Run([.. baseline.Cases, Case("new")]);

        var comparison = PairedComparer.Compare(baseline, candidate);

        Assert.Equal(["new"], comparison.OnlyInCandidate);
        Assert.Equal(GateVerdict.Refused, PairedGate.Evaluate(comparison, Defaults).ExitCode);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("gold")]
    [InlineData("goldName")]
    [InlineData("corpus")]
    [InlineData("k")]
    [InlineData("generator")]
    [InlineData("judge")]
    [InlineData("empty")]
    [InlineData("duplicate")]
    public void A_run_that_cannot_be_paired_is_refused(string field)
    {
        var candidate = Run(Cases(12, i => Case($"c{i}")));
        var id = candidate.Identity;
        var baseline = field switch
        {
            "schema" => candidate with { SchemaVersion = 3 },
            "gold" => candidate with { Identity = id with { GoldSetSha256 = "sha256:other" } },
            "goldName" => candidate with { Identity = id with { GoldSetName = "other-set" } },
            "corpus" => candidate with { Identity = id with { CorpusFingerprint = "sha256:other" } },
            "k" => candidate with { Identity = id with { K = 10 } },
            "generator" => candidate with { Identity = id with { Generator = "configured:AzureOpenAI/x" } },
            "judge" => candidate with { Identity = id with { Judge = "configured:AzureOpenAI/x" } },
            "empty" => candidate with { Cases = [] },
            _ => candidate with { Cases = [.. candidate.Cases, candidate.Cases[0]] },
        };

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Defaults);

        Assert.NotNull(comparison.IdentityMismatch);
        Assert.Equal(GateVerdict.Refused, verdict.ExitCode);
        Assert.Contains(comparison.IdentityMismatch, verdict.Refusals);
    }

    [Fact]
    public void A_different_run_id_composition_or_start_time_is_not_a_mismatch()
    {
        var baseline = Run(Cases(12, i => Case($"c{i}")));
        var candidate = baseline with
        {
            Identity = baseline.Identity with
            {
                RunId = "run-2",
                Composition = "other",
                IndexGeneration = "g-hr-002",
                PromptTemplateVersion = "v2",
                StartedUtc = baseline.Identity.StartedUtc.AddDays(1),
            },
        };

        Assert.Null(PairedComparer.Compare(baseline, candidate).IdentityMismatch);
    }

    [Fact]
    public void An_unscored_case_is_excluded_from_the_deltas_but_counted()
    {
        var baseline = Run(Cases(20, i => Case($"c{i}")));
        // Case c0 is unscored in the candidate and its recorded faithfulness is 0:
        // left in, it would pull the paired delta down; excluded, the delta is exactly 0.
        var candidate = Run(Cases(20, i => i == 0
            ? Case("c0", faithfulness: 0, correctness: 0, outcome: CaseOutcome.Unscored)
            : Case($"c{i}")));

        var comparison = PairedComparer.Compare(baseline, candidate);

        Assert.Equal(1, comparison.UnscoredPairs);
        Assert.Equal(0, comparison.JudgeErrorPairs);
        Assert.Equal(0.0, comparison.FaithfulnessDelta.Delta, precision: 12);
        Assert.Equal(0.0, comparison.CorrectnessDelta.Delta, precision: 12);
        Assert.Equal(0, comparison.PassFlips.DiscordantPairs);
    }

    [Fact]
    public void A_judge_error_is_counted_and_a_candidate_with_one_is_refused()
    {
        var baseline = Run(Cases(20, i => Case($"c{i}")));
        var candidate = Run(Cases(20, i => i == 4
            ? Case("c4", faithfulness: 0, outcome: CaseOutcome.JudgeError)
            : Case($"c{i}")));

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Defaults);

        Assert.Equal(1, comparison.JudgeErrorPairs);
        Assert.Equal(GateVerdict.Refused, verdict.ExitCode);
        Assert.Contains(verdict.Refusals, r => r.Contains("judge error", StringComparison.Ordinal) && r.Contains("c4", StringComparison.Ordinal));
    }

    [Fact]
    public void A_baseline_with_a_judge_error_is_refused()
    {
        // The baseline is the reference every case is compared against: a case it could
        // not grade has no reference outcome, so the comparison cannot be trusted.
        var baseline = Run(Cases(20, i => i == 4 ? Case("c4", outcome: CaseOutcome.JudgeError) : Case($"c{i}")));
        var candidate = Run(Cases(20, i => Case($"c{i}")));

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Defaults);

        Assert.Equal(1, comparison.JudgeErrorPairs);
        Assert.Equal(GateVerdict.Refused, verdict.ExitCode);
        Assert.Empty(verdict.Blocks);
        Assert.Contains(verdict.Refusals, r =>
            r.Contains("baseline", StringComparison.Ordinal) &&
            r.Contains("judge error", StringComparison.Ordinal) &&
            r.Contains("c4", StringComparison.Ordinal));
    }

    [Fact]
    public void Significant_pass_flips_block_even_when_hits_answers_and_tolerances_hold()
    {
        // Every case stays answered with the same hit; ten answers now contradict a
        // number (outcome Fail). Only the pass-flip test sees it.
        var baseline = Run(Cases(20, i => Case($"c{i}")));
        var candidate = Run(Cases(20, i => i < 10 ? Case($"c{i}", numbersConsistent: false) : Case($"c{i}")));

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Lenient);

        Assert.Equal(10, comparison.PassFlips.BaselinePassCandidateFail);
        Assert.Equal(0, comparison.HitFlips.DiscordantPairs);
        Assert.Equal(0, comparison.AnsweredFlips.DiscordantPairs);
        Assert.Equal(GateVerdict.Block, verdict.ExitCode);
        Assert.Equal(["case outcomes regressed (McNemar on pass flips significant, more regressions than fixes)"], verdict.Blocks);
    }

    [Fact]
    public void Hit_and_answered_flips_are_tested_separately()
    {
        var baseline = Run(Cases(20, i => Case($"c{i}")));
        var candidate = Run(Cases(20, i => i < 8 ? Case($"c{i}", hit: false) : Case($"c{i}")));

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Lenient);

        Assert.Equal(8, comparison.HitFlips.BaselinePassCandidateFail);
        Assert.Equal(0, comparison.AnsweredFlips.DiscordantPairs);
        Assert.Equal(["retrieval hits regressed (McNemar significant, more regressions than fixes)"], verdict.Blocks);
    }

    [Fact]
    public void Balanced_flips_do_not_block()
    {
        var baseline = Run(Cases(20, i => Case($"c{i}", hit: i >= 4)));
        var candidate = Run(Cases(20, i => Case($"c{i}", hit: i < 4 || i >= 8)));

        Assert.Equal(0, PairedGate.Evaluate(PairedComparer.Compare(baseline, candidate), Lenient).ExitCode);
    }

    [Fact]
    public void Gate_thresholds_keep_the_schema3_names_and_defaults()
    {
        Assert.Equal(0.02, Defaults.MaxHitRateDrop);
        Assert.Equal(0.03, Defaults.MaxFaithfulnessDrop);
        Assert.Equal(0.0, Defaults.MaxAnswerRateDrop);
        Assert.Equal(0.05, Defaults.Alpha);
        Assert.Equal(0.03, Defaults.MaxCorrectnessDrop);
    }

    // --- Golden: the schema 3 EvalGate verdicts, recorded from tools/eval-runner/EvalGate.cs
    // (schema 3) on exactly these inputs before it was replaced. Schema 4 adds one rule
    // (pass flips); every schema 3 rule must fire, or not, exactly as it did.

    private static IReadOnlyList<EvalCaseRecord> GoldenBase40() => Cases(40, i => i >= 36
        ? Case($"c{i:D2}", hit: false, answer: AnswerKind.Abstained, faithfulness: 0, correctness: 1, expectAbstain: true)
        : Case($"c{i:D2}"));

    private static IReadOnlyList<EvalCaseRecord> GoldenBase20() => Cases(20, i => Case($"c{i:D2}"));

    [Fact]
    public void Golden_a_collapse_fires_every_schema3_rule_plus_pass_flips()
    {
        var baseline = Run(GoldenBase20());
        var candidate = Run([.. GoldenBase20().Select((c, i) => i < 10
            ? Case(c.CaseId, hit: false, answer: AnswerKind.Empty, faithfulness: 0, correctness: 0)
            : c)]);

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Defaults);

        Assert.Equal(GateVerdict.Block, verdict.ExitCode);
        Assert.Equal(
        [
            "faithfulness regressed and the paired delta's CI lies below zero",
            "reference correctness regressed and the paired delta's CI lies below zero",
            "retrieval hits regressed (McNemar significant, more regressions than fixes)",
            "answered cases regressed (McNemar significant, more regressions than fixes)",
            "case outcomes regressed (McNemar on pass flips significant, more regressions than fixes)",
            "hit-rate dropped beyond --max-hit-rate-drop",
            "faithfulness dropped beyond --max-faithfulness-drop",
            "reference correctness dropped beyond --max-correctness-drop",
            "answer rate dropped beyond --max-answer-rate-drop",
        ], verdict.Blocks);
        Assert.Equal(0.5, comparison.HitRateDrop, precision: 12);
        Assert.Equal(0.5, comparison.FaithfulnessDrop, precision: 12);
        Assert.Equal(0.4, comparison.CorrectnessDrop, precision: 12);
        Assert.Equal(0.5, comparison.AnswerRateDrop, precision: 12);
        // Schema 3 printed: faithfulness -0.500 CI [-0.700, -0.300]; correctness -0.400 CI [-0.560, -0.240];
        // hit and answered flips regressions=10, fixes=0, p=0.004.
        Assert.Equal(-0.5, comparison.FaithfulnessDelta.Delta, precision: 12);
        Assert.Equal(-0.700, comparison.FaithfulnessDelta.Interval.Lower, precision: 3);
        Assert.Equal(-0.300, comparison.FaithfulnessDelta.Interval.Upper, precision: 3);
        Assert.Equal(-0.560, comparison.CorrectnessDelta.Interval.Lower, precision: 3);
        Assert.Equal(-0.240, comparison.CorrectnessDelta.Interval.Upper, precision: 3);
        Assert.Equal(0.004, comparison.HitFlips.PValue, precision: 3);
        Assert.Equal(0.004, comparison.AnsweredFlips.PValue, precision: 3);
    }

    [Fact]
    public void Golden_four_single_case_regressions_trip_exactly_the_four_drop_limits()
    {
        var baseline = Run(GoldenBase40());
        var candidate = Run([.. GoldenBase40().Select((c, i) => i switch
        {
            3 => c with { Hit = false },
            5 => Case(c.CaseId, answer: AnswerKind.Abstained, faithfulness: 0, correctness: 0),
            7 => c with { Correctness = 0.0 },
            9 => c with { Faithfulness = 0.5, Outcome = CaseOutcome.Fail },
            _ => c,
        })]);

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Defaults);

        Assert.Equal(GateVerdict.Block, verdict.ExitCode);
        Assert.Equal(
        [
            "hit-rate dropped beyond --max-hit-rate-drop",
            "faithfulness dropped beyond --max-faithfulness-drop",
            "reference correctness dropped beyond --max-correctness-drop",
            "answer rate dropped beyond --max-answer-rate-drop",
        ], verdict.Blocks);
        Assert.Equal(1.0 / 36, comparison.HitRateDrop, precision: 12);
        Assert.Equal(1.5 / 36, comparison.FaithfulnessDrop, precision: 12);
        Assert.Equal(1.6 / 40, comparison.CorrectnessDrop, precision: 12);
        Assert.Equal(1.0 / 36, comparison.AnswerRateDrop, precision: 12);
        // Schema 3 printed: faithfulness -0.042 CI [-0.111, 0.000]; correctness -0.040 CI [-0.100, 0.000].
        Assert.Equal(-0.111, comparison.FaithfulnessDelta.Interval.Lower, precision: 3);
        Assert.Equal(0.000, comparison.FaithfulnessDelta.Interval.Upper, precision: 3);
        Assert.Equal(-0.100, comparison.CorrectnessDelta.Interval.Lower, precision: 3);
        Assert.False(comparison.FaithfulnessDelta.IsSignificantRegression);
        Assert.Equal(1.0, comparison.HitFlips.PValue, precision: 3);
    }

    [Fact]
    public void Golden_changes_within_noise_and_tolerance_pass()
    {
        var baseline = Run(GoldenBase40());
        var candidate = Run([.. GoldenBase40().Select((c, i) => i switch
        {
            2 => c with { Faithfulness = 0.75, Correctness = 0.78, Outcome = CaseOutcome.Fail },
            11 => c with { Correctness = 0.79 },
            _ => c,
        })]);

        var comparison = PairedComparer.Compare(baseline, candidate);
        var verdict = PairedGate.Evaluate(comparison, Defaults);

        Assert.Equal(0, verdict.ExitCode);
        Assert.Empty(verdict.Blocks);
        Assert.Empty(verdict.Refusals);
        Assert.Equal(0.25 / 36, comparison.FaithfulnessDrop, precision: 12);
        Assert.Equal(0.03 / 40, comparison.CorrectnessDrop, precision: 12);
        Assert.Equal(-0.021, comparison.FaithfulnessDelta.Interval.Lower, precision: 3);
        Assert.Equal(1, comparison.PassFlips.BaselinePassCandidateFail);
    }
}
