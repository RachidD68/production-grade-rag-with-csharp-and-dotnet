using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>
/// Pins the evaluation unit of <see cref="RetrievalEvaluator"/>: K counts chunk
/// slots, relevance is judged per document, and each relevant document is
/// credited once, at its first occurrence, by every metric.
/// </summary>
public sealed class RetrievalEvaluatorTests
{
    private static RetrievalResult Hit(string documentId, int chunkIndex = 0)
    {
        var meta = new DocumentMetadata(documentId, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        var chunk = new DocumentChunk(
            $"{documentId}#{chunkIndex}", documentId, chunkIndex, "text", 0, 4, meta);
        return new RetrievalResult(chunk, 1.0);
    }

    private static GoldenItem Gold(params string[] relevant) =>
        new("q", new HashSet<string>(relevant, StringComparer.Ordinal));

    [Fact]
    public void Two_chunks_of_the_only_relevant_document_score_ndcg_one_not_1_63()
    {
        // The counterexample from the defect register: chunk-level DCG over a
        // document-level ideal gave 1 + 1/log2(3) = 1.6309.
        var metrics = RetrievalEvaluator.Evaluate([(Gold("A"), [Hit("A", 0), Hit("A", 1)])], k: 2);

        Assert.Equal(1.0, metrics.NdcgAtK, precision: 6);
        Assert.Equal(1.0, metrics.RecallAtK, precision: 6);
        Assert.Equal(0.5, metrics.PrecisionAtK, precision: 6); // one distinct relevant document in two slots
        Assert.Equal(1.0, metrics.Mrr, precision: 6);
    }

    [Fact]
    public void Duplicate_chunks_of_one_relevant_document_do_not_outrank_a_perfect_ranking()
    {
        // Relevant {A, B}; A three times (B never retrieved) used to score 1.3066,
        // above the perfect ranking's 1.0.
        var duplicated = RetrievalEvaluator.Evaluate(
            [(Gold("A", "B"), [Hit("A", 0), Hit("A", 1), Hit("A", 2)])], k: 3);
        var perfect = RetrievalEvaluator.Evaluate(
            [(Gold("A", "B"), [Hit("A"), Hit("B"), Hit("X")])], k: 3);

        Assert.Equal(1.0 / (1 + 1 / Math.Log2(3)), duplicated.NdcgAtK, precision: 4); // 0.6131
        Assert.Equal(0.5, duplicated.RecallAtK, precision: 6);
        Assert.Equal(1.0, perfect.NdcgAtK, precision: 6);
        Assert.True(duplicated.NdcgAtK < perfect.NdcgAtK);
    }

    [Fact]
    public void A_repeated_relevant_document_later_in_the_list_earns_no_extra_gain()
    {
        // Relevant {A, B}; A#0, X, A#1 — only the first A counts.
        var metrics = RetrievalEvaluator.Evaluate(
            [(Gold("A", "B"), [Hit("A", 0), Hit("X"), Hit("A", 1)])], k: 3);

        Assert.Equal(1.0 / (1 + 1 / Math.Log2(3)), metrics.NdcgAtK, precision: 4); // 0.6131
        Assert.Equal(1.0 / 3, metrics.PrecisionAtK, precision: 6);
    }

    [Fact]
    public void Relevant_documents_found_later_in_the_ranking_score_below_one()
    {
        // Relevant {A, B} at slots 2 and 3: DCG = 1/log2(3) + 1/log2(4), IDCG = 1 + 1/log2(3).
        var metrics = RetrievalEvaluator.Evaluate(
            [(Gold("A", "B"), [Hit("X"), Hit("A"), Hit("B")])], k: 3);

        var expected = (1 / Math.Log2(3) + 1 / Math.Log2(4)) / (1 + 1 / Math.Log2(3)); // 0.6934
        Assert.Equal(expected, metrics.NdcgAtK, precision: 6);
        Assert.Equal(0.5, metrics.Mrr, precision: 6);
        Assert.Equal(1.0, metrics.RecallAtK, precision: 6);
        Assert.Equal(2.0 / 3, metrics.PrecisionAtK, precision: 6);
    }

    [Fact]
    public void Hits_beyond_K_are_ignored()
    {
        var metrics = RetrievalEvaluator.Evaluate(
            [(Gold("A"), [Hit("X"), Hit("Y"), Hit("A")])], k: 2);

        Assert.Equal(0.0, metrics.RecallAtK);
        Assert.Equal(0.0, metrics.Mrr);
        Assert.Equal(0.0, metrics.NdcgAtK);
    }

    [Fact]
    public void Empty_retrieval_scores_zero_on_every_metric()
    {
        var metrics = RetrievalEvaluator.Evaluate([(Gold("A"), Array.Empty<RetrievalResult>())], k: 5);

        Assert.Equal(0.0, metrics.RecallAtK);
        Assert.Equal(0.0, metrics.PrecisionAtK);
        Assert.Equal(0.0, metrics.Mrr);
        Assert.Equal(0.0, metrics.NdcgAtK);
        Assert.Equal(1, metrics.QueryCount);
    }

    [Fact]
    public void K_smaller_than_the_relevant_set_uses_an_ideal_of_K_documents()
    {
        // Relevant {A, B, C}, K = 2, both slots relevant: a perfect top-2.
        var metrics = RetrievalEvaluator.Evaluate(
            [(Gold("A", "B", "C"), [Hit("A"), Hit("B"), Hit("C")])], k: 2);

        Assert.Equal(1.0, metrics.NdcgAtK, precision: 6);
        Assert.Equal(1.0, metrics.PrecisionAtK, precision: 6);
        Assert.Equal(2.0 / 3, metrics.RecallAtK, precision: 6);
    }

    [Fact]
    public void Queries_without_relevant_documents_are_excluded_from_the_averages()
    {
        var perfect = (Gold("A"), (IReadOnlyList<RetrievalResult>)[Hit("A")]);
        var unlabeled = (Gold(), (IReadOnlyList<RetrievalResult>)[Hit("A")]);

        var metrics = RetrievalEvaluator.Evaluate([perfect, unlabeled], k: 1);

        // Averaging the unlabeled query in as zero would report 0.5 on every metric.
        Assert.Equal(1.0, metrics.RecallAtK, precision: 6);
        Assert.Equal(1.0, metrics.PrecisionAtK, precision: 6);
        Assert.Equal(1.0, metrics.Mrr, precision: 6);
        Assert.Equal(1.0, metrics.NdcgAtK, precision: 6);
        Assert.Equal(1, metrics.QueryCount);
        Assert.Equal(1, metrics.ExcludedQueryCount);
    }

    [Fact]
    public void A_run_with_only_unlabeled_queries_reports_zero_scored_queries()
    {
        var metrics = RetrievalEvaluator.Evaluate([(Gold(), [Hit("A")])], k: 3);

        Assert.Equal(0, metrics.QueryCount);
        Assert.Equal(1, metrics.ExcludedQueryCount);
        Assert.Equal(0.0, metrics.NdcgAtK);
    }

    [Fact]
    public void Passage_level_evaluation_uses_the_chunk_id_as_the_relevance_key()
    {
        // Gold labels name chunk A#1; the key selector must use the same unit.
        var gold = new GoldenItem("q", new HashSet<string>(["A#1"], StringComparer.Ordinal));
        var metrics = RetrievalEvaluator.Evaluate(
            [(gold, [Hit("A", 0), Hit("A", 1)])], k: 2, hit => hit.Chunk.ChunkId);

        Assert.Equal(0.5, metrics.Mrr, precision: 6);
        Assert.Equal(1 / Math.Log2(3), metrics.NdcgAtK, precision: 6);
    }

    [Fact]
    public void Every_metric_stays_in_the_unit_interval_over_random_rankings()
    {
        var rng = new Random(20_261_105);
        string[] docs = ["A", "B", "C", "D", "E", "F"];
        for (int trial = 0; trial < 2_000; trial++)
        {
            var relevant = docs.Where(_ => rng.NextDouble() < 0.4).ToArray();
            if (relevant.Length == 0)
            {
                relevant = [docs[rng.Next(docs.Length)]];
            }
            var hits = Enumerable.Range(0, rng.Next(0, 12))
                .Select(_ => Hit(docs[rng.Next(docs.Length)], rng.Next(0, 4)))
                .ToArray();
            var k = rng.Next(1, 10);

            var m = RetrievalEvaluator.Evaluate([(Gold(relevant), hits)], k);

            Assert.InRange(m.NdcgAtK, 0.0, 1.0 + 1e-12);
            Assert.InRange(m.RecallAtK, 0.0, 1.0 + 1e-12);
            Assert.InRange(m.PrecisionAtK, 0.0, 1.0 + 1e-12);
            Assert.InRange(m.Mrr, 0.0, 1.0 + 1e-12);
        }
    }
}
