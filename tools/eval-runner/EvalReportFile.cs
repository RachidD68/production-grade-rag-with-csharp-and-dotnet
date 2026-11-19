using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;
using SmartDocs.Evaluation.Runs;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>How many cases ended in each <see cref="CaseOutcome"/>.</summary>
internal sealed record OutcomeCounts(int Pass, int Fail, int Unscored, int JudgeError);

/// <summary>
/// The per-case report written by <c>--report</c> (CI uploads it as
/// <c>eval-report.json</c>): the run identity, the aggregate metrics, and every
/// case with its answer, sources, evidence and verdicts.
/// </summary>
internal sealed record EvalReportFile(
    int SchemaVersion,
    EvalRunIdentity Identity,
    RetrievalMetrics Retrieval,
    double HitRate,
    double AnswerRate,
    double PassRate,
    OutcomeCounts Outcomes,
    double MeanFaithfulness,
    double MeanFaithfulnessAnswered,
    double MeanReferenceSupport,
    double CitesGoldRate,
    double MeanCorrectness,
    double MeanCorrectnessAnswered,
    int NumberContradictionCount,
    double AbstentionAccuracy,
    IReadOnlyList<EvalCaseRecord> Cases)
{
    public static EvalReportFile FromReport(EvalRunReport r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var run = r.Record;
        return new EvalReportFile(run.SchemaVersion, run.Identity, r.Retrieval,
            r.HitRate, r.AnswerRate, run.PassRate,
            new OutcomeCounts(run.Count(CaseOutcome.Pass), run.Count(CaseOutcome.Fail),
                run.Count(CaseOutcome.Unscored), run.Count(CaseOutcome.JudgeError)),
            r.MeanFaithfulness, r.MeanFaithfulnessAnswered,
            r.MeanReferenceSupport, r.CitesGoldRate, r.MeanCorrectness, r.MeanCorrectnessAnswered,
            r.NumberContradictionCount, r.AbstentionAccuracy, run.Cases);
    }

    /// <summary>The report as indented JSON with LF line endings.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, ReportJson.TypeInfo).Replace("\r\n", "\n", StringComparison.Ordinal);
}

/// <summary>Source-generated JSON for the report file (trim/AOT friendly).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, NewLine = "\n", UseStringEnumConverter = true)]
[JsonSerializable(typeof(EvalReportFile))]
internal sealed partial class EvalJsonContext : JsonSerializerContext;

internal static class ReportJson
{
    private static readonly JsonSerializerOptions Options = Create();

    public static JsonTypeInfo<EvalReportFile> TypeInfo => (JsonTypeInfo<EvalReportFile>)Options.GetTypeInfo(typeof(EvalReportFile));

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(EvalJsonContext.Default.Options)
        {
            // EvidenceIdentity.StorageKey is computed from three members already in the file.
            TypeInfoResolver = EvalJsonContext.Default.WithAddedModifier(static info =>
            {
                if (info.Type == typeof(EvidenceIdentity))
                {
                    for (int i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        if (info.Properties[i].Name == nameof(EvidenceIdentity.StorageKey))
                        {
                            info.Properties.RemoveAt(i);
                        }
                    }
                }
            }),
        };
        options.MakeReadOnly();
        return options;
    }
}
