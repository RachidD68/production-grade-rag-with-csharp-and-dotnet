using System.Text.Json;
using RagInDotNet.Tools.EvalRunner;
using static SmartDocs.EvalTests.TestSupport;

namespace SmartDocs.EvalTests;

/// <summary>End-to-end runs of the eval runner, the way CI invokes it.</summary>
public sealed class EvalCommandTests
{
    private static async Task<(int Code, string Output, string Error)> RunAsync(EvalOptions options, EvalClients? clients = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await EvalCommand.RunAsync(options, clients ?? EvalClients.Offline(), output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task The_committed_baseline_passes_the_offline_gate()
    {
        var (code, output, _) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = CommittedBaseline() });

        Assert.Equal(ExitCodes.Pass, code);
        Assert.Contains("GATE: PASS", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_baseline_fails_closed_and_writes_nothing()
    {
        using var dir = new TempDir();
        var path = dir.File("eval-baseline.json");

        var (code, _, error) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = path });

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("fails closed", error, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Bootstrap_is_explicit_and_writes_a_baseline_the_next_run_passes()
    {
        using var dir = new TempDir();
        var path = dir.File("eval-baseline.json");

        var first = await RunAsync(new EvalOptions { Gate = true, BaselinePath = path, BootstrapBaseline = true });
        var second = await RunAsync(new EvalOptions { Gate = true, BaselinePath = path });

        Assert.Equal(ExitCodes.Pass, first.Code);
        Assert.True(File.Exists(path));
        Assert.Equal(ExitCodes.Pass, second.Code);
    }

    [Fact]
    public async Task A_first_edition_baseline_is_refused()
    {
        using var dir = new TempDir();
        var path = dir.File("v1.json");
        await File.WriteAllTextAsync(path,
            """{ "PerQueryFaithfulness": [1, 1, 1, 1, 1, 0.5, 1, 1, 1, 1, 1, 1], "PerQueryHit": [true, true] }""");

        var (code, output, _) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = path });

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("schema version", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_malformed_baseline_is_refused()
    {
        using var dir = new TempDir();
        var path = dir.File("broken.json");
        await File.WriteAllTextAsync(path, "{ not json");

        var (code, _, _) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = path });

        Assert.Equal(ExitCodes.Invalid, code);
    }

