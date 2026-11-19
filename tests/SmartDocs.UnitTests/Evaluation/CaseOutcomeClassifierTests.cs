using SmartDocs.Evaluation;
using SmartDocs.Evaluation.Runs;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>Every branch of the outcome table of <see cref="CaseOutcomeClassifier"/>.</summary>
public sealed class CaseOutcomeClassifierTests
{
    private static readonly OutcomePolicy Policy = new();

    private static FaithfulnessAssessment Graded(double score, int claims = 2) =>
        new("q", "a", SupportedClaims: claims, PartiallySupportedClaims: 0, NotSupportedClaims: 0, score);

    private static CaseOutcome Classify(
        AnswerKind answer,
        bool expectAbstain = false,
        bool numbersConsistent = true,
        FaithfulnessAssessment? assessment = null,
        double correctness = 0.9,
        Exception? judgeFailure = null,
        OutcomePolicy? policy = null) =>
        CaseOutcomeClassifier.Classify(answer, expectAbstain, numbersConsistent, assessment, correctness, judgeFailure, policy ?? Policy);

    [Theory]
    [InlineData(AnswerKind.Empty, false)]
    [InlineData(AnswerKind.Empty, true)]
    [InlineData(AnswerKind.Failed, false)]
    [InlineData(AnswerKind.Failed, true)]
    public void An_empty_or_failed_answer_fails_whatever_the_case_expects(AnswerKind answer, bool expectAbstain) =>
        Assert.Equal(CaseOutcome.Fail, Classify(answer, expectAbstain, assessment: Graded(1.0)));

    [Fact]
    public void Abstaining_on_an_unanswerable_case_passes() =>
        Assert.Equal(CaseOutcome.Pass, Classify(AnswerKind.Abstained, expectAbstain: true));

    [Fact]
    public void Abstaining_on_an_answerable_case_fails() =>
        Assert.Equal(CaseOutcome.Fail, Classify(AnswerKind.Abstained, expectAbstain: false));

    [Fact]
    public void Answering_an_unanswerable_case_fails_however_faithful_the_answer() =>
        Assert.Equal(CaseOutcome.Fail, Classify(AnswerKind.Answered, expectAbstain: true, assessment: Graded(1.0)));

    [Fact]
    public void A_judge_that_threw_is_a_judge_error_not_a_fail() =>
        Assert.Equal(CaseOutcome.JudgeError,
            Classify(AnswerKind.Answered, judgeFailure: new FormatException("unparsable verdict")));

    [Fact]
    public void A_judge_failure_on_an_unanswerable_answered_case_is_still_a_fail() =>
        Assert.Equal(CaseOutcome.Fail,
            Classify(AnswerKind.Answered, expectAbstain: true, judgeFailure: new HttpRequestException("503")));

    [Fact]
    public void An_answer_without_extracted_claims_is_unscored() =>
        Assert.Equal(CaseOutcome.Unscored, Classify(AnswerKind.Answered, assessment: Graded(0, claims: 0)));

    [Fact]
    public void An_answered_case_with_no_assessment_is_unscored() =>
        Assert.Equal(CaseOutcome.Unscored, Classify(AnswerKind.Answered, assessment: null));

    [Fact]
    public void A_contradicted_number_fails_even_a_faithful_answer() =>
        Assert.Equal(CaseOutcome.Fail, Classify(AnswerKind.Answered, numbersConsistent: false, assessment: Graded(1.0)));

    [Theory]
    [InlineData(0.8, CaseOutcome.Pass)]
    [InlineData(0.95, CaseOutcome.Pass)]
    [InlineData(0.79, CaseOutcome.Fail)]
    public void Faithfulness_is_compared_with_the_policy_minimum(double score, CaseOutcome expected) =>
        Assert.Equal(expected, Classify(AnswerKind.Answered, assessment: Graded(score)));

    [Theory]
    [InlineData(0.6, CaseOutcome.Pass)]
    [InlineData(0.59, CaseOutcome.Fail)]
    public void A_correctness_minimum_applies_only_when_the_policy_sets_one(double correctness, CaseOutcome expected)
    {
        Assert.Equal(CaseOutcome.Pass, Classify(AnswerKind.Answered, assessment: Graded(1.0), correctness: 0.1));
        Assert.Equal(expected, Classify(AnswerKind.Answered, assessment: Graded(1.0), correctness: correctness,
            policy: new OutcomePolicy(MinCorrectness: 0.6)));
    }

    [Fact]
    public void The_default_policy_is_faithfulness_0_8_and_no_correctness_minimum()
    {
        Assert.Equal(0.8, Policy.MinFaithfulness);
        Assert.Null(Policy.MinCorrectness);
    }
}
