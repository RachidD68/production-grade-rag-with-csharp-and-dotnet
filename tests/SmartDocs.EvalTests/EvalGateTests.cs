using RagInDotNet.Tools.EvalRunner;
using static SmartDocs.EvalTests.TestSupport;

namespace SmartDocs.EvalTests;

/// <summary>The blocking and refusal rules of <see cref="EvalGate"/>, on synthetic runs.</summary>
public sealed class EvalGateTests
{
    private static readonly GateThresholds Lenient = new(MaxHitRateDrop: 1, MaxFaithfulnessDrop: 1, MaxAnswerRateDrop: 1);

    private static int Compare(EvalBaseline baseline, EvalRunReport current, GateThresholds? t, out string output)
    {
        using var writer = new StringWriter();
        var code = EvalGate.Compare(baseline, current, t ?? new GateThresholds(), writer);
        output = writer.ToString();
        return code;
    }

    [Fact]
    public void An_unchanged_run_passes()
    {
        var report = Report(Cases(12, i => Case($"c{i}")));

        Assert.Equal(ExitCodes.Pass, Compare(EvalBaseline.FromReport(report), report, null, out var output));
        Assert.Contains("GATE: PASS", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Baseline_rows_are_paired_by_case_id_not_by_position()
    {
        var current = Report(Cases(12, i => Case($"c{i}", hit: i != 3, faithfulness: i == 3 ? 0.5 : 1.0)));
        var baseline = EvalBaseline.FromReport(current);
        var reversed = baseline with { Cases = [.. baseline.Cases.Reverse()] };

        Assert.Equal(ExitCodes.Pass, Compare(reversed, current, null, out var output));
        Assert.DoesNotContain("changed", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_changed_case_is_reported_by_its_id()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(12, i => Case($"c{i}"))));
        var current = Report(Cases(12, i => Case($"c{i}", hit: i != 7)));

        Compare(baseline, current, Lenient, out var output);

        Assert.Contains("changed c7: hit True->False", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Different_case_ids_are_refused()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(12, i => Case($"c{i}"))));
        var current = Report(Cases(12, i => Case(i == 0 ? "renamed" : $"c{i}")));

        Assert.Equal(ExitCodes.Invalid, Compare(baseline, current, null, out var output));
        Assert.Contains("case ids differ", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_baseline_listing_a_case_twice_is_refused()
    {
        var report = Report(Cases(3, i => Case($"c{i}")));
        var baseline = EvalBaseline.FromReport(report);
        var duplicated = baseline with { Cases = [.. baseline.Cases, baseline.Cases[0]] };

        Assert.Equal(ExitCodes.Invalid, Compare(duplicated, report, null, out _));
    }

    [Fact]
    public void A_baseline_with_fewer_rows_is_refused_instead_of_throwing()
    {
        // The old runner checked only the faithfulness list length, so a short
        // hit list threw inside McNemar instead of returning exit code 2.
        var report = Report(Cases(12, i => Case($"c{i}")));
        var baseline = EvalBaseline.FromReport(report);
        var shorter = baseline with { Cases = [.. baseline.Cases.Take(2)] };

        Assert.Equal(ExitCodes.Invalid, Compare(shorter, report, null, out _));
    }

    [Theory]
    [InlineData("generator")]
    [InlineData("judge")]
    [InlineData("k")]
    [InlineData("fingerprint")]
    [InlineData("schema")]
    public void A_baseline_recorded_under_another_identity_is_refused(string field)
    {
        var report = Report(Cases(12, i => Case($"c{i}")));
        var baseline = EvalBaseline.FromReport(report);
        baseline = field switch
        {
            "generator" => baseline with { Generator = "configured:AzureOpenAI/some-deployment" },
            "judge" => baseline with { Judge = "configured:AzureOpenAI/some-deployment" },
            "k" => baseline with { K = 10 },
            "fingerprint" => baseline with { CorpusFingerprint = "sha256:other" },
            _ => baseline with { SchemaVersion = 1 },
        };

        Assert.Equal(ExitCodes.Invalid, Compare(baseline, report, null, out _));
    }

    [Fact]
    public void Significant_retrieval_hit_regressions_block_even_when_thresholds_allow_them()
    {
        // 20 cases, 8 hits lost and none gained: McNemar p ~ 0.013.
        var baseline = EvalBaseline.FromReport(Report(Cases(20, i => Case($"c{i}"))));
        var current = Report(Cases(20, i => Case($"c{i}", hit: i >= 8)));

        Assert.Equal(ExitCodes.Block, Compare(baseline, current, Lenient, out var output));
        Assert.Contains("retrieval hits regressed (McNemar", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Balanced_hit_flips_do_not_block_on_McNemar()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(20, i => Case($"c{i}", hit: i >= 4))));
        var current = Report(Cases(20, i => Case($"c{i}", hit: i < 4 || i >= 8)));

        Assert.Equal(ExitCodes.Pass, Compare(baseline, current, Lenient, out _));
    }

    [Fact]
    public void Significant_answer_regressions_block()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(20, i => Case($"c{i}"))));
        var current = Report(Cases(20, i => i < 8 ? Case($"c{i}", status: AnswerStatus.Empty, faithfulness: 0) : Case($"c{i}")));

        Assert.Equal(ExitCodes.Block, Compare(baseline, current, Lenient, out var output));
        Assert.Contains("answered cases regressed (McNemar", output, StringComparison.Ordinal);
        Assert.Contains("faithfulness regressed", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_paired_faithfulness_regression_blocks()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(20, i => Case($"c{i}"))));
        var current = Report(Cases(20, i => Case($"c{i}", faithfulness: 0.5)));

        Assert.Equal(ExitCodes.Block, Compare(baseline, current, Lenient, out var output));
        Assert.Contains("faithfulness regressed and the paired delta's CI lies below zero", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_paired_correctness_regression_blocks_even_when_faithfulness_holds()
    {
        // Every answer stays answered and "faithful"; half of them now state a wrong number.
        var baseline = EvalBaseline.FromReport(Report(Cases(20, i => Case($"c{i}", correctness: 0.8))));
        var current = Report(Cases(20, i => Case($"c{i}", correctness: i % 2 == 0 ? 0.0 : 0.8)));

        Assert.Equal(ExitCodes.Block, Compare(baseline, current, Lenient with { MaxCorrectnessDrop = 1 }, out var output));
        Assert.Contains("reference correctness regressed and the paired delta's CI lies below zero", output, StringComparison.Ordinal);
        Assert.DoesNotContain("faithfulness regressed", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_correctness_drop_beyond_the_tolerance_blocks()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(12, i => Case($"c{i}", correctness: 0.8))));
        var current = Report(Cases(12, i => Case($"c{i}", correctness: i == 0 ? 0.0 : 0.8)));

        Assert.Equal(ExitCodes.Block, Compare(baseline, current, null, out var output));
        Assert.Contains("reference correctness dropped beyond --max-correctness-drop", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_correctness_gain_does_not_block()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(20, i => Case($"c{i}", correctness: 0.5))));
        var current = Report(Cases(20, i => Case($"c{i}", correctness: 0.9)));

        Assert.Equal(ExitCodes.Pass, Compare(baseline, current, null, out _));
    }

    [Fact]
    public void Losing_one_answer_blocks_under_the_default_answer_rate_tolerance()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(12, i => Case($"c{i}"))));
        var current = Report(Cases(12, i => i == 0 ? Case("c0", status: AnswerStatus.Abstained, faithfulness: 0) : Case($"c{i}")));

        Assert.Equal(ExitCodes.Block, Compare(baseline, current, null, out var output));
        Assert.Contains("answer rate dropped beyond --max-answer-rate-drop", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Threshold_messages_name_the_quantity_they_compare()
    {
        var baseline = EvalBaseline.FromReport(Report(Cases(12, i => Case($"c{i}"))));
        var current = Report(Cases(12, i => Case($"c{i}", hit: i != 0)));

        Assert.Equal(ExitCodes.Block, Compare(baseline, current, null, out var output));
        Assert.Contains("hit-rate dropped beyond --max-hit-rate-drop", output, StringComparison.Ordinal);
        Assert.DoesNotContain("recall", output, StringComparison.OrdinalIgnoreCase);
    }
}
