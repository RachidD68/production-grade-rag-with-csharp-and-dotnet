using System.Text;
using RagInDotNet.Samples.MeasuredBaseline;
using SmartDocs.Evaluation.Runs;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// The Chapter 3 sample: a recorded run of the HR gold set with the Core offline
/// clients, written as a schema 4 JSONL record, then a paired comparison of K=3
/// against K=5 and of K=5 against a re-run of itself. No test asserts that one K
/// is better: the comparison is a measurement.
/// </summary>
public sealed class MeasuredBaselineTests : IDisposable
{
    private readonly string _out = Path.Combine(Path.GetTempPath(), "measured-baseline-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_out))
        {
            Directory.Delete(_out, recursive: true);
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RAG-in-DotNet.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("RAG-in-DotNet.slnx not found above the test output.");
    }

    private static BaselineData Data() => BaselineData.Load(BaselinePaths.InRepository(RepoRoot()));

    [Fact]
    public void The_sample_corpus_is_the_one_the_gold_set_manifest_pins()
    {
        var data = Data();

        Assert.Equal(BaselinePaths.GoldSetName, data.Manifest.Name);
        Assert.Equal(data.Manifest.CorpusFingerprint, data.CorpusFingerprint);
        Assert.Equal(data.Manifest.JsonlSha256, data.GoldSetSha256);
        Assert.Equal(data.Manifest.CaseCount, data.Cases.Count);
        Assert.Equal(19, data.Corpus.Count);
    }

    [Fact]
    public void A_gold_set_that_no_longer_matches_its_manifest_is_refused()
    {
        Directory.CreateDirectory(_out);
        var paths = BaselinePaths.InRepository(RepoRoot());
        var copy = new BaselinePaths(Path.Combine(_out, BaselinePaths.GoldSetName + ".jsonl"));
        var lines = File.ReadAllLines(paths.GoldSetPath, Encoding.UTF8);
        File.WriteAllLines(copy.GoldSetPath, lines.Take(lines.Length - 1), new UTF8Encoding(false));
        File.Copy(paths.ManifestPath, copy.ManifestPath);

        var ex = Assert.Throws<BaselineDataException>(() => BaselineData.Load(copy));

        Assert.Contains("cases", ex.Message, StringComparison.Ordinal);
        Assert.Contains("jsonlSha256", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_run_records_every_case_with_one_of_the_four_outcomes_and_a_full_identity()
    {
        var data = Data();

        var report = await BaselineExperiment.RunAsync(data, _out);

        var run = report.K5;
        Assert.Equal(EvalRunRecord.CurrentSchemaVersion, run.SchemaVersion);
        Assert.Equal(data.Cases.Count, run.Cases.Count);
        Assert.Equal(run.Cases.Count, Enum.GetValues<CaseOutcome>().Sum(run.Count));
        Assert.Equal(5, run.Identity.K);
        Assert.Equal(3, report.K3.Identity.K);
        Assert.Equal("offline-extractive", run.Identity.Generator);
        Assert.Equal(BaselineRun.JudgeName, run.Identity.Judge);
        Assert.Equal(data.CorpusFingerprint, run.Identity.CorpusFingerprint);
        Assert.Equal(data.GoldSetSha256, run.Identity.GoldSetSha256);
        Assert.All(run.Cases.Where(c => c.Answer == AnswerKind.Answered), c => Assert.NotEmpty(c.Evidence));
        Assert.Contains(run.Cases, c => c.Outcome == CaseOutcome.Pass);
        Assert.InRange(run.HitRate, 0.0, 1.0);
    }

    [Fact]
    public async Task Runs_started_in_the_same_second_get_distinct_run_ids()
    {
        var frozen = new FrozenTime(new DateTimeOffset(2026, 11, 20, 9, 30, 0, TimeSpan.Zero));

        var report = await BaselineExperiment.RunAsync(Data(), _out, frozen);

        string[] ids = [report.K3.Identity.RunId, report.K5.Identity.RunId, report.K5Rerun.Identity.RunId];
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ids, id => Assert.StartsWith("baseline-k", id, StringComparison.Ordinal));
        Assert.All(ids, id => Assert.Contains("20261120T093000Z-", id, StringComparison.Ordinal));
    }

    private sealed class FrozenTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task Each_run_is_written_as_a_JSONL_record_that_reads_back_unchanged()
    {
        var report = await BaselineExperiment.RunAsync(Data(), _out);

        Assert.Equal(3, report.RecordFiles.Count);
        var back = await JsonlEvalRunReader.ReadAsync(report.RecordFiles[1]);
        Assert.Equal(report.K5.Identity, back.Identity);
        Assert.Equal(report.K5.Cases.Select(c => (c.CaseId, c.Outcome, c.Hit)), back.Cases.Select(c => (c.CaseId, c.Outcome, c.Hit)));
    }

    [Fact]
    public async Task K3_against_K5_is_paired_case_by_case_and_the_gate_refuses_it_as_a_regression_check()
    {
        var report = await BaselineExperiment.RunAsync(Data(), _out);

        Assert.Equal(report.K5.Cases.Count, report.KChange.Pairs.Count);
        Assert.Empty(report.KChange.OnlyInBaseline);
        Assert.Contains("K=3", report.KChange.IdentityMismatch, StringComparison.Ordinal);
        Assert.Equal(GateVerdict.Refused, report.KChangeVerdict.ExitCode);
    }

    [Fact]
    public async Task A_rerun_of_the_same_configuration_has_no_flips_and_passes_the_gate()
    {
        var report = await BaselineExperiment.RunAsync(Data(), _out);

        Assert.Null(report.Rerun.IdentityMismatch);
        Assert.Equal(0, report.Rerun.PassFlips.BaselinePassCandidateFail + report.Rerun.PassFlips.BaselineFailCandidatePass);
        Assert.Equal(0, report.Rerun.HitFlips.BaselinePassCandidateFail + report.Rerun.HitFlips.BaselineFailCandidatePass);
        Assert.Equal(GateVerdict.Pass, report.RerunVerdict.ExitCode);
    }

    [Fact]
    public async Task The_markdown_report_prints_both_runs_and_both_verdicts()
    {
        var report = await BaselineExperiment.RunAsync(Data(), _out);

        var text = BaselineExperiment.ToMarkdown(report);

        Assert.Contains("K=3", text, StringComparison.Ordinal);
        Assert.Contains("K=5", text, StringComparison.Ordinal);
        Assert.Contains("exit 2", text, StringComparison.Ordinal);
        Assert.Contains("exit 0", text, StringComparison.Ordinal);
    }
}
