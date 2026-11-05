using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;

namespace SmartDocs.UnitTests.Evaluation;

public sealed class EvaluationTests
{
    private static DocumentChunk Chunk(string id, string text = "x")
    {
        var meta = new DocumentMetadata(id, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta);
    }

    [Fact]
    public void RetrievalEvaluator_computes_recall_precision_mrr_ndcg()
    {
        var gold = new GoldenItem("vacation?", new HashSet<string>(["a", "b"]));
        var hits = new[]
        {
            new RetrievalResult(Chunk("a"), 0.9),
            new RetrievalResult(Chunk("c"), 0.8),
            new RetrievalResult(Chunk("b"), 0.7),
        };
        var metrics = RetrievalEvaluator.Evaluate([(gold, hits)], k: 3);

        Assert.Equal(1.0, metrics.RecallAtK, precision: 4);
        Assert.Equal(2.0 / 3, metrics.PrecisionAtK, precision: 4);
        Assert.Equal(1.0, metrics.Mrr, precision: 4);
        // DCG = 1 + 1/log2(4) = 1.5 over IDCG = 1 + 1/log2(3).
        Assert.Equal(1.5 / (1 + 1 / Math.Log2(3)), metrics.NdcgAtK, precision: 4);
    }

    [Fact]
    public async Task GenerationEvaluator_aggregates_per_sentence_verdicts()
    {
        var judge = new StubChatClient(p =>
        {
            // Inspect only the substring after the "Claim:" marker so the source-context
            // mention of "vacation" doesn't leak into the verdict.
            var idx = p.IndexOf("Claim:", StringComparison.Ordinal);
            var claim = idx < 0 ? p : p[idx..];
            if (claim.Contains("Vacation", StringComparison.OrdinalIgnoreCase))
            {
                return "SUPPORTED";
            }
            if (claim.Contains("Bonus", StringComparison.OrdinalIgnoreCase))
            {
                return "NOT_SUPPORTED";
            }
            return "PARTIALLY_SUPPORTED";
        });
        var evaluator = new GenerationEvaluator(judge);

        var sources = new[]
        {
            new RetrievalResult(Chunk("a", "20 paid vacation days per fiscal year"), 0.9),
        };
        var assessment = await evaluator.AssessAsync(
            "vacation?",
            "Vacation days are paid here. Bonus is unsupported. Other things happen too.",
            sources);

        Assert.Equal(1, assessment.SupportedClaims);
        Assert.Equal(1, assessment.NotSupportedClaims);
        Assert.Equal(1, assessment.PartiallySupportedClaims);
        // (1 SUPPORTED + 0.5 * 1 PARTIAL) / 3 = 0.5
        Assert.Equal(0.5, assessment.FaithfulnessScore, precision: 3);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t")]
    public async Task GenerationEvaluator_scores_an_empty_answer_as_unanswered_not_faithful(string answer)
    {
        var judgeCalls = 0;
        var judge = new StubChatClient(_ =>
        {
            judgeCalls++;
            return "SUPPORTED";
        });
        var evaluator = new GenerationEvaluator(judge);
        var sources = new[] { new RetrievalResult(Chunk("a", "20 paid vacation days"), 0.9) };

        var assessment = await evaluator.AssessAsync("vacation?", answer, sources);

        // An outage that returns empty strings must lower the score, never raise it.
        Assert.Equal(0.0, assessment.FaithfulnessScore);
        Assert.False(assessment.IsAnswered);
        Assert.Equal(0, judgeCalls);
    }

    [Fact]
    public async Task GenerationEvaluator_grades_a_short_answer_as_one_claim()
    {
        var judge = new StubChatClient(_ => "NOT_SUPPORTED");
        var evaluator = new GenerationEvaluator(judge);

        var assessment = await evaluator.AssessAsync("vacation?", "Yes.", []);

        Assert.True(assessment.IsAnswered);
        Assert.Equal(1, assessment.NotSupportedClaims);
        Assert.Equal(0.0, assessment.FaithfulnessScore);
    }

    [Fact]
    public void GenerationEvaluator_answer_rate_counts_answered_assessments()
    {
        FaithfulnessAssessment[] assessments =
        [
            new("q1", "An answer.", 1, 0, 0, 1.0),
            new("q2", "", 0, 0, 0, 0.0) { IsAnswered = false },
            new("q3", "Another answer.", 0, 1, 0, 0.5),
            new("q4", " ", 0, 0, 0, 0.0) { IsAnswered = false },
        ];

        Assert.Equal(0.5, GenerationEvaluator.AnswerRate(assessments), precision: 6);
        Assert.Equal(0.0, GenerationEvaluator.AnswerRate([]));
    }
}
