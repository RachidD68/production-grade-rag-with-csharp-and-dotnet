using RagInDotNet.Tools.EvalRunner;
using SmartDocs.Evaluation.Runs;
using static SmartDocs.EvalTests.TestSupport;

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

    [Theory]
    [InlineData("ci.yml")]
    [InlineData("deploy-prod.yml")]
    public void Workflow_eval_gate_commands_parse_without_deprecated_options(string workflow)
    {
        const string command = "dotnet run --project tools/eval-runner";
        var text = File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", workflow));
        // The first occurrence that is a step, not a comment quoting the command.
        var start = text.IndexOf(command, StringComparison.Ordinal);
        while (start >= 0 && text[(text.LastIndexOf('\n', start) + 1)..start].TrimStart().StartsWith('#'))
        {
            start = text.IndexOf(command, start + command.Length, StringComparison.Ordinal);
        }
        Assert.True(start >= 0, $"{workflow} does not run the eval runner");

        // The folded `run: >-` block ends at the next step or a blank line.
        var block = text[start..];
        var end = new[] { block.IndexOf("\n      - ", StringComparison.Ordinal), block.IndexOf("\n\n", StringComparison.Ordinal) }
            .Where(i => i > 0).DefaultIfEmpty(block.Length).Min();
        var tokens = block[..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var args = tokens.SkipWhile(t => t != "--").Skip(1).ToArray();

        Assert.True(EvalOptions.TryParse(args, out var options, out var error), error);
        Assert.True(options.Gate);
        Assert.Empty(options.Warnings);
    }
}
