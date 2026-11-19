using System.Globalization;
using System.Text.Json;
using SmartDocs.Evaluation;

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

        var report = await EvalHarness.RunAsync(clients, evalSet, cancellationToken).ConfigureAwait(false);
        Print(report, output);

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
                await WriteBaselineAsync(report, baselinePath, cancellationToken).ConfigureAwait(false);
                output.WriteLine($"GATE: PASS (bootstrap) — no baseline at {baselinePath}; wrote one from this run. Commit it.");
            }
            else
            {
                EvalBaseline? baseline;
                try
                {
                    baseline = JsonSerializer.Deserialize(
                        await File.ReadAllTextAsync(baselinePath, cancellationToken).ConfigureAwait(false),
                        EvalJsonContext.Default.EvalBaseline);
                }
                catch (JsonException ex)
                {
                    error.WriteLine($"GATE: INVALID — baseline {baselinePath} is not valid JSON: {ex.Message}");
                    return ExitCodes.Invalid;
                }
                if (baseline is null)
                {
                    error.WriteLine($"GATE: INVALID — baseline {baselinePath} is empty.");
                    return ExitCodes.Invalid;
                }
                exitCode = EvalGate.Compare(baseline, report, options.Thresholds, output);
            }
        }

        if (options.WriteBaselinePath is { } writePath)
        {
            await WriteBaselineAsync(report, writePath, cancellationToken).ConfigureAwait(false);
            output.WriteLine($"Wrote baseline to {writePath}");
        }
        if (options.ReportPath is { } reportPath)
        {
            var json = JsonSerializer.Serialize(EvalReportFile.FromReport(report), EvalJsonContext.Default.EvalReportFile);
            await File.WriteAllTextAsync(reportPath, json + "\n", cancellationToken).ConfigureAwait(false);
            output.WriteLine($"Wrote per-case report to {reportPath}");
        }

        return exitCode;
    }

    private static async Task WriteBaselineAsync(EvalRunReport report, string path, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(EvalBaseline.FromReport(report), EvalJsonContext.Default.EvalBaseline);
        await File.WriteAllTextAsync(path, json + "\n", cancellationToken).ConfigureAwait(false);
    }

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
        if (r.ExcludedQueryCount > 0)
        {
            output.WriteLine($"  ({r.ExcludedQueryCount} case(s) without gold documents excluded from retrieval averages)");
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
            : StatisticalSignificance.BootstrapMean([.. report.Answerable.Select(c => c.Faithfulness)], EvalGate.BootstrapSeed);
        output.WriteLine(
            $"  {"faithfulness (mean)",-26} {report.MeanFaithfulness.ToString("F3", ic),8}   " +
            $"95% CI {EvalGate.Ci(faithfulnessCi)} (bootstrap, seed={EvalGate.BootstrapSeed}; unanswered = 0)");
        output.WriteLine(
            $"  {"faithfulness (answered)",-26} {report.MeanFaithfulnessAnswered.ToString("F3", ic),8}   " +
            $"over {report.AnsweredCount} answered case(s)");
        output.WriteLine($"  {"cites a gold document",-26} {Pct(report.CitesGoldRate)}");
        var correctnessCi = n == 0 ? new ConfidenceInterval(0, 0)
            : StatisticalSignificance.BootstrapMean([.. report.Cases.Select(c => c.Correctness)], EvalGate.BootstrapSeed);
        output.WriteLine(
            $"  {"correctness (mean)",-26} {report.MeanCorrectness.ToString("F3", ic),8}   " +
            $"95% CI {EvalGate.Ci(correctnessCi)} (token F1 vs reference, 0 on a contradicting number; unanswered = 0)");
        output.WriteLine(
            $"  {"correctness (answered)",-26} {report.MeanCorrectnessAnswered.ToString("F3", ic),8}   " +
            $"over {report.AnsweredCount} answered case(s)");
        output.WriteLine($"  {"number contradictions",-26} {report.NumberContradictionCount,8}");
        output.WriteLine(
            $"  {"abstention (unanswerable)",-26} {Pct(report.AbstentionAccuracy)}   " +
            $"{report.AbstainedCorrectlyCount} of {report.Unanswerable.Count} unanswerable case(s) abstained");
        output.WriteLine();

        output.WriteLine("  (unanswerable cases are marked '*': correct = abstained)");
        output.WriteLine($"  {"case",-27} {"hit",-5} {"ref",5} {"status",-9} {"faith",5} {"corr",5} {"nums",-5} cites-gold");
        foreach (var c in report.Cases)
        {
            output.WriteLine(
                $"  {(c.ExpectAbstain ? c.CaseId + "*" : c.CaseId),-27} {(c.Hit ? "yes" : c.ExpectAbstain ? "-" : "no"),-5} {c.ReferenceSupport.ToString("F2", ic),5} " +
                $"{c.Status,-9} {c.Faithfulness.ToString("F2", ic),5} {c.Correctness.ToString("F2", ic),5} " +
                $"{(c.NumbersConsistent ? "ok" : "WRONG"),-5} {(c.CitesGold ? "yes" : "no")}");
        }
        output.WriteLine();

        string Pct(double v) => v.ToString("P1", ic).PadLeft(8);
        string PctCi(ConfidenceInterval ci) => $"[{ci.Lower.ToString("P1", ic)}, {ci.Upper.ToString("P1", ic)}]";
    }
}
