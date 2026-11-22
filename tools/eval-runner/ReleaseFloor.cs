using System.Globalization;
using SmartDocs.Evaluation.Runs;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>
/// The absolute release floor, separate from the regression gate. The gate
/// compares a run with its baseline and blocks when the run got worse; a run
/// that matches a poor baseline passes it. The floor compares the run with fixed
/// minimums and blocks when the run is not good enough, whatever the baseline says.
/// Both are checked when both are configured; the stricter exit code wins.
/// </summary>
/// <param name="MinPassRate">Minimum pass / (pass + fail), in [0, 1]; <see langword="null"/> = not checked.</param>
/// <param name="MinCorrectness">Minimum mean reference correctness over every case, in [0, 1]; <see langword="null"/> = not checked.</param>
internal sealed record ReleaseFloor(double? MinPassRate = null, double? MinCorrectness = null)
{
    /// <summary>Whether any minimum is configured.</summary>
    public bool IsSet => MinPassRate is not null || MinCorrectness is not null;

    /// <summary>Check <paramref name="run"/> against the floor.</summary>
    public ReleaseFloorVerdict Evaluate(EvalRunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);

        // A case the judge could not grade is neither a pass nor a fail; a pass rate
        // that leaves it out could clear the floor on the cases that happened to grade.
        int judgeErrors = run.Count(CaseOutcome.JudgeError);
        if (judgeErrors > 0)
        {
            return new ReleaseFloorVerdict(ExitCodes.Invalid, [],
                $"this run has {judgeErrors} judge error(s); the floor is not checked on a partly graded run.");
        }

        var ic = CultureInfo.InvariantCulture;
        var blocks = new List<string>();
        double passRate = run.PassRate;
        double correctness = run.Cases.Count == 0 ? 0 : run.Cases.Average(c => c.Correctness);
        if (MinPassRate is { } minPass && passRate < minPass)
        {
            blocks.Add($"pass rate {passRate.ToString("P1", ic)} is below the floor {minPass.ToString("P1", ic)} " +
                $"({run.Count(CaseOutcome.Pass)} pass, {run.Count(CaseOutcome.Fail)} fail)");
        }
        if (MinCorrectness is { } minCorrect && correctness < minCorrect)
        {
            blocks.Add($"correctness {correctness.ToString("F3", ic)} is below the floor {minCorrect.ToString("F3", ic)} " +
                "(mean over every case)");
        }
        return new ReleaseFloorVerdict(blocks.Count == 0 ? ExitCodes.Pass : ExitCodes.Block, blocks, Refusal: null)
        {
            PassRate = passRate,
            Correctness = correctness,
        };
    }

    /// <summary>Evaluate and print the floor decision; return its exit code.</summary>
    public int Report(EvalRunRecord run, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var verdict = Evaluate(run);
        if (verdict.Refusal is { } refusal)
        {
            output.WriteLine($"RELEASE FLOOR: INVALID — {refusal}");
            return verdict.ExitCode;
        }
        if (verdict.Blocks.Count == 0)
        {
            var ic = CultureInfo.InvariantCulture;
            var parts = new List<string>();
            if (MinPassRate is { } p)
            {
                parts.Add($"pass rate {verdict.PassRate.ToString("P1", ic)} >= {p.ToString("P1", ic)}");
            }
            if (MinCorrectness is { } c)
            {
                parts.Add($"correctness {verdict.Correctness.ToString("F3", ic)} >= {c.ToString("F3", ic)}");
            }
            output.WriteLine($"RELEASE FLOOR: PASS — {string.Join("; ", parts)}.");
            return verdict.ExitCode;
        }
        foreach (var block in verdict.Blocks)
        {
            output.WriteLine($"RELEASE FLOOR: BLOCK — {block}.");
        }
        return verdict.ExitCode;
    }
}

/// <summary>The floor's decision: an exit code, the minimums the run missed, or why it was not checked.</summary>
internal sealed record ReleaseFloorVerdict(int ExitCode, IReadOnlyList<string> Blocks, string? Refusal)
{
    public double PassRate { get; init; }

    public double Correctness { get; init; }
}
