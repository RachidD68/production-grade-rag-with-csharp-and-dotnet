using System.Globalization;
using System.Text;
using SmartDocs.Evaluation;
using SmartDocs.Evaluation.Runs;

namespace RagInDotNet.Samples.MeasuredBaseline;

/// <summary>What one sample run measured.</summary>
/// <param name="K3">The K=3 run.</param>
/// <param name="K5">The K=5 run: the configuration the gold set's manifest pins.</param>
/// <param name="K5Rerun">The K=5 configuration run a second time.</param>
/// <param name="KChange">K=3 (baseline) paired with K=5 (candidate), case by case.</param>
/// <param name="KChangeVerdict">The gate's verdict on that pair: refused, because K is part of the identity.</param>
/// <param name="Rerun">K=5 paired with its re-run.</param>
/// <param name="RerunVerdict">The gate's verdict on the re-run.</param>
/// <param name="RecordFiles">The three JSONL run records, in the order K=3, K=5, K=5 re-run.</param>
internal sealed record BaselineReport(
    EvalRunRecord K3,
    EvalRunRecord K5,
    EvalRunRecord K5Rerun,
    PairedComparison KChange,
    GateVerdict KChangeVerdict,
    PairedComparison Rerun,
    GateVerdict RerunVerdict,
    IReadOnlyList<string> RecordFiles);

/// <summary>
/// The Chapter 3 experiment: record the gold set at K=3 and at K=5, compare the two
/// runs case by case, and re-run K=5 to show what an unchanged system looks like to
/// the gate.
/// </summary>
internal static class BaselineExperiment
{
    private static readonly string[] RecordFileNames = ["baseline-k3.jsonl", "baseline-k5.jsonl", "baseline-k5-rerun.jsonl"];

    public static async Task<BaselineReport> RunAsync(
        BaselineData data, string outputDirectory, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        time ??= TimeProvider.System;
        Directory.CreateDirectory(outputDirectory);

        string[] files = [.. RecordFileNames.Select(f => Path.Combine(outputDirectory, f))];
        var k3 = await RecordAsync(data, 3, files[0], time, cancellationToken).ConfigureAwait(false);
        var k5 = await RecordAsync(data, 5, files[1], time, cancellationToken).ConfigureAwait(false);
        var rerun = await RecordAsync(data, 5, files[2], time, cancellationToken).ConfigureAwait(false);

        var thresholds = new GateThresholds();
        var kChange = PairedComparer.Compare(k3, k5);
        var same = PairedComparer.Compare(k5, rerun);
        return new BaselineReport(
            k3, k5, rerun,
            kChange, PairedGate.Evaluate(kChange, thresholds),
            same, PairedGate.Evaluate(same, thresholds),
            files);
    }

    private static async Task<EvalRunRecord> RecordAsync(BaselineData data, int k, string path, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var recorder = new JsonlEvalResultRecorder(path);
        return await BaselineRun.RunAsync(data, k, recorder, time, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The report as Markdown: one row per run, then both comparisons and their verdicts.</summary>
    public static string ToMarkdown(BaselineReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var ic = CultureInfo.InvariantCulture;
        var md = new StringBuilder();
        var identity = report.K5.Identity;
        md.AppendLine("# Measured baseline")
            .AppendLine()
            .AppendLine(ic, $"Gold set `{identity.GoldSetName}` ({report.K5.Cases.Count} cases), generator `{identity.Generator}`, judge `{identity.Judge}`.")
            .AppendLine()
            .AppendLine("| Run | Pass | Fail | Unscored | Judge error | Hit rate | Answer rate | Pass rate |")
            .AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var (label, run) in new[] { ("K=3", report.K3), ("K=5", report.K5), ("K=5 re-run", report.K5Rerun) })
        {
            md.AppendLine(ic,
                $"| {label} | {run.Count(CaseOutcome.Pass)} | {run.Count(CaseOutcome.Fail)} | {run.Count(CaseOutcome.Unscored)} | {run.Count(CaseOutcome.JudgeError)} | {run.HitRate:0.000} | {run.AnswerRate:0.000} | {run.PassRate:0.000} |");
        }
        AppendComparison(md, "K=3 (baseline) against K=5 (candidate)", report.KChange, report.KChangeVerdict);
        AppendComparison(md, "K=5 against its re-run", report.Rerun, report.RerunVerdict);
        return md.ToString();
    }

    private static void AppendComparison(StringBuilder md, string title, PairedComparison c, GateVerdict verdict)
    {
        var ic = CultureInfo.InvariantCulture;
        md.AppendLine()
            .AppendLine(ic, $"## {title}")
            .AppendLine()
            .AppendLine(ic, $"- {c.Pairs.Count} pairs; outcome flips: {Flips(c.PassFlips)}; hit flips: {Flips(c.HitFlips)}.")
            .AppendLine(ic, $"- Drops (baseline minus candidate): hit rate {c.HitRateDrop:+0.000;-0.000;0.000}, faithfulness {c.FaithfulnessDrop:+0.000;-0.000;0.000}, correctness {c.CorrectnessDrop:+0.000;-0.000;0.000}, answer rate {c.AnswerRateDrop:+0.000;-0.000;0.000}.")
            .AppendLine(ic, $"- Unscored pairs: {c.UnscoredPairs}; judge-error pairs: {c.JudgeErrorPairs}.");
        var outcome = verdict.ExitCode switch
        {
            GateVerdict.Pass => "pass",
            GateVerdict.Block => "block",
            _ => "refused",
        };
        md.AppendLine(ic, $"- Gate: **{outcome}** (exit {verdict.ExitCode}).");
        foreach (var reason in verdict.Refusals.Concat(verdict.Blocks))
        {
            md.AppendLine(ic, $"  - {reason}");
        }
    }

    private static string Flips(McNemarResult r) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{r.BaselineFailCandidatePass} fixed, {r.BaselinePassCandidateFail} broken (McNemar p = {r.PValue:0.000})");
}
