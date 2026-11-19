using System.Text.Json.Serialization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Evaluation.Runs;

/// <summary>What the pipeline returned when it was asked one gold question.</summary>
public enum AnswerKind
{
    /// <summary>A non-empty answer that is not the refusal sentence.</summary>
    Answered,

    /// <summary>The prompt template's refusal sentence.</summary>
    Abstained,

    /// <summary>An empty or whitespace answer.</summary>
    Empty,

    /// <summary>The pipeline threw; the message is kept in <see cref="EvalCaseRecord.Error"/>.</summary>
    Failed,
}

/// <summary>The verdict on one case, which a paired comparison counts in pass flips.</summary>
public enum CaseOutcome
{
    /// <summary>The case met the <see cref="OutcomePolicy"/>, or abstained where abstaining is correct.</summary>
    Pass,

    /// <summary>The case was answered wrongly, not answered, or answered where it should have abstained.</summary>
    Fail,

    /// <summary>The answer was graded, but the judge extracted no claim to score.</summary>
    Unscored,

    /// <summary>The judge threw or returned a verdict it could not parse; the case has no score.</summary>
    JudgeError,
}

/// <summary>
/// Everything a paired comparison must agree on before two runs may be compared,
/// plus what describes the run itself.
/// </summary>
/// <param name="RunId">A unique id for this run (not compared).</param>
/// <param name="GoldSetName">The gold set, e.g. <c>smartdocs-hr</c>.</param>
/// <param name="GoldSetSha256">SHA-256 of the gold-set file, line endings normalized to LF.</param>
/// <param name="CorpusFingerprint">SHA-256 over the corpus the gold set was written for.</param>
/// <param name="K">Retrieved chunk slots per question.</param>
/// <param name="Generator">The generator's recorded name, e.g. <c>offline-extractive</c>.</param>
/// <param name="Judge">The faithfulness judge's recorded name, e.g. <c>offline-word-overlap</c>.</param>
/// <param name="Composition">The pipeline composition that ran (not compared: it is what a candidate changes).</param>
/// <param name="IndexGeneration">The index generation the run read, when it was pinned to one.</param>
/// <param name="PromptTemplateVersion">The prompt template version, when the composition names one.</param>
/// <param name="StartedUtc">When the run started (not compared).</param>
public sealed record EvalRunIdentity(
    string RunId,
    string GoldSetName,
    string GoldSetSha256,
    string CorpusFingerprint,
    int K,
    string Generator,
    string Judge,
    string Composition,
    string? IndexGeneration,
    string? PromptTemplateVersion,
    DateTimeOffset StartedUtc);

