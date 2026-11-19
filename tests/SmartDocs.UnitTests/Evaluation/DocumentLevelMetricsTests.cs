using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>
/// The four document-level checks carried over from Edition2.Labs
/// (<c>Metrics.DocumentNdcg</c>), run against <see cref="RetrievalEvaluator"/>.
/// </summary>
public sealed class DocumentLevelMetricsTests
{
    private static RetrievalResult Hit(string documentId, int chunkIndex = 0)
    {
        var meta = new DocumentMetadata(documentId, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new RetrievalResult(
            new DocumentChunk($"{documentId}#{chunkIndex}", documentId, chunkIndex, "text", 0, 4, meta), 1.0);
    }

    private static GoldenItem Gold(params string[] relevant) =>
        new("q", new HashSet<string>(relevant, StringComparer.Ordinal));

    [Fact]
    public void Duplicate_chunks_of_a_relevant_document_do_not_inflate_ndcg()
    {
        var once = RetrievalEvaluator.Evaluate([(Gold("A", "B"), [Hit("A"), Hit("B")])], k: 3);
        var duplicated = RetrievalEvaluator.Evaluate([(Gold("A", "B"), [Hit("A", 0), Hit("A", 1), Hit("B")])], k: 3);

        Assert.Equal(1.0, once.NdcgAtK, precision: 6);
        Assert.True(duplicated.NdcgAtK < once.NdcgAtK, $"duplicated {duplicated.NdcgAtK} vs once {once.NdcgAtK}");
        Assert.InRange(duplicated.NdcgAtK, 0.0, 1.0);
    }

    [Fact]
    public void A_relevant_document_found_later_scores_lower()
    {
        var first = RetrievalEvaluator.Evaluate([(Gold("A"), [Hit("A"), Hit("X"), Hit("Y")])], k: 3);
        var third = RetrievalEvaluator.Evaluate([(Gold("A"), [Hit("X"), Hit("Y"), Hit("A")])], k: 3);

        Assert.True(third.NdcgAtK < first.NdcgAtK);
        Assert.True(third.Mrr < first.Mrr);
    }

    [Fact]
    public void Empty_retrieval_with_relevant_documents_scores_zero()
    {
        var metrics = RetrievalEvaluator.Evaluate([(Gold("A"), [])], k: 5);

        Assert.Equal(0.0, metrics.NdcgAtK);
        Assert.Equal(0.0, metrics.RecallAtK);
        Assert.Equal(0.0, metrics.Mrr);
        Assert.Equal(1, metrics.QueryCount);
        Assert.Equal(0, metrics.UnscoredQueries);
    }

    [Fact]
    public void A_case_with_no_relevant_documents_is_reported_as_unscored()
    {
        var metrics = RetrievalEvaluator.Evaluate(
            [(Gold("A"), [Hit("A")]), (Gold(), [Hit("A")]), (Gold(), [])], k: 1);

        Assert.Equal(1, metrics.QueryCount);
        Assert.Equal(2, metrics.UnscoredQueries);
        Assert.Equal(1.0, metrics.NdcgAtK, precision: 6); // not averaged in as zero
    }
}
