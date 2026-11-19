using SmartDocs.Evaluation;

namespace SmartDocs.UnitTests.Evaluation;

public sealed class ReferenceCorrectnessTests
{
    [Fact]
    public void Identical_text_scores_one()
    {
        var a = ReferenceCorrectness.Assess(
            "Employees get twenty paid vacation days per fiscal year.",
            "Employees get twenty paid vacation days per fiscal year.");

        Assert.Equal(1.0, a.TokenF1, precision: 6);
        Assert.True(a.NumbersConsistent);
        Assert.Equal(1.0, a.Score, precision: 6);
    }

    [Fact]
    public void Token_F1_ignores_case_punctuation_articles_and_citation_markers()
    {
        var f1 = ReferenceCorrectness.TokenF1(
            "THE referral bonus is three thousand dollars, per successful hire [Source 2].",
            "Referral bonus is three thousand dollars per successful hire");

        Assert.Equal(1.0, f1, precision: 6);
    }

    [Fact]
    public void Token_F1_is_the_harmonic_mean_of_token_precision_and_recall()
    {
        // answer tokens: employees accrue 20 paid vacation days per fiscal year earned monthly (11)
        // reference:     employees get 20 paid vacation days per fiscal year (9); 8 shared.
        var f1 = ReferenceCorrectness.TokenF1(
            "Employees accrue twenty paid vacation days per fiscal year, earned monthly.",
            "Employees get twenty paid vacation days per fiscal year.");

        double p = 8.0 / 11, r = 8.0 / 9;
        Assert.Equal(2 * p * r / (p + r), f1, precision: 6);
    }

    [Theory]
    [InlineData("", "Employees get twenty days.")]
    [InlineData("Employees get twenty days.", "")]
    public void An_empty_side_scores_zero(string answer, string reference)
    {
        Assert.Equal(0.0, ReferenceCorrectness.TokenF1(answer, reference));
    }

    [Theory]
    [InlineData("twenty days", 20)]
    [InlineData("20 days", 20)]
    [InlineData("seventy-five dollars", 75)]
    [InlineData("fifteen hundred dollars", 1500)]
    [InlineData("$1,500", 1500)]
    [InlineData("two thousand dollars", 2000)]
    [InlineData("three thousand five hundred", 3500)]
    [InlineData("one hundred and twenty days", 120)]
    [InlineData("2.5 percent", 2.5)]
    public void Numbers_are_read_from_digits_and_number_words(string text, double expected)
    {
        var q = Assert.Single(ReferenceCorrectness.ExtractQuantities(text));

        Assert.Equal((decimal)expected, q.Value);
    }

    [Fact]
    public void Digits_and_number_words_are_the_same_token_for_F1()
    {
        Assert.Equal(1.0, ReferenceCorrectness.TokenF1("$1,500 per year", "fifteen hundred dollars per year"), precision: 6);
        Assert.Equal(1.0, ReferenceCorrectness.TokenF1("within 30 days", "within thirty days"), precision: 6);
    }

    [Theory]
    [InlineData("Employees get thirty paid vacation days per fiscal year.", "Employees get twenty paid vacation days per fiscal year.")]
    [InlineData("Submit receipts within thirty days.", "Submit receipts within twenty days.")]
    [InlineData("The referral bonus is thirty thousand dollars per successful hire.", "The referral bonus is three thousand dollars per successful hire.")]
    [InlineData("New parents get six weeks of parental leave.", "New parents get sixteen weeks of fully paid parental leave.")]
    [InlineData("Records are kept for employment plus 10 years.", "Records are kept for employment plus three years.")]
    [InlineData("The stipend is $1,200 a year.", "The stipend is fifteen hundred dollars per year.")]
    public void A_contradicting_number_fails_the_check_and_zeroes_the_score(string answer, string reference)
    {
        var a = ReferenceCorrectness.Assess(answer, reference);

        Assert.False(a.NumbersConsistent);
        Assert.NotEmpty(a.Contradictions);
        Assert.Equal(0.0, a.Score);
        Assert.True(a.TokenF1 > 0.5); // the words alone would have looked right
    }

    [Theory]
    [InlineData("You may work remotely up to 3 days a week.", "You can work remotely up to three days a week with manager approval.")]
    [InlineData("Unused days roll over up to a maximum of ten; employees accrue twenty paid vacation days.", "Employees get twenty paid vacation days per fiscal year.")]
    [InlineData("Core hours are 10 AM to 3 PM, and remote work is allowed three days per week.", "Remote work is allowed up to three days a week.")]
    [InlineData("Harassment can be reported through the ethics hotline.", "Harassment can be reported anonymously through the ethics hotline.")]
    public void Matching_or_unrelated_numbers_are_consistent(string answer, string reference)
    {
        Assert.True(ReferenceCorrectness.Assess(answer, reference).NumbersConsistent);
    }

    [Theory]
    [InlineData("No one may carry more than 5 days.", "Up to five days carry over.")]
    [InlineData("Any one of the ten days can be moved.", "Up to ten days can be moved.")]
    public void One_used_as_a_pronoun_is_not_a_number(string answer, string reference)
    {
        var a = ReferenceCorrectness.Assess(answer, reference);

        Assert.True(a.NumbersConsistent, string.Join("; ", a.Contradictions));
        Assert.DoesNotContain(ReferenceCorrectness.ExtractQuantities(answer), q => q.Value == 1);
    }

    [Theory]
    [InlineData("Submit the form within 3 days. You get twenty vacation days.", "Employees get twenty paid vacation days per fiscal year.")]
    [InlineData("Submit the form within 3 days. You get twenty vacation days.", "twenty paid vacation days")]
    [InlineData("Receipts are due within 30 days; you get twenty vacation days.", "Employees get twenty paid vacation days per fiscal year.")]
    public void A_bare_shared_unit_in_an_unrelated_clause_is_not_a_contradiction(string answer, string reference)
    {
        var a = ReferenceCorrectness.Assess(answer, reference);

        Assert.True(a.NumbersConsistent, string.Join("; ", a.Contradictions));
    }

    [Theory]
    [InlineData("You get thirty days.", "You get twenty days.")]
    [InlineData("Thirty days.", "Employees get twenty paid vacation days per fiscal year.")]
    public void A_bare_unit_still_contradicts_when_the_clause_says_nothing_else(string answer, string reference)
    {
        Assert.False(ReferenceCorrectness.Assess(answer, reference).NumbersConsistent);
    }

    [Fact]
    public void Known_limit_a_value_the_reference_states_elsewhere_clears_the_answer()
    {
        // Documented false negative: any comparable reference number with the same
        // value clears the answer, even one the reference states about something else.
        var a = ReferenceCorrectness.Assess(
            "You get thirty days.",
            "Employees get twenty paid vacation days per fiscal year; up to thirty days total with carry-over.");

        Assert.True(a.NumbersConsistent);
    }

    [Fact]
    public void A_contradiction_names_both_numbers()
    {
        var a = ReferenceCorrectness.Assess("Employees get thirty paid vacation days.", "Employees get twenty paid vacation days.");

        var message = Assert.Single(a.Contradictions);
        Assert.Contains("30", message, StringComparison.Ordinal);
        Assert.Contains("20", message, StringComparison.Ordinal);
    }
}
