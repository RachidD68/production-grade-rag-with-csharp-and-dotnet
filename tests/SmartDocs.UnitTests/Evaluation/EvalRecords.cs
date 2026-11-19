using SmartDocs.Core.Documents;
using SmartDocs.Evaluation.Runs;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>Builders for synthetic schema-4 runs, shared by the run-model tests.</summary>
internal static class EvalRecords
{
    public static EvalRunIdentity Identity(string runId = "run-1", int k = 5, string generator = "g", string judge = "j") =>
        new(runId, "smartdocs-hr", "sha256:gold", "sha256:corpus", k, generator, judge,
            Composition: "test", IndexGeneration: null, PromptTemplateVersion: null,
            StartedUtc: new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero));

    public static EvalCaseRecord Case(
        string id,
        bool hit = true,
        AnswerKind answer = AnswerKind.Answered,
        double faithfulness = 1.0,
        double correctness = 0.8,
        bool expectAbstain = false,
        CaseOutcome? outcome = null,
        bool numbersConsistent = true) =>
        new(id, "q-" + id, expectAbstain,
            outcome ?? DefaultOutcome(answer, expectAbstain, faithfulness, numbersConsistent),
            answer, hit, faithfulness, correctness, ReferenceSupport: 1.0, numbersConsistent, CitesGold: hit,
            SourceChunkIds: [id + "#0"], Evidence: [],
            AnswerText: answer == AnswerKind.Answered ? "An answer [Source 1]." : null,
            JudgeError: outcome == CaseOutcome.JudgeError ? "judge threw" : null,
            Error: null, Latency: TimeSpan.FromMilliseconds(3));

    public static EvalRunRecord Run(IReadOnlyList<EvalCaseRecord> cases, EvalRunIdentity? identity = null) =>
        new(EvalRunRecord.CurrentSchemaVersion, identity ?? Identity(), cases);

    public static IReadOnlyList<EvalCaseRecord> Cases(int count, Func<int, EvalCaseRecord> make) =>
        [.. Enumerable.Range(0, count).Select(make)];

    public static EvidenceIdentity Evidence(string chunkId) =>
        new("tenant-a", chunkId.Split('#')[0], "sha-0123456789abcdef", ContentHash.Sha256Hex("text of " + chunkId),
            new EvidenceLocator(0, 12, PageNumber: 2, Region: new RegionBox(0.1, 0.2, 0.3, 0.4), SectionPath: "Leave/Sick"),
            chunkId, "g-hr-001");

    private static CaseOutcome DefaultOutcome(AnswerKind answer, bool expectAbstain, double faithfulness, bool numbersConsistent) =>
        answer switch
        {
            AnswerKind.Abstained => expectAbstain ? CaseOutcome.Pass : CaseOutcome.Fail,
            AnswerKind.Answered when !expectAbstain && numbersConsistent && faithfulness >= 0.8 => CaseOutcome.Pass,
            _ => CaseOutcome.Fail,
        };
}
