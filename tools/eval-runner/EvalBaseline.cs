using System.Text.Json.Serialization;
using SmartDocs.Evaluation;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>One case's recorded outcome in a baseline, keyed by <see cref="CaseId"/>.</summary>
/// <param name="CaseId">The stable case id the next run is matched against.</param>
/// <param name="Hit">Whether top-K retrieval contained a gold document.</param>
/// <param name="ReferenceSupport">Reference-answer support (harness check).</param>
/// <param name="Status">What the pipeline returned.</param>
/// <param name="Faithfulness">Generated-answer faithfulness, 0 when unanswered.</param>
/// <param name="CitesGold">Whether the answer cited a gold document.</param>
/// <param name="Correctness">Reference correctness of the answer, 0 when unanswered or contradicting a number.</param>
/// <param name="NumbersConsistent">Whether the answer's numbers agreed with the reference.</param>
/// <param name="ExpectAbstain">Whether the case is unanswerable (abstaining is correct).</param>
internal sealed record BaselineCase(
    string CaseId,
    bool Hit,
    double ReferenceSupport,
    AnswerStatus Status,
    double Faithfulness,
    bool CitesGold,
    double Correctness,
    bool NumbersConsistent,
    bool ExpectAbstain);

/// <summary>
/// A serialisable snapshot of one eval run's per-case outcomes, keyed by case
/// id — enough for the next run to compute a <em>paired</em> comparison. Written
/// by <c>--write-baseline</c> (or <c>--bootstrap-baseline</c>) and read by
/// <c>--baseline</c> / <c>--gate</c>. The identity fields (schema, generator,
/// judge, K, corpus fingerprint) must match the current run, or the comparison
/// is refused rather than silently pairing unrelated numbers.
/// </summary>
internal sealed record EvalBaseline(
    int SchemaVersion,
    string Generator,
    string Judge,
    int K,
    string CorpusFingerprint,
    IReadOnlyList<BaselineCase> Cases)
{
    /// <summary>
    /// The schema this runner writes. Version 1 (unkeyed per-query lists) and
    /// version 2 (no reference correctness) are no longer read.
    /// </summary>
    public const int CurrentSchemaVersion = 3;

    public static EvalBaseline FromReport(EvalRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return new EvalBaseline(
            CurrentSchemaVersion,
            report.Generator,
            report.Judge,
            report.K,
            report.CorpusFingerprint,
            [.. report.Cases.Select(c => new BaselineCase(
                c.CaseId, c.Hit, c.ReferenceSupport, c.Status, c.Faithfulness, c.CitesGold,
                c.Correctness, c.NumbersConsistent, c.ExpectAbstain))]);
    }
}

/// <summary>The per-case report written by <c>--report</c>: answers, sources and verdicts.</summary>
internal sealed record EvalReportFile(
    string Generator,
    string Judge,
    int K,
    string CorpusFingerprint,
    RetrievalMetrics Retrieval,
    double HitRate,
    double AnswerRate,
    double MeanFaithfulness,
    double MeanFaithfulnessAnswered,
    double MeanReferenceSupport,
    double CitesGoldRate,
    double MeanCorrectness,
    double MeanCorrectnessAnswered,
    int NumberContradictionCount,
    double AbstentionAccuracy,
    IReadOnlyList<CaseResult> Cases)
{
    public static EvalReportFile FromReport(EvalRunReport r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return new EvalReportFile(r.Generator, r.Judge, r.K, r.CorpusFingerprint, r.Retrieval,
            r.HitRate, r.AnswerRate, r.MeanFaithfulness, r.MeanFaithfulnessAnswered,
            r.MeanReferenceSupport, r.CitesGoldRate, r.MeanCorrectness, r.MeanCorrectnessAnswered,
            r.NumberContradictionCount, r.AbstentionAccuracy, r.Cases);
    }
}

/// <summary>Source-generated JSON context for the baseline and report files (trim/AOT friendly).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, NewLine = "\n", UseStringEnumConverter = true)]
[JsonSerializable(typeof(EvalBaseline))]
[JsonSerializable(typeof(EvalReportFile))]
internal sealed partial class EvalJsonContext : JsonSerializerContext;
