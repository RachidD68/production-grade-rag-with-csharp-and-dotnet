using RagInDotNet.Tools.EvalRunner;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;

namespace SmartDocs.EvalTests;

public sealed class OfflineExtractiveGeneratorTests
{
    private static readonly PromptTemplateEngine Prompts = new(new TokenCounter());

    private static RetrievalResult Source(string documentId, string text)
    {
        var meta = new DocumentMetadata(documentId, "hr", "HR", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new RetrievalResult(new DocumentChunk($"{documentId}#0", documentId, 0, text, 0, text.Length, meta), 1.0);
    }

    [Fact]
    public void Answers_with_the_best_matching_sentence_and_cites_its_source()
    {
        var (prompt, _) = Prompts.Build("How many paid vacation days do I get?",
        [
            Source("payroll", "Salaries are paid on the last business day of each month."),
            Source("vacation", "Employees accrue twenty paid vacation days per fiscal year. Unused days roll over."),
        ]);

        var answer = OfflineExtractiveGenerator.Answer(prompt);

        Assert.Equal("Employees accrue twenty paid vacation days per fiscal year [Source 2].", answer);
    }

    [Fact]
    public void Abstains_when_no_context_was_retrieved()
    {
        var (prompt, _) = Prompts.Build("How many paid vacation days do I get?", []);

        Assert.Equal(EvalHarness.AbstentionMarker, OfflineExtractiveGenerator.Answer(prompt));
    }

    [Fact]
    public void Abstains_when_no_sentence_shares_a_word_with_the_question()
    {
        var (prompt, _) = Prompts.Build("Can the company pay for a certification exam?",
            [Source("payroll", "Salaries are paid on the last business day of each month.")]);

        Assert.Equal(EvalHarness.AbstentionMarker, OfflineExtractiveGenerator.Answer(prompt));
    }

    [Theory]
    [InlineData("", "Empty")]
    [InlineData("  \n", "Empty")]
    [InlineData("I don't know based on the available sources.", "Abstained")]
    [InlineData("\"I don't know based on the available sources\"", "Abstained")]
    [InlineData("Twenty days [Source 1].", "Answered")]
    public void Pipeline_answers_are_classified(string answer, string expected) =>
        Assert.Equal(Enum.Parse<AnswerStatus>(expected), EvalHarness.Classify(answer));
}
