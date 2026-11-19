namespace SmartDocs.Evaluation.Runs;

/// <summary>The thresholds an answered case must meet to <see cref="CaseOutcome.Pass"/> (reference).</summary>
/// <param name="MinFaithfulness">Minimum faithfulness of an answered case.</param>
/// <param name="MinCorrectness">Minimum reference correctness, or <see langword="null"/> for none.</param>
public sealed record OutcomePolicy(double MinFaithfulness = 0.8, double? MinCorrectness = null);

/// <summary>Turns what happened on one case into its <see cref="CaseOutcome"/>.</summary>
public static class CaseOutcomeClassifier
{
    /// <summary>
    /// Classify one case, first rule that applies:
    /// <list type="number">
    ///   <item>an <see cref="AnswerKind.Empty"/> or <see cref="AnswerKind.Failed"/> answer is a <see cref="CaseOutcome.Fail"/>;</item>
    ///   <item>an abstention passes when the case expects one, and fails otherwise;</item>
    ///   <item>an answer to a case that expects an abstention fails, however faithful;</item>
    ///   <item>a judge that threw, or returned a verdict it could not parse, gives <see cref="CaseOutcome.JudgeError"/>;</item>
    ///   <item>no assessment, or one with no claims, gives <see cref="CaseOutcome.Unscored"/>;</item>
    ///   <item>a number that contradicts the reference fails;</item>
    ///   <item>otherwise the case passes when it meets <paramref name="policy"/>.</item>
    /// </list>
    /// </summary>
    /// <param name="answer">What the pipeline returned.</param>
    /// <param name="expectAbstain">Whether the case is unanswerable from the corpus.</param>
    /// <param name="numbersConsistent">Whether the answer's numbers agree with the reference.</param>
    /// <param name="assessment">The judge's faithfulness assessment, if the answer was graded.</param>
    /// <param name="correctness">The reference correctness of the answer.</param>
    /// <param name="judgeFailure">The exception the judge raised, if any.</param>
    /// <param name="policy">The pass thresholds.</param>
    public static CaseOutcome Classify(
        AnswerKind answer,
        bool expectAbstain,
        bool numbersConsistent,
        FaithfulnessAssessment? assessment,
        double correctness,
        Exception? judgeFailure,
        OutcomePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        switch (answer)
        {
            case AnswerKind.Empty or AnswerKind.Failed:
                return CaseOutcome.Fail;
            case AnswerKind.Abstained:
                return expectAbstain ? CaseOutcome.Pass : CaseOutcome.Fail;
        }
        if (expectAbstain)
        {
            return CaseOutcome.Fail;
        }
        if (judgeFailure is not null)
        {
            return CaseOutcome.JudgeError;
        }
        if (assessment is null
            || assessment.SupportedClaims + assessment.PartiallySupportedClaims + assessment.NotSupportedClaims == 0)
        {
            return CaseOutcome.Unscored;
        }
        if (!numbersConsistent)
        {
            return CaseOutcome.Fail;
        }
        bool faithful = assessment.FaithfulnessScore >= policy.MinFaithfulness;
        bool correct = policy.MinCorrectness is not { } minimum || correctness >= minimum;
        return faithful && correct ? CaseOutcome.Pass : CaseOutcome.Fail;
    }
}
