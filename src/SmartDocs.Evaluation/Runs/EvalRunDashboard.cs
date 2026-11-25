using System.Globalization;

namespace SmartDocs.Evaluation.Runs;

/// <summary>One file of an eval-run folder: the run it holds, or why it could not be read.</summary>
/// <param name="FileName">The file name, without its folder.</param>
/// <param name="Run">The run; <see langword="null"/> when the file is not a readable schema 4 run.</param>
/// <param name="Error">Why the file was not read; <see langword="null"/> when <paramref name="Run"/> is set.</param>
public sealed record EvalRunFile(string FileName, EvalRunRecord? Run, string? Error);

/// <summary>
/// The absolute release floor a run is held to on the dashboard: the same rule as
/// <c>eval-runner --min-pass-rate/--min-correctness</c>. A run with a judge error is not
/// checked (its pass rate would leave the ungraded cases out).
/// </summary>
/// <param name="MinPassRate">Minimum pass / (pass + fail); <see langword="null"/> = not checked.</param>
/// <param name="MinCorrectness">Minimum mean correctness over every case; <see langword="null"/> = not checked.</param>
public sealed record ReleaseFloorSettings(double? MinPassRate = null, double? MinCorrectness = null)
{
    /// <summary>Whether any minimum is set.</summary>
    public bool IsSet => MinPassRate is not null || MinCorrectness is not null;
}

/// <summary>A verdict as the dashboard shows it.</summary>
public enum DashboardVerdict
{
    /// <summary>Nothing to check (no floor configured, or no baseline chosen).</summary>
    NotChecked,

    /// <summary>The run clears the rule.</summary>
    Pass,

    /// <summary>The rule blocks the run.</summary>
    Block,

    /// <summary>The rule cannot be applied (judge errors, or runs that cannot be compared).</summary>
    Refused,
}

/// <summary>
/// The figures of one run, read from its record alone: outcome counts, pass rate with its
/// 95% Wilson interval, mean correctness and faithfulness, and the release-floor verdict.
/// </summary>
/// <param name="Identity">The run identity.</param>
/// <param name="Cases">The number of cases.</param>
/// <param name="Pass">Cases that passed.</param>
/// <param name="Fail">Cases that failed.</param>
/// <param name="Unscored">Cases the judge found nothing to score in.</param>
/// <param name="JudgeError">Cases the judge could not grade.</param>
/// <param name="PassRate">Pass / (pass + fail); 0 when nothing was scored.</param>
/// <param name="PassRateInterval">The 95% Wilson interval of <paramref name="PassRate"/>; <see langword="null"/> when nothing was scored.</param>
/// <param name="MeanCorrectness">Mean reference correctness over every case (unanswered = 0), as the floor reads it.</param>
/// <param name="MeanFaithfulness">Mean faithfulness over the answerable cases (unanswered = 0), as the gate reads it.</param>
/// <param name="NumberContradictions">Cases whose answer contradicts a reference number.</param>
/// <param name="Floor">The release-floor verdict.</param>
/// <param name="FloorReasons">Why the floor blocked or refused; empty on a pass.</param>
public sealed record EvalRunSummary(
    EvalRunIdentity Identity,
    int Cases,
    int Pass,
    int Fail,
    int Unscored,
    int JudgeError,
    double PassRate,
    ConfidenceInterval? PassRateInterval,
    double MeanCorrectness,
    double MeanFaithfulness,
    int NumberContradictions,
    DashboardVerdict Floor,
    IReadOnlyList<string> FloorReasons)
{
    /// <summary>Summarize <paramref name="run"/> and hold it to <paramref name="floor"/>.</summary>
    public static EvalRunSummary From(EvalRunRecord run, ReleaseFloorSettings? floor = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        int pass = run.Count(CaseOutcome.Pass), fail = run.Count(CaseOutcome.Fail);
        int unscored = run.Count(CaseOutcome.Unscored), judgeErrors = run.Count(CaseOutcome.JudgeError);
        var interval = pass + fail == 0 ? (ConfidenceInterval?)null : StatisticalSignificance.WilsonInterval(pass, pass + fail);
        var correctness = run.Cases.Count == 0 ? 0 : run.Cases.Average(c => c.Correctness);
        var answerable = run.Cases.Where(c => !c.ExpectAbstain).ToList();
        var faithfulness = answerable.Count == 0 ? 0 : answerable.Average(c => c.Faithfulness);
        var contradictions = run.Cases.Count(c => !c.NumbersConsistent);
        var (verdict, reasons) = Check(floor, run.PassRate, correctness, pass, fail, judgeErrors);
        return new EvalRunSummary(run.Identity, run.Cases.Count, pass, fail, unscored, judgeErrors,
            run.PassRate, interval, correctness, faithfulness, contradictions, verdict, reasons);
    }

    private static (DashboardVerdict, IReadOnlyList<string>) Check(
        ReleaseFloorSettings? floor, double passRate, double correctness, int pass, int fail, int judgeErrors)
    {
        if (floor is null || !floor.IsSet)
        {
            return (DashboardVerdict.NotChecked, []);
        }
        var ic = CultureInfo.InvariantCulture;
        if (judgeErrors > 0)
        {
            return (DashboardVerdict.Refused, [string.Create(ic, $"{judgeErrors} judge error(s): the floor is not checked on a partly graded run")]);
        }
        var reasons = new List<string>();
        if (floor.MinPassRate is { } minPass && passRate < minPass)
        {
            reasons.Add(string.Create(ic, $"pass rate {passRate:P1} is below the floor {minPass:P1} ({pass} pass, {fail} fail)"));
        }
        if (floor.MinCorrectness is { } minCorrect && correctness < minCorrect)
        {
            reasons.Add(string.Create(ic, $"correctness {correctness:F3} is below the floor {minCorrect:F3}"));
        }
        return (reasons.Count == 0 ? DashboardVerdict.Pass : DashboardVerdict.Block, reasons);
    }
}

