using System.Globalization;
using SmartDocs.Evaluation;
using SmartDocs.Evaluation.Runs;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>
/// One eval-runner invocation: run the harness, print the report, compare with
/// the baseline (failing closed when it is missing), and write the requested
/// files. Separate from <c>Program.cs</c> so tests can drive it end to end.
/// </summary>
internal static class EvalCommand
{
    public static async Task<int> RunAsync(
        EvalOptions options,
        EvalClients clients,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        foreach (var warning in options.Warnings)
        {
            error.WriteLine($"warning: {warning}");
        }

        var corpus = EvalCorpus.BuildChunks();
        if (options.WriteManifest)
        {
            try
            {
                var written = EvalSetLoader.WriteManifest(
                    options.EffectiveEvalSetPath, corpus, DateOnly.FromDateTime(DateTime.UtcNow));
                output.WriteLine(
                    $"Wrote {EvalSetLoader.ManifestPathFor(options.EffectiveEvalSetPath)}: " +
                    $"{written.CaseCount} cases, {written.JsonlSha256}");
                return ExitCodes.Pass;
            }
            catch (EvalSetException ex)
            {
                error.WriteLine($"EVAL SET: INVALID — {ex.Message}");
                return ExitCodes.Invalid;
            }
        }

        EvalSet evalSet;
        try
        {
            evalSet = EvalSetLoader.Load(options.EffectiveEvalSetPath, corpus);
        }
        catch (EvalSetException ex)
        {
            error.WriteLine($"EVAL SET: INVALID — {ex.Message}");
            return ExitCodes.Invalid;
        }

        EvalRunReport report;
        if (options.RecordPath is { } recordPath)
        {
            await using var recorder = new JsonlEvalResultRecorder(recordPath);
            report = await EvalHarness.RunAsync(clients, evalSet, recorder, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            report = await EvalHarness.RunAsync(clients, evalSet, recorder: null, cancellationToken).ConfigureAwait(false);
        }
        Print(report, output);
        if (options.RecordPath is { } recorded)
        {
            output.WriteLine($"Wrote run record to {recorded}");
        }

        int exitCode = ExitCodes.Pass;
        if (options.EffectiveBaselinePath is { } baselinePath)
        {
            if (!File.Exists(baselinePath))
            {
                if (!options.BootstrapBaseline)
                {
                    error.WriteLine(
                        $"GATE: INVALID — no baseline at {baselinePath}. The gate fails closed. " +
                        "Record one deliberately with --write-baseline (or --bootstrap-baseline) and commit it.");
                    return ExitCodes.Invalid;
                }
                if (JudgeErrorRefusal(report.Record) is { } bootstrapRefusal)
                {
                    error.WriteLine($"GATE: INVALID — no baseline written to {baselinePath}: {bootstrapRefusal}");
                    return ExitCodes.Invalid;
                }
                await WriteBaselineAsync(report.Record, baselinePath, cancellationToken).ConfigureAwait(false);
                output.WriteLine($"GATE: PASS (bootstrap) — no baseline at {baselinePath}; wrote one from this run. Commit it.");
            }
            else
            {
                EvalRunRecord baseline;
                try
                {
                    baseline = EvalRunJson.Deserialize(
                        await File.ReadAllTextAsync(baselinePath, cancellationToken).ConfigureAwait(false));
                }
                catch (InvalidDataException ex)
                {
                    output.WriteLine($"GATE: INVALID — baseline {baselinePath}: {ex.Message}");
                    output.WriteLine("Re-record the baseline with --write-baseline after reviewing the change.");
                    return ExitCodes.Invalid;
                }
                exitCode = GateReport.Compare(baseline, report.Record, options.Thresholds, output);
                if (exitCode == ExitCodes.Invalid)
                {
                    return exitCode;
                }
            }
        }

        // The floor is absolute: a run that matches its baseline can still be below it.
        if (options.Floor.IsSet)
        {
            exitCode = Math.Max(exitCode, options.Floor.Report(report.Record, output));
        }

        if (options.WriteBaselinePath is { } writePath)
        {
            if (JudgeErrorRefusal(report.Record) is { } writeRefusal)
            {
                error.WriteLine($"BASELINE: INVALID — not written to {writePath}: {writeRefusal}");
                exitCode = ExitCodes.Invalid;
            }
            else
            {
                await WriteBaselineAsync(report.Record, writePath, cancellationToken).ConfigureAwait(false);
                output.WriteLine($"Wrote baseline to {writePath}");
            }
        }
        if (options.ReportPath is { } reportPath)
        {
            await File.WriteAllTextAsync(reportPath, EvalReportFile.FromReport(report).ToJson() + "\n", cancellationToken)
                .ConfigureAwait(false);
            output.WriteLine($"Wrote per-case report to {reportPath}");
        }

        return exitCode;
    }

    // A baseline is the reference every later run is compared against: a case the judge
    // could not grade has no reference outcome, and PairedGate refuses such a baseline.
    private static string? JudgeErrorRefusal(EvalRunRecord run)
    {
        var errors = run.Cases.Where(c => c.Outcome == CaseOutcome.JudgeError).Select(c => c.CaseId).ToList();
        return errors.Count == 0 ? null
            : $"this run has {errors.Count} judge error(s) [{string.Join(", ", errors)}]; " +
              "a baseline must grade every case. Fix the judge and run again.";
    }

    private static Task WriteBaselineAsync(EvalRunRecord run, string path, CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(path, EvalRunJson.Serialize(run) + "\n", cancellationToken);

    /// <summary>Print the run: identity, the harness check, the real-answer metrics, and the per-case table.</summary>
    public static void Print(EvalRunReport report, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(output);
        int n = report.Cases.Count;
        var ic = CultureInfo.InvariantCulture;

        output.WriteLine("=== eval-runner: SmartDocs HR gold set, offline retrieval ===");
        output.WriteLine(
            $"Corpus: {report.ChunkCount} chunks | Cases: {n} ({report.Answerable.Count} answerable, " +
            $"{report.Unanswerable.Count} unanswerable) | K={report.K} | " +
            $"generator: {report.Generator} | judge: {report.Judge}");
        output.WriteLine($"Run: {report.Record.Identity.RunId} | gold set {report.Record.Identity.GoldSetName} {report.Record.Identity.GoldSetSha256}");
        output.WriteLine($"Corpus fingerprint: {report.CorpusFingerprint}");
        output.WriteLine();

        var r = report.Retrieval;
        output.WriteLine("Retrieval (document level, each gold document credited once)");
        output.WriteLine($"  {"recall@" + report.K,-26} {Pct(r.RecallAtK)}");
        output.WriteLine($"  {"precision@" + report.K,-26} {Pct(r.PrecisionAtK)}");
        output.WriteLine($"  {"MRR",-26} {r.Mrr.ToString("F3", ic),8}");
        output.WriteLine($"  {"nDCG@" + report.K,-26} {Pct(r.NdcgAtK)}");
        output.WriteLine(
            $"  {"hit-rate@" + report.K,-26} {Pct(report.HitRate)}   " +
            $"95% CI {PctCi(StatisticalSignificance.WilsonInterval(report.HitCount, report.Answerable.Count))} " +
            $"(Wilson, n={report.Answerable.Count} answerable)");
        if (r.UnscoredQueries > 0)
        {
            output.WriteLine($"  ({r.UnscoredQueries} case(s) without gold documents excluded from retrieval averages)");
        }
        output.WriteLine();

        output.WriteLine("Harness check — reference-answer support (no generation)");
        output.WriteLine(
            $"  {"reference support (mean)",-26} {report.MeanReferenceSupport.ToString("F3", ic),8}   " +
            "word-overlap of the hand-written reference answer with the retrieved passages");
        output.WriteLine();

        output.WriteLine("Real answers — question -> retrieval -> generation (RagPipeline) -> grading");
        int answerable = report.Answerable.Count;
        output.WriteLine(
            $"  {"answer rate",-26} {Pct(report.AnswerRate)}   " +
            $"95% CI {PctCi(StatisticalSignificance.WilsonInterval(report.AnsweredCount, answerable))} " +
            $"(Wilson, n={answerable} answerable)");
        var faithfulnessCi = answerable == 0 ? new ConfidenceInterval(0, 0)
            : StatisticalSignificance.BootstrapMean([.. report.Answerable.Select(c => c.Faithfulness)], PairedComparer.DefaultBootstrapSeed);
        output.WriteLine(
            $"  {"faithfulness (mean)",-26} {report.MeanFaithfulness.ToString("F3", ic),8}   " +
            $"95% CI {GateReport.Ci(faithfulnessCi)} (bootstrap, seed={PairedComparer.DefaultBootstrapSeed}; unanswered = 0)");
        output.WriteLine(
            $"  {"faithfulness (answered)",-26} {report.MeanFaithfulnessAnswered.ToString("F3", ic),8}   " +
            $"over {report.AnsweredCount} answered case(s)");
        output.WriteLine($"  {"cites a gold document",-26} {Pct(report.CitesGoldRate)}");
        var correctnessCi = n == 0 ? new ConfidenceInterval(0, 0)
            : StatisticalSignificance.BootstrapMean([.. report.Cases.Select(c => c.Correctness)], PairedComparer.DefaultBootstrapSeed);
        output.WriteLine(
            $"  {"correctness (mean)",-26} {report.MeanCorrectness.ToString("F3", ic),8}   " +
            $"95% CI {GateReport.Ci(correctnessCi)} (token F1 vs reference, 0 on a contradicting number; unanswered = 0)");
        output.WriteLine(
            $"  {"correctness (answered)",-26} {report.MeanCorrectnessAnswered.ToString("F3", ic),8}   " +
            $"over {report.AnsweredCount} answered case(s)");
        output.WriteLine($"  {"number contradictions",-26} {report.NumberContradictionCount,8}");
        output.WriteLine(
            $"  {"abstention (unanswerable)",-26} {Pct(report.AbstentionAccuracy)}   " +
            $"{report.AbstainedCorrectlyCount} of {report.Unanswerable.Count} unanswerable case(s) abstained");
        var run = report.Record;
        int pass = run.Count(CaseOutcome.Pass), fail = run.Count(CaseOutcome.Fail);
        output.WriteLine(
            $"  {"pass rate",-26} {Pct(run.PassRate)}   " +
            $"95% CI {PctCi(StatisticalSignificance.WilsonInterval(pass, pass + fail))} " +
            $"(Wilson, pass / (pass + fail), n={pass + fail})");
        output.WriteLine(
            $"  {"outcomes",-26} pass {pass}, fail {fail}, unscored {run.Count(CaseOutcome.Unscored)}, " +
            $"judge errors {run.Count(CaseOutcome.JudgeError)}");
        output.WriteLine();

        output.WriteLine("  (unanswerable cases are marked '*': correct = abstained)");
        output.WriteLine($"  {"case",-27} {"hit",-5} {"ref",5} {"answer",-9} {"outcome",-10} {"faith",5} {"corr",5} {"nums",-5} cites-gold");
        foreach (var c in report.Cases)
        {
            output.WriteLine(
                $"  {(c.ExpectAbstain ? c.CaseId + "*" : c.CaseId),-27} {(c.Hit ? "yes" : c.ExpectAbstain ? "-" : "no"),-5} {c.ReferenceSupport.ToString("F2", ic),5} " +
                $"{c.Answer,-9} {c.Outcome,-10} {c.Faithfulness.ToString("F2", ic),5} {c.Correctness.ToString("F2", ic),5} " +
                $"{(c.NumbersConsistent ? "ok" : "WRONG"),-5} {(c.CitesGold ? "yes" : "no")}");
        }
        output.WriteLine();

        string Pct(double v) => v.ToString("P1", ic).PadLeft(8);
        string PctCi(ConfidenceInterval ci) => $"[{ci.Lower.ToString("P1", ic)}, {ci.Upper.ToString("P1", ic)}]";
    }
}
