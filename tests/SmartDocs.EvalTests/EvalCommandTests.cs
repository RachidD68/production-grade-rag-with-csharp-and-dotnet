using System.Text.Json;
using RagInDotNet.Tools.EvalRunner;
using SmartDocs.Evaluation.Runs;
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

        Assert.All(report.Cases, c => Assert.Equal(AnswerKind.Empty, c.Answer));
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
            Assert.Equal(AnswerKind.Failed, c.Answer);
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
        Assert.Contains("schema version 2 is not 4", output, StringComparison.Ordinal);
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
        Assert.All(report.Cases.Where(c => c.Answer == AnswerKind.Answered), c => Assert.Contains("[Source ", c.AnswerText, StringComparison.Ordinal));
        Assert.InRange(report.Retrieval.NdcgAtK, 0.0, 1.0);
        Assert.Equal(4, report.Retrieval.UnscoredQueries);
    }

    [Fact]
    public async Task Every_unanswerable_case_abstains_and_scores_as_correct()
    {
        var report = await EvalHarness.RunAsync(EvalClients.Offline());

        Assert.Equal(["company-car", "dress-code", "gym-membership", "pets-at-work"],
            report.Unanswerable.Select(c => c.CaseId).Order(StringComparer.Ordinal));
        Assert.All(report.Unanswerable, c =>
        {
            Assert.Equal(AnswerKind.Abstained, c.Answer);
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
        Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("AnswerText").GetString()));
        Assert.True(first.GetProperty("SourceChunkIds").GetArrayLength() > 0);
        Assert.Equal("Answered", first.GetProperty("Answer").GetString());
        Assert.Equal("Pass", first.GetProperty("Outcome").GetString());
        Assert.Equal(first.GetProperty("SourceChunkIds").GetArrayLength(), first.GetProperty("Evidence").GetArrayLength());
        Assert.Equal(4, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
    }

    [Fact]
    public async Task The_committed_baseline_is_schema_4_and_matches_a_fresh_offline_run()
    {
        var baseline = EvalRunJson.Deserialize(await File.ReadAllTextAsync(CommittedBaseline()));
        var run = (await EvalHarness.RunAsync(EvalClients.Offline())).Record;

        Assert.Equal(EvalRunRecord.CurrentSchemaVersion, baseline.SchemaVersion);
        Assert.Equal(run.Identity with { RunId = "", StartedUtc = default }, baseline.Identity with { RunId = "", StartedUtc = default });
        Assert.Equal(run.Cases.Select(c => (c.CaseId, c.Hit, c.Answer, c.Outcome, c.Faithfulness, c.Correctness, c.NumbersConsistent)),
            baseline.Cases.Select(c => (c.CaseId, c.Hit, c.Answer, c.Outcome, c.Faithfulness, c.Correctness, c.NumbersConsistent)));
        Assert.Equal(run.Cases.SelectMany(c => c.Evidence), baseline.Cases.SelectMany(c => c.Evidence));
    }

    [Fact]
    public async Task A_schema_3_baseline_is_refused_with_the_re_record_path()
    {
        using var dir = new TempDir();
        var path = dir.File("v3.json");
        await File.WriteAllTextAsync(path,
            """{ "SchemaVersion": 3, "Generator": "offline-extractive", "Judge": "offline-word-overlap", "K": 5, "CorpusFingerprint": "sha256:x", "Cases": [ { "CaseId": "a", "Hit": true, "ReferenceSupport": 1, "Status": "Answered", "Faithfulness": 1, "CitesGold": true, "Correctness": 1, "NumbersConsistent": true, "ExpectAbstain": false } ] }""");

        var (code, output, _) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = path });

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("schema version 3 is not 4", output, StringComparison.Ordinal);
        Assert.Contains("Re-record the baseline with --write-baseline after reviewing the change.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_record_option_writes_a_jsonl_run_that_reads_back_as_the_baseline_form()
    {
        using var dir = new TempDir();
        var record = dir.File("eval-run.jsonl");
        var baseline = dir.File("baseline.json");

        var (code, output, _) = await RunAsync(new EvalOptions { RecordPath = record, WriteBaselinePath = baseline });
        var fromJsonl = await JsonlEvalRunReader.ReadAsync(record);
        var fromJson = EvalRunJson.Deserialize(await File.ReadAllTextAsync(baseline));

        Assert.Equal(ExitCodes.Pass, code);
        Assert.Contains($"Wrote run record to {record}", output, StringComparison.Ordinal);
        Assert.Equal(41, (await File.ReadAllLinesAsync(record)).Length); // header + 40 cases
        Assert.Equal(fromJson.Identity, fromJsonl.Identity);
        Assert.Equal(fromJson.Cases.Select(c => (c.CaseId, c.Outcome, c.Faithfulness)), fromJsonl.Cases.Select(c => (c.CaseId, c.Outcome, c.Faithfulness)));
        Assert.Equal(GateVerdict.Pass, PairedGate.Evaluate(PairedComparer.Compare(fromJson, fromJsonl), new GateThresholds()).ExitCode);
    }

    [Fact]
    public async Task A_judge_that_throws_turns_answered_cases_into_judge_errors_and_the_gate_refuses()
    {
        var clients = OfflineWithJudge(new ThrowingClient());
        var report = await EvalHarness.RunAsync(clients);
        var (code, output, _) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = CommittedBaseline() }, clients);

        var answered = report.Cases.Where(c => c.Answer == AnswerKind.Answered && !c.ExpectAbstain).ToList();
        Assert.NotEmpty(answered);
        Assert.All(answered, c =>
        {
            Assert.Equal(CaseOutcome.JudgeError, c.Outcome);
            Assert.Contains("503", c.JudgeError, StringComparison.Ordinal);
        });
        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("judge error(s)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("GATE: PASS", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Write_baseline_refuses_a_run_with_judge_errors_and_writes_nothing()
    {
        using var dir = new TempDir();
        var baseline = dir.File("baseline.json");
        var report = dir.File("report.json");

        var (code, _, error) = await RunAsync(
            new EvalOptions { WriteBaselinePath = baseline, ReportPath = report }, OfflineWithJudge(new ThrowingClient()));

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("judge error", error, StringComparison.Ordinal);
        Assert.False(File.Exists(baseline));
        Assert.True(File.Exists(report));   // the per-case report still shows which cases failed to grade
    }

    [Fact]
    public async Task Bootstrap_baseline_refuses_a_run_with_judge_errors_and_writes_nothing()
    {
        using var dir = new TempDir();
        var path = dir.File("eval-baseline.json");

        var (code, output, error) = await RunAsync(
            new EvalOptions { Gate = true, BaselinePath = path, BootstrapBaseline = true }, OfflineWithJudge(new ThrowingClient()));

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("judge error", error, StringComparison.Ordinal);
        Assert.DoesNotContain("GATE: PASS", output, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task An_unparsable_judge_verdict_is_a_judge_error_not_half_credit()
    {
        var report = await EvalHarness.RunAsync(OfflineWithJudge(new FixedAnswerClient("Looks fine to me")));

        Assert.All(report.Cases.Where(c => c.Answer == AnswerKind.Answered && !c.ExpectAbstain), c =>
        {
            Assert.Equal(CaseOutcome.JudgeError, c.Outcome);
            Assert.Contains("FormatException", c.JudgeError, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Every_case_records_one_evidence_identity_per_source()
    {
        var report = await EvalHarness.RunAsync(EvalClients.Offline());

        Assert.All(report.Cases.Where(c => c.Answer != AnswerKind.Failed), c =>
        {
            Assert.Equal(c.SourceChunkIds, c.Evidence.Select(e => e.ChunkId));
            Assert.All(c.Evidence, e => Assert.Equal(64, e.ContentSha256.Length));
        });
    }
}
