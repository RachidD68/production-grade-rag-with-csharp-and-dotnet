using System.Globalization;

namespace SmartDocs.Evaluation.Runs;

/// <summary>One case as the baseline and the candidate recorded it (reference).</summary>
/// <param name="CaseId">The shared case id.</param>
/// <param name="Baseline">The baseline's record of the case.</param>
/// <param name="Candidate">The candidate's record of the case.</param>
public sealed record PairedCase(string CaseId, EvalCaseRecord Baseline, EvalCaseRecord Candidate);

/// <summary>
/// A case-by-case comparison of a candidate run with a baseline. The schema 3
/// quantities keep their schema 3 definitions; the pass-flip test and the
/// unscored and judge-error counts are new in schema 4.
/// </summary>
/// <param name="Pairs">The cases present in both runs, in the candidate's order.</param>
/// <param name="OnlyInBaseline">Case ids the candidate lost.</param>
/// <param name="OnlyInCandidate">Case ids the candidate added.</param>
/// <param name="HitFlips">McNemar on retrieval hits, over the answerable pairs.</param>
/// <param name="AnsweredFlips">McNemar on answered versus not answered, over the answerable pairs.</param>
/// <param name="PassFlips">McNemar on <see cref="CaseOutcome.Pass"/>, over the pairs scored in both runs.</param>
/// <param name="HitRateDrop">Baseline minus candidate hit rate, over the answerable pairs.</param>
/// <param name="FaithfulnessDrop">Baseline minus candidate mean faithfulness, over the answerable pairs (unanswered = 0).</param>
/// <param name="CorrectnessDrop">Baseline minus candidate mean correctness, over every pair (unanswered = 0).</param>
/// <param name="AnswerRateDrop">Baseline minus candidate answer rate, over the answerable pairs.</param>
/// <param name="FaithfulnessDelta">Paired bootstrap of candidate − baseline faithfulness, answerable pairs scored in both runs.</param>
/// <param name="CorrectnessDelta">Paired bootstrap of candidate − baseline correctness, every pair scored in both runs.</param>
/// <param name="UnscoredPairs">Pairs where either run recorded <see cref="CaseOutcome.Unscored"/>.</param>
/// <param name="JudgeErrorPairs">Pairs where either run recorded <see cref="CaseOutcome.JudgeError"/>.</param>
/// <param name="IdentityMismatch">Why the two runs cannot be compared at all, or <see langword="null"/>.</param>
public sealed record PairedComparison(
    IReadOnlyList<PairedCase> Pairs,
    IReadOnlyList<string> OnlyInBaseline,
    IReadOnlyList<string> OnlyInCandidate,
    McNemarResult HitFlips,
    McNemarResult AnsweredFlips,
    McNemarResult PassFlips,
    double HitRateDrop,
    double FaithfulnessDrop,
    double CorrectnessDrop,
    double AnswerRateDrop,
    DeltaVerdict FaithfulnessDelta,
    DeltaVerdict CorrectnessDelta,
    int UnscoredPairs,
    int JudgeErrorPairs,
    string? IdentityMismatch);

/// <summary>Pairs two runs by case id and computes every quantity the gate reads.</summary>
public static class PairedComparer
{
    /// <summary>The fixed bootstrap seed, so the confidence intervals reproduce.</summary>
    public const int DefaultBootstrapSeed = 20_260_622;

    /// <summary>
    /// Compare <paramref name="candidate"/> with <paramref name="baseline"/>. The
    /// runs must share schema, gold set, corpus, K, generator and judge, and list
    /// each case once; otherwise <see cref="PairedComparison.IdentityMismatch"/>
    /// says why and <see cref="PairedGate"/> refuses the comparison.
    /// </summary>
    /// <remarks>
    /// Hit, answered, faithfulness and hit-rate quantities are taken over the
    /// answerable pairs (the candidate does not expect an abstention), as in schema 3;
    /// correctness over every pair. A pair is <em>scored</em> when both outcomes are
    /// <see cref="CaseOutcome.Pass"/> or <see cref="CaseOutcome.Fail"/>: only scored
    /// pairs enter the paired deltas and the pass flips. The drops keep the schema 3
    /// definition over all pairs, so an unscored case recorded at 0 can block, never hide.
    /// </remarks>
    public static PairedComparison Compare(EvalRunRecord baseline, EvalRunRecord candidate, int bootstrapSeed = DefaultBootstrapSeed)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        var mismatch = Mismatch(baseline, candidate);

        var baselineById = new Dictionary<string, EvalCaseRecord>(StringComparer.Ordinal);
        foreach (var c in baseline.Cases)
        {
            baselineById.TryAdd(c.CaseId, c);
        }
        var candidateIds = candidate.Cases.Select(c => c.CaseId).ToHashSet(StringComparer.Ordinal);
        var pairs = new List<PairedCase>(candidate.Cases.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in candidate.Cases)
        {
            if (seen.Add(c.CaseId) && baselineById.TryGetValue(c.CaseId, out var b))
            {
                pairs.Add(new PairedCase(c.CaseId, b, c));
            }
        }
        var onlyInBaseline = baselineById.Keys.Where(id => !candidateIds.Contains(id)).Order(StringComparer.Ordinal).ToList();
        var onlyInCandidate = candidateIds.Where(id => !baselineById.ContainsKey(id)).Order(StringComparer.Ordinal).ToList();