/// <summary>How one case changed between a baseline and a candidate run.</summary>
public enum CaseChange
{
    /// <summary>Same outcome, same scores.</summary>
    Same,

    /// <summary>Same outcome, different scores or answer.</summary>
    Changed,

    /// <summary>Passed in the baseline, not in the candidate.</summary>
    Regressed,

    /// <summary>Did not pass in the baseline, passes in the candidate.</summary>
    Fixed,

    /// <summary>Only the baseline has the case.</summary>
    OnlyInBaseline,

    /// <summary>Only the candidate has the case.</summary>
    OnlyInCandidate,
}

/// <summary>One row of a per-case diff.</summary>
/// <param name="CaseId">The case.</param>
/// <param name="Change">How it changed.</param>
/// <param name="Baseline">The baseline's record; <see langword="null"/> when only the candidate has it.</param>
/// <param name="Candidate">The candidate's record; <see langword="null"/> when only the baseline has it.</param>
public sealed record CaseDiff(string CaseId, CaseChange Change, EvalCaseRecord? Baseline, EvalCaseRecord? Candidate)
{
    /// <summary>Candidate minus baseline correctness; <see langword="null"/> for a one-sided row.</summary>
    public double? CorrectnessDelta => Baseline is null || Candidate is null ? null : Candidate.Correctness - Baseline.Correctness;

    /// <summary>Candidate minus baseline faithfulness; <see langword="null"/> for a one-sided row.</summary>
    public double? FaithfulnessDelta => Baseline is null || Candidate is null ? null : Candidate.Faithfulness - Baseline.Faithfulness;
}

