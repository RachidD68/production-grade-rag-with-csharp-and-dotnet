using SmartDocs.Evaluation.Runs;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>
/// The read-only view-model behind the dashboard's Evaluation page: it reads the
/// eval-runner's committed run records (the three 2026-11-22 Ollama runs and their
/// baseline under <c>tools/eval-runner/qualification/</c>, plus <c>eval-baseline.json</c>)
/// and reproduces the numbers the runner and <c>docs/qualification/real-model-eval.md</c> report.
/// </summary>
public sealed class EvalRunDashboardTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string Qualification = Path.Combine(RepoRoot, "tools", "eval-runner", "qualification");

    [Fact]
    public async Task The_catalog_reads_every_run_record_of_the_qualification_folder()
    {
        var files = await EvalRunCatalog.LoadAsync(Qualification);

        Assert.Equal(4, files.Count);
        Assert.All(files, f => Assert.NotNull(f.Run));
        Assert.Contains(files, f => f.FileName == "2026-11-22-run2.jsonl");
        // Newest start first.
        Assert.True(files.Zip(files.Skip(1)).All(p => p.First.Run!.Identity.StartedUtc >= p.Second.Run!.Identity.StartedUtc));
    }

    [Fact]
    public async Task A_summary_reproduces_the_offline_baseline_figures()
    {
        var baseline = EvalRunJson.Deserialize(await File.ReadAllTextAsync(Path.Combine(RepoRoot, "eval-baseline.json")));

        var summary = EvalRunSummary.From(baseline, new ReleaseFloorSettings(MinPassRate: 0.75, MinCorrectness: 0.70));

        // docs/production-readiness.md, level 2: 40 cases, 34 pass, 6 fail, correctness 0.688.
        Assert.Equal((40, 34, 6, 0, 0), (summary.Cases, summary.Pass, summary.Fail, summary.Unscored, summary.JudgeError));
        Assert.Equal(0.85, summary.PassRate, 6);
        Assert.Equal("0.688", summary.MeanCorrectness.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        var wilson = summary.PassRateInterval!.Value;
        Assert.True(wilson.Lower < 0.85 && 0.85 < wilson.Upper);
        Assert.Equal(StatisticalSignificanceInterval(34, 40), (wilson.Lower, wilson.Upper));
        // The floor blocks the offline pair on correctness, as the runner does.
        Assert.Equal(DashboardVerdict.Block, summary.Floor);
        Assert.Contains(summary.FloorReasons, r => r.StartsWith("correctness 0.688 is below the floor 0.700", StringComparison.Ordinal));
        Assert.Equal(1, summary.NumberContradictions);
    }

    [Fact]
    public async Task The_floor_passes_the_real_model_runs_and_is_not_checked_without_settings()
    {
        var files = await EvalRunCatalog.LoadAsync(Qualification);
        var run2 = files.Single(f => f.FileName == "2026-11-22-run2.jsonl").Run!;

        var held = EvalRunSummary.From(run2, new ReleaseFloorSettings(0.75, 0.70));
        var unheld = EvalRunSummary.From(run2);

        Assert.Equal(DashboardVerdict.Pass, held.Floor);
        Assert.Empty(held.FloorReasons);
        Assert.Equal(DashboardVerdict.NotChecked, unheld.Floor);
    }

    [Fact]
    public async Task Comparing_a_run_with_its_baseline_gives_the_gate_verdict_and_a_per_case_diff()
    {
        var files = await EvalRunCatalog.LoadAsync(Qualification);
        var baseline = files.Single(f => f.FileName == "2026-11-22-baseline.ollama.json").Run!;
        var run3 = files.Single(f => f.FileName == "2026-11-22-run3.jsonl").Run!;

        var comparison = EvalRunComparison.Compare(baseline, run3);

        // docs/qualification/real-model-eval.md: run 3 passed the regression gate against run 1.
        Assert.Equal(DashboardVerdict.Pass, comparison.Gate);
        Assert.Equal(40, comparison.Cases.Count);
        var regressed = comparison.Cases.Count(c => c.Change == CaseChange.Regressed);
        var fixedCases = comparison.Cases.Count(c => c.Change == CaseChange.Fixed);
        Assert.Equal(EvalRunSummary.From(run3).Pass - EvalRunSummary.From(baseline).Pass, fixedCases - regressed);
        // Regressions sort first.
        Assert.True(comparison.Cases.SkipWhile(c => c.Change == CaseChange.Regressed).All(c => c.Change != CaseChange.Regressed));
    }

    [Fact]
    public async Task Runs_that_cannot_be_compared_are_refused_and_unreadable_files_are_listed()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "smartdocs-dashboard-test", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.Copy(Path.Combine(RepoRoot, "eval-baseline.json"), Path.Combine(folder, "eval-baseline.json"));
            File.Copy(Path.Combine(Qualification, "2026-11-22-run1.jsonl"), Path.Combine(folder, "run1.jsonl"));
            await File.WriteAllTextAsync(Path.Combine(folder, "eval-report.json"), "{\"passRate\": 0.85}");
            await File.WriteAllTextAsync(Path.Combine(folder, "torn.jsonl"), "{\"schemaVersion\":4");
            await File.WriteAllTextAsync(Path.Combine(folder, "notes.txt"), "ignored");

            var files = await EvalRunCatalog.LoadAsync(folder);

            Assert.Equal(4, files.Count);
            Assert.Equal(["eval-report.json", "torn.jsonl"], files.Where(f => f.Run is null).Select(f => f.FileName));
            Assert.All(files.Where(f => f.Run is null), f => Assert.False(string.IsNullOrWhiteSpace(f.Error)));
            var offline = files.Single(f => f.FileName == "eval-baseline.json").Run!;
            var ollama = files.Single(f => f.FileName == "run1.jsonl").Run!;
            // Different generator and judge: the gate refuses the comparison.
            var comparison = EvalRunComparison.Compare(offline, ollama);
            Assert.Equal(DashboardVerdict.Refused, comparison.Gate);
            Assert.NotEmpty(comparison.GateReasons);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_missing_folder_is_an_error()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => EvalRunCatalog.LoadAsync(Path.Combine(RepoRoot, "no-such-folder")));
    }

    private static (double, double) StatisticalSignificanceInterval(int successes, int total)
    {
        var ci = SmartDocs.Evaluation.StatisticalSignificance.WilsonInterval(successes, total);
        return (ci.Lower, ci.Upper);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RAG-in-DotNet.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("RAG-in-DotNet.slnx not found above the test binaries.");
    }
}