    [Fact]
    public async Task An_empty_answer_outage_blocks_the_gate_and_lowers_faithfulness()
    {
        var report = await EvalHarness.RunAsync(OfflineWithGenerator(new FixedAnswerClient(string.Empty)));
        var (code, output, _) = await RunAsync(
            new EvalOptions { Gate = true, BaselinePath = CommittedBaseline() },
            OfflineWithGenerator(new FixedAnswerClient(string.Empty)));

        Assert.All(report.Cases, c => Assert.Equal(AnswerStatus.Empty, c.Status));
        Assert.Equal(0.0, report.AnswerRate);
        Assert.Equal(0.0, report.MeanFaithfulness);
        Assert.Equal(ExitCodes.Block, code);
        Assert.Contains("answered cases regressed (McNemar", output, StringComparison.Ordinal);
        Assert.Contains("faithfulness regressed", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_generator_is_reported_per_case_and_blocks()
    {
        var report = await EvalHarness.RunAsync(OfflineWithGenerator(new ThrowingClient()));
        var (code, _, _) = await RunAsync(
            new EvalOptions { Gate = true, BaselinePath = CommittedBaseline() },
            OfflineWithGenerator(new ThrowingClient()));

        Assert.All(report.Cases, c =>
        {
            Assert.Equal(AnswerStatus.Failed, c.Status);
            Assert.Contains("503", c.Error, StringComparison.Ordinal);
        });
        Assert.Equal(ExitCodes.Block, code);
    }

    [Fact]
    public async Task Answers_that_state_the_wrong_number_block_the_gate()
    {
        // Same retrieval, same sources, same citations: only the quantities are
        // wrong ("thirty paid vacation days" for twenty). The word-overlap
        // faithfulness judge cannot see that; the reference-correctness check must.
        var (code, output, _) = await RunAsync(
            new EvalOptions { Gate = true, BaselinePath = CommittedBaseline() },
            OfflineWithGenerator(new WrongNumberGenerator()));

        Assert.Equal(ExitCodes.Block, code);
        Assert.Contains("GATE: BLOCK — reference correctness regressed", output, StringComparison.Ordinal);
        Assert.Contains("where the reference states", output, StringComparison.Ordinal);
        Assert.DoesNotContain("GATE: BLOCK — faithfulness", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_numbers_are_reported_per_case_as_contradictions()
    {
        var real = await EvalHarness.RunAsync(EvalClients.Offline());
        var wrong = await EvalHarness.RunAsync(OfflineWithGenerator(new WrongNumberGenerator()));

        Assert.Equal(1, real.NumberContradictionCount); // manager-resignation-notice, see below
        Assert.True(wrong.NumberContradictionCount > 10, $"{wrong.NumberContradictionCount} contradictions");
        Assert.All(wrong.Cases.Where(c => !c.NumbersConsistent), c =>
        {
            Assert.Equal(0.0, c.Correctness);
            Assert.True(c.ReferenceF1 > 0);
            Assert.NotEmpty(c.Contradictions!);
        });
        Assert.True(wrong.MeanCorrectness < real.MeanCorrectness);
    }

    [Fact]
    public async Task A_schema_2_baseline_without_correctness_is_refused()
    {
        using var dir = new TempDir();
        var path = dir.File("v2.json");
        await File.WriteAllTextAsync(path,
            """{ "SchemaVersion": 2, "Generator": "offline-extractive", "Judge": "offline-word-overlap", "K": 5, "CorpusFingerprint": "sha256:x", "Cases": [ { "CaseId": "a", "Hit": true, "ReferenceSupport": 1, "Status": "Answered", "Faithfulness": 1, "CitesGold": true } ] }""");

        var (code, output, _) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = path });

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("schema version 2 is not 3", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_reference_answer_check_does_not_depend_on_generation()
    {
        var real = await EvalHarness.RunAsync(EvalClients.Offline());
        var outage = await EvalHarness.RunAsync(OfflineWithGenerator(new FixedAnswerClient(string.Empty)));

        Assert.Equal(real.MeanReferenceSupport, outage.MeanReferenceSupport);
        Assert.True(real.MeanFaithfulness > outage.MeanFaithfulness);
    }

    [Fact]
    public async Task The_offline_run_grades_generated_answers_with_case_ids()
    {
        var report = await EvalHarness.RunAsync(EvalClients.Offline());

        // Numbers from a real run of the committed 40-case set (36 answerable, 4 unanswerable).
        Assert.Equal(40, report.Cases.Count);
        Assert.Equal(40, report.Cases.Select(c => c.CaseId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(36, report.Answerable.Count);
        Assert.Equal(34.0 / 36, report.HitRate, precision: 6);
        Assert.Equal(31.0 / 36, report.AnswerRate, precision: 6);
        Assert.Equal(
            ["certification-exam-budget", "remote-core-hours"],
            report.Answerable.Where(c => !c.Hit).Select(c => c.CaseId).Order(StringComparer.Ordinal));
        Assert.All(report.Cases.Where(c => c.Answered), c => Assert.Contains("[Source ", c.Answer, StringComparison.Ordinal));
        Assert.InRange(report.Retrieval.NdcgAtK, 0.0, 1.0);
        Assert.Equal(4, report.Retrieval.ExcludedQueryCount);
    }

    [Fact]
    public async Task Every_unanswerable_case_abstains_and_scores_as_correct()
    {
        var report = await EvalHarness.RunAsync(EvalClients.Offline());

        Assert.Equal(["company-car", "dress-code", "gym-membership", "pets-at-work"],
            report.Unanswerable.Select(c => c.CaseId).Order(StringComparer.Ordinal));
        Assert.All(report.Unanswerable, c =>
        {
            Assert.Equal(AnswerStatus.Abstained, c.Status);
            Assert.Equal(1.0, c.Correctness);
        });
        Assert.Equal(1.0, report.AbstentionAccuracy);
    }

    [Fact]
    public async Task Answering_an_unanswerable_case_is_incorrect_and_blocks()
    {
        // A generator that never abstains answers the four unanswerable questions.
        var answering = OfflineWithGenerator(new FixedAnswerClient("Yes, that is covered [Source 1]."));
        var report = await EvalHarness.RunAsync(answering);
        var (code, output, _) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = CommittedBaseline() }, answering);

        Assert.All(report.Unanswerable, c => Assert.Equal(0.0, c.Correctness));
        Assert.Equal(0.0, report.AbstentionAccuracy);
        Assert.Equal(ExitCodes.Block, code);
        Assert.Contains("reference correctness", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_wrong_number_in_the_offline_run_is_caught_by_the_correctness_check()
    {
        // The extractive fake answers the manager question with the employee
        // sentence ("two weeks"); the reference says four. Faithfulness is 1.0.
        var report = await EvalHarness.RunAsync(EvalClients.Offline());

        var wrong = Assert.Single(report.Cases, c => !c.NumbersConsistent);
        Assert.Equal("manager-resignation-notice", wrong.CaseId);
        Assert.Equal(1.0, wrong.Faithfulness);
        Assert.Equal(0.0, wrong.Correctness);
    }

    [Fact]
    public async Task The_gold_set_is_loaded_from_the_versioned_jsonl_file()
    {
        var path = Path.Combine(RepoRoot(), "data", "eval-sets", "smartdocs-hr.jsonl");
        Assert.True(File.Exists(path), $"{path} is missing");
        var lines = File.ReadAllLines(path).Where(l => l.Trim().Length > 0).ToList();

        var report = await EvalHarness.RunAsync(EvalClients.Offline());

        Assert.True(lines.Count >= 30, $"only {lines.Count} cases");
        Assert.Equal(lines.Count, report.Cases.Count);
    }

    [Fact]
    public async Task The_report_file_keeps_answers_sources_and_verdicts()
    {
        using var dir = new TempDir();
        var path = dir.File("report.json");

        var (code, _, _) = await RunAsync(new EvalOptions { ReportPath = path });

        Assert.Equal(ExitCodes.Pass, code);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var first = doc.RootElement.GetProperty("Cases")[0];
        Assert.Equal("remote-days-per-week", first.GetProperty("CaseId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("Answer").GetString()));
        Assert.True(first.GetProperty("SourceChunkIds").GetArrayLength() > 0);
        Assert.Equal("Answered", first.GetProperty("Status").GetString());
    }
}
