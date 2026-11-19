using SmartDocs.Core.Documents;
using SmartDocs.Evaluation.Runs;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>
/// Passage-level relevance: a chunk counts only when its document id and its
/// <see cref="EvidenceLocator.SectionPath"/> both match a qrel.
/// </summary>
public sealed class PassageMetricsTests
{
    private static RetrievalResult Hit(string documentId, string? sectionPath, int chunkIndex = 0)
    {
        var meta = new DocumentMetadata(documentId, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        var chunk = new DocumentChunk($"{documentId}#{chunkIndex}", documentId, chunkIndex, "text", 0, 4, meta)
        {
            Locator = sectionPath is null ? null : new EvidenceLocator(0, 4, SectionPath: sectionPath),
        };
        return new RetrievalResult(chunk, 1.0);
    }

    [Fact]
    public void A_chunk_from_the_relevant_section_counts()
    {
        var metrics = PassageMetrics.Compute(
            [([Hit("it-travel", "Travel/Approval")], [new PassageQrel("it-travel", "Travel/Approval")])], k: 5);

        Assert.Equal(1.0, metrics.RecallAtK, precision: 6);
        Assert.Equal(1.0, metrics.NdcgAtK, precision: 6);
        Assert.Equal(1.0, metrics.Mrr, precision: 6);
    }

    [Fact]
    public void A_chunk_from_the_same_document_but_another_section_does_not_count()
    {
        var metrics = PassageMetrics.Compute(
            [([Hit("it-travel", "Travel/Exceptions"), Hit("hr-leave", "Leave/Approval")],
              [new PassageQrel("it-travel", "Travel/Approval")])], k: 5);

        Assert.Equal(0.0, metrics.RecallAtK);
        Assert.Equal(0.0, metrics.NdcgAtK);
    }

    [Fact]
    public void The_same_section_name_in_another_document_does_not_count()
    {
        var metrics = PassageMetrics.Compute(
            [([Hit("hr-leave", "Approval")], [new PassageQrel("it-travel", "Approval")])], k: 5);

        Assert.Equal(0.0, metrics.RecallAtK);
    }

    [Fact]
    public void A_chunk_without_a_section_path_never_counts()
    {
        var metrics = PassageMetrics.Compute(
            [([Hit("it-travel", null)], [new PassageQrel("it-travel", "Travel/Approval")])], k: 5);

        Assert.Equal(0.0, metrics.RecallAtK);
    }

    [Fact]
    public void Two_chunks_of_one_relevant_section_are_credited_once()
    {
        var metrics = PassageMetrics.Compute(
            [([Hit("it-travel", "Travel/Approval", 0), Hit("it-travel", "Travel/Approval", 1)],
              [new PassageQrel("it-travel", "Travel/Approval"), new PassageQrel("it-travel", "Travel/Limits")])], k: 2);

        Assert.Equal(0.5, metrics.RecallAtK, precision: 6);
        Assert.InRange(metrics.NdcgAtK, 0.0, 1.0);
    }

    [Fact]
    public void A_case_without_qrels_is_reported_as_unscored()
    {
        var metrics = PassageMetrics.Compute(
            [([Hit("it-travel", "Travel/Approval")], [new PassageQrel("it-travel", "Travel/Approval")]),
             ([Hit("it-travel", "Travel/Approval")], [])], k: 5);

        Assert.Equal(1, metrics.QueryCount);
        Assert.Equal(1, metrics.UnscoredQueries);
    }
}
