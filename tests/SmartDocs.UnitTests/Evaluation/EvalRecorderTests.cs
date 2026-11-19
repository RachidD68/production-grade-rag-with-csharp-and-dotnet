using SmartDocs.Evaluation.Runs;
using static SmartDocs.UnitTests.Evaluation.EvalRecords;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>
/// The result recorders and readers: a JSONL round trip, a torn line refused,
/// a schema 3 file refused, and the JSON form the committed baseline uses.
/// </summary>
public sealed class EvalRecorderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "smartdocs-evalrec-" + Guid.NewGuid().ToString("N"));

    public EvalRecorderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private static readonly IReadOnlyList<string> NoIds = [];

    private static readonly IReadOnlyList<SmartDocs.Core.Documents.EvidenceIdentity> NoEvidence = [];

    private string File(string name) => Path.Combine(_dir, name);

    private static IReadOnlyList<EvalCaseRecord> SampleCases() =>
    [
        Case("answered") with
        {
            Evidence = [Evidence("hr-sick#0"), Evidence("hr-sick#1")],
            SupportedClaims = 2,
            ReferenceF1 = 0.75,
            Contradictions = ["'thirty days' where the reference states 'twenty days'"],
        },
        Case("abstained", hit: false, answer: AnswerKind.Abstained, faithfulness: 0, correctness: 1, expectAbstain: true),
        Case("failed", answer: AnswerKind.Failed, faithfulness: 0, correctness: 0) with { Error = "HttpRequestException: 503" },
        Case("judge", outcome: CaseOutcome.JudgeError),
    ];

    private static async Task<EvalRunRecord> RecordAsync(IEvalResultRecorder recorder, IReadOnlyList<EvalCaseRecord> cases)
    {
        await recorder.BeginAsync(Identity());
        foreach (var c in cases)
        {
            await recorder.RecordAsync(c);
        }
        return await recorder.CompleteAsync();
    }

    private static void AssertSameRun(EvalRunRecord expected, EvalRunRecord actual)
    {
        Assert.Equal(expected.SchemaVersion, actual.SchemaVersion);
        Assert.Equal(expected.Identity, actual.Identity);
        Assert.Equal(expected.Cases.Count, actual.Cases.Count);
        for (var i = 0; i < expected.Cases.Count; i++)
        {
            var e = expected.Cases[i];
            var a = actual.Cases[i];
            Assert.Equal(e with { SourceChunkIds = NoIds, Evidence = NoEvidence, Contradictions = null },
                a with { SourceChunkIds = NoIds, Evidence = NoEvidence, Contradictions = null });
            Assert.Equal(e.SourceChunkIds, a.SourceChunkIds);
            Assert.Equal(e.Evidence, a.Evidence);
            Assert.Equal(e.Contradictions ?? [], a.Contradictions ?? []);
        }
    }

    [Fact]
    public async Task A_jsonl_run_round_trips_through_the_reader()
    {
        var path = File("run.jsonl");
        EvalRunRecord written;
        await using (var recorder = new JsonlEvalResultRecorder(path))
        {
            written = await RecordAsync(recorder, SampleCases());
        }

        var read = await JsonlEvalRunReader.ReadAsync(path);

        AssertSameRun(written, read);
        Assert.Equal(EvalRunRecord.CurrentSchemaVersion, read.SchemaVersion);
        Assert.Equal(1 + SampleCases().Count, (await System.IO.File.ReadAllLinesAsync(path)).Length);
    }

    [Fact]
    public async Task The_first_jsonl_line_is_the_schema_version_and_the_identity()
    {
        var path = File("run.jsonl");
        await using (var recorder = new JsonlEvalResultRecorder(path))
        {
            await RecordAsync(recorder, SampleCases());
        }

        var first = (await System.IO.File.ReadAllLinesAsync(path))[0];

        Assert.StartsWith("{\"schemaVersion\":4,\"identity\":{", first, StringComparison.Ordinal);
        Assert.Contains("\"goldSetName\":\"smartdocs-hr\"", first, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_jsonl_file_has_lf_line_endings()
    {
        var path = File("run.jsonl");
        await using (var recorder = new JsonlEvalResultRecorder(path))
        {
            await RecordAsync(recorder, SampleCases());
        }

        var text = await System.IO.File.ReadAllTextAsync(path);

        Assert.DoesNotContain('\r', text);
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_torn_last_line_is_refused()
    {
        var path = File("run.jsonl");
        await using (var recorder = new JsonlEvalResultRecorder(path))
        {
            await RecordAsync(recorder, SampleCases());
        }
        var text = await System.IO.File.ReadAllTextAsync(path);
        await System.IO.File.WriteAllTextAsync(path, text[..^25]); // a crash mid-write

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => JsonlEvalRunReader.ReadAsync(path));

        Assert.Contains("torn", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_complete_looking_last_line_without_its_newline_is_refused()
    {
        var path = File("run.jsonl");
        await using (var recorder = new JsonlEvalResultRecorder(path))
        {
            await RecordAsync(recorder, SampleCases());
        }
        var text = await System.IO.File.ReadAllTextAsync(path);
        await System.IO.File.WriteAllTextAsync(path, text.TrimEnd('\n'));

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => JsonlEvalRunReader.ReadAsync(path));

        Assert.Contains("torn", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_schema_3_jsonl_header_is_refused()
    {
        var path = File("old.jsonl");
        await System.IO.File.WriteAllTextAsync(path, "{\"schemaVersion\":3,\"identity\":null}\n");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => JsonlEvalRunReader.ReadAsync(path));

        Assert.Contains("schema version 3 is not 4", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_schema_3_baseline_file_is_refused()
    {
        // The schema 3 eval-baseline.json shape: PascalCase, no identity block, a Status per case.
        const string schema3 =
            """{ "SchemaVersion": 3, "Generator": "offline-extractive", "Judge": "offline-word-overlap", "K": 5, "CorpusFingerprint": "sha256:x", "Cases": [ { "CaseId": "a", "Hit": true, "ReferenceSupport": 1, "Status": "Answered", "Faithfulness": 1, "CitesGold": true, "Correctness": 1, "NumbersConsistent": true, "ExpectAbstain": false } ] }""";

        var ex = Assert.Throws<InvalidDataException>(() => EvalRunJson.Deserialize(schema3));

        Assert.Contains("schema version 3 is not 4", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_baseline_without_a_schema_version_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            EvalRunJson.Deserialize("""{ "PerQueryFaithfulness": [1, 0.5], "PerQueryHit": [true] }"""));

        Assert.Contains("schema version", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_json_form_round_trips_and_matches_the_jsonl_form()
    {
        var path = File("run.jsonl");
        EvalRunRecord written;
        await using (var recorder = new JsonlEvalResultRecorder(path))
        {
            written = await RecordAsync(recorder, SampleCases());
        }

        var json = EvalRunJson.Serialize(written);
        var fromJson = EvalRunJson.Deserialize(json);

        AssertSameRun(written, fromJson);
        AssertSameRun(await JsonlEvalRunReader.ReadAsync(path), fromJson);
        Assert.DoesNotContain("storageKey", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"outcome\": \"JudgeError\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', json);
    }

    [Fact]
    public async Task The_in_memory_recorder_returns_the_cases_in_order()
    {
        await using var recorder = new InMemoryEvalResultRecorder();

        var run = await RecordAsync(recorder, SampleCases());

        Assert.Equal(SampleCases().Select(c => c.CaseId), run.Cases.Select(c => c.CaseId));
        Assert.Equal(2, run.Count(CaseOutcome.Pass)); // "answered" and "abstained" pass
        Assert.Equal(1, run.Count(CaseOutcome.JudgeError));
    }

    [Fact]
    public async Task Recording_before_begin_or_after_complete_is_an_error()
    {
        await using var recorder = new InMemoryEvalResultRecorder();
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.RecordAsync(Case("x")).AsTask());

        await recorder.BeginAsync(Identity());
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.BeginAsync(Identity()).AsTask());
        await recorder.CompleteAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.RecordAsync(Case("x")).AsTask());
    }

    [Fact]
    public void Rates_follow_the_schema3_conventions_and_exclude_unscored_and_judge_errors()
    {
        var run = Run(
        [
            Case("pass"),
            Case("fail", answer: AnswerKind.Empty, faithfulness: 0, correctness: 0, hit: false),
            Case("unscored", outcome: CaseOutcome.Unscored),
            Case("judge", outcome: CaseOutcome.JudgeError),
            Case("abstain", hit: false, answer: AnswerKind.Abstained, expectAbstain: true),
        ]);

        Assert.Equal(2.0 / 3, run.PassRate, precision: 12);          // (pass + abstain) / (those + fail)
        Assert.Equal(3.0 / 4, run.HitRate, precision: 12);           // over the 4 answerable cases
        Assert.Equal(3.0 / 4, run.AnswerRate, precision: 12);        // answered among answerable
        Assert.Equal(1, run.Count(CaseOutcome.Unscored));
        Assert.Equal(2, run.Count(CaseOutcome.Pass));
    }
}