/// <summary>
/// A candidate run against a baseline: the regression-gate verdict (the same
/// <see cref="PairedComparer"/> and <see cref="PairedGate"/> the eval runner uses) and the
/// per-case diff, regressions first.
/// </summary>
/// <param name="Gate">The gate verdict.</param>
/// <param name="GateReasons">The blocks or refusals; empty on a pass.</param>
/// <param name="Cases">Every case of either run, regressions first, then fixes, changes and the rest.</param>
public sealed record EvalRunComparison(DashboardVerdict Gate, IReadOnlyList<string> GateReasons, IReadOnlyList<CaseDiff> Cases)
{
    /// <summary>Compare <paramref name="candidate"/> with <paramref name="baseline"/> under <paramref name="thresholds"/> (the gate defaults when <see langword="null"/>).</summary>
    public static EvalRunComparison Compare(EvalRunRecord baseline, EvalRunRecord candidate, GateThresholds? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        var verdict = PairedGate.Evaluate(PairedComparer.Compare(baseline, candidate), thresholds ?? new GateThresholds());
        var gate = verdict.ExitCode switch
        {
            GateVerdict.Pass => DashboardVerdict.Pass,
            GateVerdict.Block => DashboardVerdict.Block,
            _ => DashboardVerdict.Refused,
        };
        IReadOnlyList<string> reasons = [.. verdict.Refusals, .. verdict.Blocks];

        var before = baseline.Cases.GroupBy(c => c.CaseId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var after = candidate.Cases.GroupBy(c => c.CaseId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var rows = new List<CaseDiff>();
        foreach (var id in candidate.Cases.Select(c => c.CaseId).Concat(baseline.Cases.Select(c => c.CaseId)).Distinct(StringComparer.Ordinal))
        {
            before.TryGetValue(id, out var b);
            after.TryGetValue(id, out var a);
            rows.Add(new CaseDiff(id, ChangeOf(b, a), b, a));
        }
        return new EvalRunComparison(gate, reasons, [.. rows.OrderBy(r => r.Change switch
        {
            CaseChange.Regressed => 0,
            CaseChange.Fixed => 1,
            CaseChange.OnlyInBaseline or CaseChange.OnlyInCandidate => 2,
            CaseChange.Changed => 3,
            _ => 4,
        })]);
    }

    private static CaseChange ChangeOf(EvalCaseRecord? baseline, EvalCaseRecord? candidate)
    {
        if (baseline is null)
        {
            return CaseChange.OnlyInCandidate;
        }
        if (candidate is null)
        {
            return CaseChange.OnlyInBaseline;
        }
        var passedBefore = baseline.Outcome == CaseOutcome.Pass;
        var passesNow = candidate.Outcome == CaseOutcome.Pass;
        if (passedBefore && !passesNow)
        {
            return CaseChange.Regressed;
        }
        if (!passedBefore && passesNow)
        {
            return CaseChange.Fixed;
        }
        return baseline.Outcome == candidate.Outcome
            && baseline.Correctness.Equals(candidate.Correctness)
            && baseline.Faithfulness.Equals(candidate.Faithfulness)
            && string.Equals(baseline.AnswerText, candidate.AnswerText, StringComparison.Ordinal)
                ? CaseChange.Same
                : CaseChange.Changed;
    }
}

/// <summary>
/// Reads the eval-runner's run records from a folder, read-only: every <c>*.jsonl</c>
/// (written by <c>--record</c>) and every <c>*.json</c> baseline (written by
/// <c>--write-baseline</c>, such as <c>eval-baseline.json</c>). A file that is not a
/// schema 4 run (a report, a torn record) is listed with the reason instead of failing
/// the folder.
/// </summary>
public static class EvalRunCatalog
{
    /// <summary>The runs of <paramref name="folder"/> (top level only), newest start first; unreadable files last, by name.</summary>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public static async Task<IReadOnlyList<EvalRunFile>> LoadAsync(string folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The eval-run folder '{folder}' does not exist.");
        }
        var files = new List<EvalRunFile>();
        foreach (var path in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            var extension = Path.GetExtension(path);
            if (!extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try
            {
                var run = extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase)
                    ? await JsonlEvalRunReader.ReadAsync(path, cancellationToken).ConfigureAwait(false)
                    : EvalRunJson.Deserialize(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
                files.Add(new EvalRunFile(name, run, null));
            }
            catch (InvalidDataException ex)
            {
                files.Add(new EvalRunFile(name, null, ex.Message));
            }
        }
        return [.. files.OrderBy(f => f.Run is null).ThenByDescending(f => f.Run?.Identity.StartedUtc).ThenBy(f => f.FileName, StringComparer.Ordinal)];
    }
}
