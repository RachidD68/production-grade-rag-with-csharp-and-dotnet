using RagInDotNet.Tools.EvalRunner;
using SmartDocs.Evaluation.Runs;
using static SmartDocs.EvalTests.TestSupport;

namespace SmartDocs.EvalTests;

/// <summary>
/// The absolute release floor: a run must clear a minimum pass rate and a minimum
/// mean correctness, whatever the baseline says. The regression gate asks "did
/// this change make things worse?"; the floor asks "is this good enough to ship?".
/// </summary>
public sealed class ReleaseFloorTests
{
    private static async Task<(int Code, string Output, string Error)> RunAsync(EvalOptions options, EvalClients? clients = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await EvalCommand.RunAsync(options, clients ?? EvalClients.Offline(), output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public void Floor_options_parse_into_a_release_floor()
    {
        Assert.True(EvalOptions.TryParse(["--min-pass-rate", "0.8", "--min-correctness", "0.6"], out var o, out var error), error);

        Assert.Equal(new ReleaseFloor(MinPassRate: 0.8, MinCorrectness: 0.6), o.Floor);
        Assert.True(o.Floor.IsSet);
    }

    [Fact]
    public void No_floor_is_set_by_default()
    {
        Assert.True(EvalOptions.TryParse(["--gate"], out var o, out _));

        Assert.False(o.Floor.IsSet);
    }

    [Theory]
    [InlineData("--min-pass-rate", "1.5")]
    [InlineData("--min-pass-rate", "-0.1")]
    [InlineData("--min-correctness", "high")]
    [InlineData("--min-correctness")]
    [InlineData("--judge-config")]
    public void Bad_floor_and_judge_config_arguments_are_rejected(params string[] args)
    {
        Assert.False(EvalOptions.TryParse(args, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Judge_config_needs_a_configured_judge()
    {
        Assert.False(EvalOptions.TryParse(["--judge-config", "judge.json"], out _, out var error));
        Assert.Contains("--judge configured", error, StringComparison.Ordinal);

        Assert.True(EvalOptions.TryParse(
            ["--generator", "configured", "--config", "gen.json", "--judge", "configured", "--judge-config", "judge.json"],
            out var o, out var ok), ok);
        Assert.Equal("gen.json", o.ConfigPath);
        Assert.Equal("judge.json", o.JudgeConfigPath);
    }

    [Fact]
    public void A_run_at_or_above_the_floor_passes()
    {
        var run = Report(Cases(10, i => i < 8 ? Case($"c{i}") : Case($"c{i}", answer: AnswerKind.Empty)));

        var verdict = new ReleaseFloor(MinPassRate: 0.8, MinCorrectness: 0.8).Evaluate(run);

        Assert.Equal(ExitCodes.Pass, verdict.ExitCode);
        Assert.Empty(verdict.Blocks);
    }

    [Fact]
    public void A_run_below_either_floor_blocks_and_names_the_metric()
    {
        var run = Report(Cases(10, i => i < 7 ? Case($"c{i}") : Case($"c{i}", answer: AnswerKind.Empty)));

        var verdict = new ReleaseFloor(MinPassRate: 0.8, MinCorrectness: 0.75).Evaluate(run);

        Assert.Equal(ExitCodes.Block, verdict.ExitCode);
        Assert.Equal(2, verdict.Blocks.Count);
        Assert.Contains(verdict.Blocks, b => b.StartsWith("pass rate 70.0 % is below the floor 80.0 %", StringComparison.Ordinal));
        Assert.Contains(verdict.Blocks, b => b.StartsWith("correctness 0.700 is below the floor 0.750", StringComparison.Ordinal));
    }

    [Fact]
    public void A_run_with_judge_errors_cannot_clear_the_floor()
    {
        var run = Report(Cases(10, i => i == 3 ? Case("c3", faithfulness: 0, outcome: CaseOutcome.JudgeError) : Case($"c{i}")));

        var verdict = new ReleaseFloor(MinPassRate: 0.5).Evaluate(run);

        Assert.Equal(ExitCodes.Invalid, verdict.ExitCode);
        Assert.Contains("judge error", verdict.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_offline_run_clears_a_floor_below_it_and_reports_it_apart_from_the_gate()
    {
        var (code, output, _) = await RunAsync(new EvalOptions
        {
            Gate = true,
            BaselinePath = CommittedBaseline(),
            Floor = new ReleaseFloor(MinPassRate: 0.80, MinCorrectness: 0.60),
        });

        Assert.Equal(ExitCodes.Pass, code);
        Assert.Contains("GATE: PASS", output, StringComparison.Ordinal);
        Assert.Contains("RELEASE FLOOR: PASS", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_that_matches_its_baseline_still_blocks_below_the_floor()
    {
        // The offline run IS the baseline, so the regression gate passes; 85% pass rate
        // and 0.688 correctness are still below a 90% / 0.75 floor. Both verdicts print.
        var (code, output, _) = await RunAsync(new EvalOptions
        {
            Gate = true,
            BaselinePath = CommittedBaseline(),
            Floor = new ReleaseFloor(MinPassRate: 0.90, MinCorrectness: 0.75),
        });

        Assert.Equal(ExitCodes.Block, code);
        Assert.Contains("GATE: PASS", output, StringComparison.Ordinal);
        Assert.Contains("RELEASE FLOOR: BLOCK — pass rate 85.0 % is below the floor 90.0 %", output, StringComparison.Ordinal);
        Assert.Contains("RELEASE FLOOR: BLOCK — correctness 0.688 is below the floor 0.750", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_floor_applies_without_a_baseline()
    {
        var (code, output, _) = await RunAsync(new EvalOptions { Floor = new ReleaseFloor(MinPassRate: 0.90) });

        Assert.Equal(ExitCodes.Block, code);
        Assert.DoesNotContain("GATE:", output, StringComparison.Ordinal);
        Assert.Contains("RELEASE FLOOR: BLOCK — pass rate", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_floor_nothing_about_it_is_printed()
    {
        var (_, output, _) = await RunAsync(new EvalOptions());

        Assert.DoesNotContain("RELEASE FLOOR", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_judge_error_refuses_the_floor_check()
    {
        var (code, output, _) = await RunAsync(
            new EvalOptions { Floor = new ReleaseFloor(MinPassRate: 0.10) }, OfflineWithJudge(new ThrowingClient()));

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("RELEASE FLOOR: INVALID", output, StringComparison.Ordinal);
    }
}
