using RagInDotNet.Tools.EvalRunner;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Tokens;
using SmartDocs.Evaluation.Runs;
using SmartDocs.Generation;

namespace SmartDocs.EvalTests;

/// <summary>
/// The Core offline extractive client as the eval runner uses it: the prompt the
/// SmartDocs template builds goes in, a cited sentence or the refusal comes out.
/// </summary>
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

        var answer = OfflineExtractiveChatClient.Answer(prompt);

        Assert.Equal("Employees accrue twenty paid vacation days per fiscal year [Source 2].", answer);
    }

    [Fact]
    public void Abstains_when_no_context_was_retrieved()
    {
        var (prompt, _) = Prompts.Build("How many paid vacation days do I get?", []);

        Assert.Equal(EvalHarness.AbstentionMarker, OfflineExtractiveChatClient.Answer(prompt));
    }

    [Fact]
    public void Abstains_when_no_sentence_shares_a_word_with_the_question()
    {
        var (prompt, _) = Prompts.Build("Can the company pay for a certification exam?",
            [Source("payroll", "Salaries are paid on the last business day of each month.")]);

        Assert.Equal(EvalHarness.AbstentionMarker, OfflineExtractiveChatClient.Answer(prompt));
    }

    [Fact]
    public void Abstains_when_the_best_sentence_shares_one_word_out_of_three()
    {
        // "office" is the only shared word out of dress, code, office: a grounded
        // generator does not answer a dress-code question with the stipend policy.
        var (prompt, _) = Prompts.Build("What is the dress code at the office?",
            [Source("stipend", "The home office equipment stipend is fifteen hundred dollars per year.")]);

        Assert.Equal(EvalHarness.AbstentionMarker, OfflineExtractiveChatClient.Answer(prompt));
    }

    [Fact]
    public void Answers_when_the_best_sentence_covers_half_of_the_question()
    {
        var (prompt, _) = Prompts.Build("When can I enroll in benefits?",
            [Source("probation", "Benefits enrollment opens on the first day of employment.")]);

        Assert.Equal("Benefits enrollment opens on the first day of employment [Source 1].",
            OfflineExtractiveChatClient.Answer(prompt));
    }

    [Theory]
    [InlineData("", "Empty")]
    [InlineData("  \n", "Empty")]
    [InlineData("I don't know based on the available sources.", "Abstained")]
    [InlineData("\"I don't know based on the available sources\"", "Abstained")]
    [InlineData("Twenty days [Source 1].", "Answered")]
    public void Pipeline_answers_are_classified(string answer, string expected) =>
        Assert.Equal(Enum.Parse<AnswerKind>(expected), EvalHarness.Classify(answer));
}