        var answerable = pairs.Where(p => !p.Candidate.ExpectAbstain).ToList();
        if (answerable.Count == 0)
        {
            answerable = pairs;
        }
        var scored = pairs.Where(IsScored).ToList();
        var scoredAnswerable = answerable.Where(IsScored).ToList();

        return new PairedComparison(
            pairs,
            onlyInBaseline,
            onlyInCandidate,
            HitFlips: Flips(answerable, c => c.Hit),
            AnsweredFlips: Flips(answerable, c => c.Answer == AnswerKind.Answered),
            PassFlips: Flips(scored, c => c.Outcome == CaseOutcome.Pass),
            HitRateDrop: Drop(answerable, c => c.Hit ? 1.0 : 0.0),
            FaithfulnessDrop: Drop(answerable, c => c.Faithfulness),
            CorrectnessDrop: Drop(pairs, c => c.Correctness),
            AnswerRateDrop: Drop(answerable, c => c.Answer == AnswerKind.Answered ? 1.0 : 0.0),
            FaithfulnessDelta: Delta(scoredAnswerable, c => c.Faithfulness, bootstrapSeed),
            CorrectnessDelta: Delta(scored, c => c.Correctness, bootstrapSeed),
            UnscoredPairs: pairs.Count(p => p.Baseline.Outcome == CaseOutcome.Unscored || p.Candidate.Outcome == CaseOutcome.Unscored),
            JudgeErrorPairs: pairs.Count(p => p.Baseline.Outcome == CaseOutcome.JudgeError || p.Candidate.Outcome == CaseOutcome.JudgeError),
            IdentityMismatch: mismatch);
    }

    private static bool IsScored(PairedCase p) => IsScored(p.Baseline.Outcome) && IsScored(p.Candidate.Outcome);

    private static bool IsScored(CaseOutcome outcome) => outcome is CaseOutcome.Pass or CaseOutcome.Fail;

    private static McNemarResult Flips(List<PairedCase> pairs, Func<EvalCaseRecord, bool> pass) =>
        StatisticalSignificance.McNemar([.. pairs.Select(p => pass(p.Baseline))], [.. pairs.Select(p => pass(p.Candidate))]);

    private static double Drop(List<PairedCase> pairs, Func<EvalCaseRecord, double> value) =>
        pairs.Count == 0 ? 0 : pairs.Average(p => value(p.Baseline)) - pairs.Average(p => value(p.Candidate));

    private static DeltaVerdict Delta(List<PairedCase> pairs, Func<EvalCaseRecord, double> value, int seed) =>
        pairs.Count == 0
            ? new DeltaVerdict(0, new ConfidenceInterval(0, 0), IsSignificant: false)
            : StatisticalSignificance.PairedBootstrapDelta(
                [.. pairs.Select(p => value(p.Baseline))], [.. pairs.Select(p => value(p.Candidate))], seed);

    private static string? Mismatch(EvalRunRecord baseline, EvalRunRecord candidate)
    {
        var ic = CultureInfo.InvariantCulture;
        if (baseline.SchemaVersion != EvalRunRecord.CurrentSchemaVersion)
        {
            return string.Create(ic, $"baseline schema version {baseline.SchemaVersion} is not {EvalRunRecord.CurrentSchemaVersion}.");
        }
        if (candidate.SchemaVersion != EvalRunRecord.CurrentSchemaVersion)
        {
            return string.Create(ic, $"candidate schema version {candidate.SchemaVersion} is not {EvalRunRecord.CurrentSchemaVersion}.");
        }
        if (baseline.Cases.Count == 0)
        {
            return "baseline holds no cases.";
        }
        var b = baseline.Identity;
        var c = candidate.Identity;
        if (!string.Equals(b.GoldSetName, c.GoldSetName, StringComparison.Ordinal))
        {
            return $"baseline gold set '{b.GoldSetName}' differs from this run's '{c.GoldSetName}'.";
        }
        if (!string.Equals(b.GoldSetSha256, c.GoldSetSha256, StringComparison.Ordinal))
        {
            return "baseline was recorded on a different version of the gold set (gold-set hash mismatch).";
        }
        if (!string.Equals(b.CorpusFingerprint, c.CorpusFingerprint, StringComparison.Ordinal))
        {
            return "baseline was recorded on a different corpus (fingerprint mismatch).";
        }
        if (b.K != c.K)
        {
            return string.Create(ic, $"baseline K={b.K} differs from this run's K={c.K}.");
        }
        if (!string.Equals(b.Generator, c.Generator, StringComparison.Ordinal))
        {
            return $"baseline generator '{b.Generator}' differs from this run's '{c.Generator}'.";
        }
        if (!string.Equals(b.Judge, c.Judge, StringComparison.Ordinal))
        {
            return $"baseline judge '{b.Judge}' differs from this run's '{c.Judge}'.";
        }
        if (Duplicate(baseline) is { } d1)
        {
            return $"baseline lists case '{d1}' more than once.";
        }
        if (Duplicate(candidate) is { } d2)
        {
            return $"this run lists case '{d2}' more than once.";
        }
        return null;
    }

    private static string? Duplicate(EvalRunRecord run) =>
        run.Cases.GroupBy(x => x.CaseId, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1)?.Key;
}
