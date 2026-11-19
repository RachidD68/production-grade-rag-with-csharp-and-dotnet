using RagInDotNet.Tools.EvalRunner;

namespace SmartDocs.EvalTests;

public sealed class EvalOptionsTests
{
    [Fact]
    public void Defaults_are_offline_report_only()
    {
        Assert.True(EvalOptions.TryParse([], out var o, out _));

        Assert.Equal(ClientKind.Offline, o.Generator);
        Assert.Equal(ClientKind.Offline, o.Judge);
        Assert.Null(o.EffectiveBaselinePath);
        Assert.False(o.BootstrapBaseline);
    }

    [Fact]
    public void Gate_compares_against_the_committed_baseline_and_never_bootstraps_implicitly()
    {
        Assert.True(EvalOptions.TryParse(["--gate"], out var o, out _));

        Assert.Equal(EvalOptions.DefaultBaselinePath, o.EffectiveBaselinePath);
        Assert.False(o.BootstrapBaseline);
    }

    [Fact]
    public void Thresholds_are_named_after_what_they_compare()
    {
        Assert.True(EvalOptions.TryParse(
            ["--max-hit-rate-drop", "0.1", "--max-faithfulness-drop", "0.2", "--max-answer-rate-drop", "0.3",
                "--max-correctness-drop", "0.4"],
            out var o, out _));

        Assert.Equal(new GateThresholds(0.1, 0.2, 0.3, MaxCorrectnessDrop: 0.4), o.Thresholds);
        Assert.Empty(o.Warnings);
    }

    [Fact]
    public void Deprecated_threshold_names_still_work_and_warn()
    {
        Assert.True(EvalOptions.TryParse(
            ["--gate", "--recall-threshold", "0.02", "--faithfulness-threshold", "0.03"], out var o, out _));

        Assert.Equal(0.02, o.Thresholds.MaxHitRateDrop);
        Assert.Equal(0.03, o.Thresholds.MaxFaithfulnessDrop);
        Assert.Contains(o.Warnings, w => w.Contains("hit-rate", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--generator", "gpt")]
    [InlineData("--max-hit-rate-drop", "lots")]
    [InlineData("--max-hit-rate-drop", "-1")]
    [InlineData("--baseline")]
    [InlineData("--max-correctness-drop", "-0.1")]
    public void Bad_arguments_are_rejected(params string[] args)
    {
        Assert.False(EvalOptions.TryParse(args, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Generator_and_judge_can_be_configured()
    {
        Assert.True(EvalOptions.TryParse(["--generator", "configured", "--judge", "CONFIGURED"], out var o, out _));

        Assert.Equal(ClientKind.Configured, o.Generator);
        Assert.Equal(ClientKind.Configured, o.Judge);
    }
}