/// <summary>
/// One case of a run (schema 4). Every field of the schema 3 baseline row keeps its
/// meaning, numeric scores included: they are 0 when the case was not answered.
/// </summary>
/// <param name="CaseId">The stable case id; runs are paired by it, never by position.</param>
/// <param name="Query">The gold question.</param>
/// <param name="ExpectAbstain">The corpus cannot answer the case; abstaining is correct.</param>
/// <param name="Outcome">The case verdict (<see cref="CaseOutcomeClassifier"/>).</param>
/// <param name="Answer">What the pipeline returned.</param>
/// <param name="Hit">Whether the top K retrieved chunks contained a gold document.</param>
/// <param name="Faithfulness">Faithfulness of the answer to its sources; 0 unless answered.</param>
/// <param name="Correctness">Reference correctness; 0 unless answered, 1 for a correct abstention.</param>
/// <param name="ReferenceSupport">Harness check: support of the reference answer by the retrieved passages.</param>
/// <param name="NumbersConsistent">Whether every number in the answer agrees with the reference.</param>
/// <param name="CitesGold">Whether the answer cites a source from a gold document.</param>
/// <param name="SourceChunkIds">Chunk ids of the sources placed in the prompt, in order.</param>
/// <param name="Evidence">The evidence identity of each of those sources, in the same order.</param>
/// <param name="AnswerText">The generated answer, when there was one.</param>
/// <param name="JudgeError">Why the judge failed, when <paramref name="Outcome"/> is <see cref="CaseOutcome.JudgeError"/>.</param>
/// <param name="Error">The exception message when <paramref name="Answer"/> is <see cref="AnswerKind.Failed"/>.</param>
/// <param name="Latency">Wall-clock time to answer and grade the case.</param>
public sealed record EvalCaseRecord(
    string CaseId,
    string Query,
    bool ExpectAbstain,
    CaseOutcome Outcome,
    AnswerKind Answer,
    bool Hit,
    double Faithfulness,
    double Correctness,
    double ReferenceSupport,
    bool NumbersConsistent,
    bool CitesGold,
    IReadOnlyList<string> SourceChunkIds,
    IReadOnlyList<EvidenceIdentity> Evidence,
    string? AnswerText,
    string? JudgeError,
    string? Error,
    TimeSpan Latency)
{
    /// <summary>Claims the judge graded SUPPORTED (also in the schema 3 report).</summary>
    public int SupportedClaims { get; init; }

    /// <summary>Claims graded PARTIALLY_SUPPORTED.</summary>
    public int PartiallySupportedClaims { get; init; }

    /// <summary>Claims graded NOT_SUPPORTED.</summary>
    public int NotSupportedClaims { get; init; }

    /// <summary>Token F1 of the answer against the reference, before the number check.</summary>
    public double ReferenceF1 { get; init; }

    /// <summary>The contradicting numbers, one line each; empty or absent when consistent.</summary>
    public IReadOnlyList<string>? Contradictions { get; init; }
}

/// <summary>
/// A whole run: its identity and its cases, in the order they ran. Serialized
/// as the committed <c>eval-baseline.json</c> (<see cref="EvalRunJson"/>) and as
/// a JSONL record (<see cref="JsonlEvalResultRecorder"/>).
/// </summary>
/// <param name="SchemaVersion">Always <see cref="CurrentSchemaVersion"/> for a run this library writes.</param>
/// <param name="Identity">What the run must agree on with any run it is compared with.</param>
/// <param name="Cases">One record per gold case.</param>
public sealed record EvalRunRecord(int SchemaVersion, EvalRunIdentity Identity, IReadOnlyList<EvalCaseRecord> Cases)
{
    /// <summary>
    /// The schema this library writes and reads. Schema 3 (the previous baseline,
    /// no outcomes and no identity block) is refused: re-record the baseline.
    /// </summary>
    public const int CurrentSchemaVersion = 4;

    /// <summary>How many cases have <paramref name="outcome"/>.</summary>
    public int Count(CaseOutcome outcome) => Cases.Count(c => c.Outcome == outcome);

    /// <summary>
    /// Pass / (Pass + Fail). <see cref="CaseOutcome.Unscored"/> and
    /// <see cref="CaseOutcome.JudgeError"/> cases are left out (report them with
    /// <see cref="Count"/>); 0 when nothing was scored.
    /// </summary>
    [JsonIgnore]
    public double PassRate
    {
        get
        {
            int pass = Count(CaseOutcome.Pass);
            int scored = pass + Count(CaseOutcome.Fail);
            return scored == 0 ? 0 : (double)pass / scored;
        }
    }

    /// <summary>Share of answerable cases whose top K contained a gold document (schema 3 definition).</summary>
    [JsonIgnore]
    public double HitRate => Share(c => c.Hit);

    /// <summary>Share of answerable cases that got a real answer (schema 3 definition).</summary>
    [JsonIgnore]
    public double AnswerRate => Share(c => c.Answer == AnswerKind.Answered);

    private double Share(Func<EvalCaseRecord, bool> predicate)
    {
        int answerable = Cases.Count(c => !c.ExpectAbstain);
        return answerable == 0 ? 0 : (double)Cases.Count(c => !c.ExpectAbstain && predicate(c)) / answerable;
    }
}
