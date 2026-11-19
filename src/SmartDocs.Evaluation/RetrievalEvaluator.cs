using SmartDocs.Core.Documents;

namespace SmartDocs.Evaluation;

/// <summary>One labeled QA pair from the golden eval set.</summary>
/// <param name="Query">The question as a user would ask it.</param>
/// <param name="ExpectedDocumentIds">
/// The ids of the documents that answer <paramref name="Query"/>. Compared with
/// the relevance key of each retrieved hit — by default
/// <see cref="DocumentChunk.DocumentId"/> (see <see cref="RetrievalEvaluator"/>).
/// </param>
/// <param name="ReferenceAnswer">An optional hand-written reference answer.</param>
public sealed record GoldenItem(
    string Query,
    IReadOnlySet<string> ExpectedDocumentIds,
    string? ReferenceAnswer = null);

/// <summary>Aggregated retrieval metrics for a single eval run.</summary>
/// <param name="RecallAtK">Mean share of a query's relevant documents found in the top K slots.</param>
/// <param name="PrecisionAtK">Mean number of distinct relevant documents in the top K slots, divided by K.</param>
/// <param name="Mrr">Mean reciprocal rank (1-based chunk slot) of the first relevant document.</param>
/// <param name="NdcgAtK">Mean binary-relevance nDCG@K, each relevant document credited once; always in [0, 1].</param>
/// <param name="K">The number of retrieved chunk slots inspected per query.</param>
/// <param name="QueryCount">
/// Number of queries the averages are taken over — the queries that have at
/// least one relevant document.
/// </param>
/// <param name="UnscoredQueries">
/// Number of queries reported separately and left out of the averages because
/// their gold set is empty (no relevant document exists, so recall and nDCG are
/// undefined for them). Averaging them in as zero would understate every metric.
/// </param>
public sealed record RetrievalMetrics(
    double RecallAtK,
    double PrecisionAtK,
    double Mrr,
    double NdcgAtK,
    int K,
    int QueryCount,
    int UnscoredQueries = 0);

/// <summary>
/// Computes retrieval metrics — Recall@K, Precision@K, MRR and nDCG@K — over a
/// list of (query, expected document ids, retriever results) triples. Used by
/// <c>tools/eval-runner</c> and the chapter samples.
/// </summary>
/// <remarks>
/// <para>
/// <b>Evaluation unit.</b> <c>K</c> counts retrieved <em>chunk slots</em>
/// (the first K hits, in rank order). Relevance is judged on a
/// <em>relevance key</em> — the document id by default — and every metric uses
/// the same rule: a relevant key is credited once, at the slot where it first
/// appears. A second chunk of an already-credited document neither adds gain to
/// nDCG nor counts again in precision; it simply occupies a slot. With that
/// rule DCG can never exceed the ideal DCG, so nDCG stays in [0, 1] without
/// clamping.
/// </para>
/// <para>
/// <b>Unscored queries.</b> A query whose gold set is empty has no defined
/// recall or nDCG. It is excluded from every average and reported separately
/// in <see cref="RetrievalMetrics.UnscoredQueries"/> instead of being
/// averaged in as zero.
/// </para>
/// <para>
/// <b>Other units.</b> To evaluate at passage level, pass a
/// <c>relevanceKey</c> of <c>hit =&gt; hit.Chunk.ChunkId</c> and put chunk ids
/// in <see cref="GoldenItem.ExpectedDocumentIds"/>; the gold labels and the key
/// must name the same unit.
/// </para>
/// </remarks>
public static class RetrievalEvaluator
{
    /// <summary>The default relevance key: the hit's <see cref="DocumentChunk.DocumentId"/>.</summary>
    public static readonly Func<RetrievalResult, string> DocumentKey = static hit => hit.Chunk.DocumentId;

    /// <summary>Evaluate a run at document level (the default unit).</summary>
    /// <param name="samples">One (gold item, ranked hits) pair per query.</param>
    /// <param name="k">Number of chunk slots to inspect per query (&gt; 0).</param>
    public static RetrievalMetrics Evaluate(
        IReadOnlyList<(GoldenItem Gold, IReadOnlyList<RetrievalResult> Hits)> samples,
        int k) => Evaluate(samples, k, DocumentKey);

    /// <summary>Evaluate a run with an explicit relevance key.</summary>
    /// <param name="samples">One (gold item, ranked hits) pair per query.</param>
    /// <param name="k">Number of chunk slots to inspect per query (&gt; 0).</param>
    /// <param name="relevanceKey">
    /// Maps a hit to the id space of <see cref="GoldenItem.ExpectedDocumentIds"/>.
    /// </param>
    public static RetrievalMetrics Evaluate(
        IReadOnlyList<(GoldenItem Gold, IReadOnlyList<RetrievalResult> Hits)> samples,
        int k,
        Func<RetrievalResult, string> relevanceKey)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(relevanceKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);

        double recall = 0, precision = 0, mrr = 0, ndcg = 0;
        int scored = 0, excluded = 0;
        foreach (var (gold, hits) in samples)
        {
            ArgumentNullException.ThrowIfNull(gold);
            ArgumentNullException.ThrowIfNull(hits);
            var relevant = gold.ExpectedDocumentIds;
            if (relevant.Count == 0)
            {
                excluded++;
                continue;
            }
            scored++;

            // Walk the top-K slots once; credit each relevant key at its first slot.
            var credited = new HashSet<string>(StringComparer.Ordinal);
            double dcg = 0;
            int firstRelevantRank = 0;
            int slots = Math.Min(k, hits.Count);
            for (int i = 0; i < slots; i++)
            {
                var key = relevanceKey(hits[i]);
                if (!relevant.Contains(key) || !credited.Add(key))
                {
                    continue;
                }
                dcg += 1.0 / Math.Log2(i + 2);
                if (firstRelevantRank == 0)
                {
                    firstRelevantRank = i + 1;
                }
            }

            double idcg = 0;
            for (int i = 0; i < Math.Min(k, relevant.Count); i++)
            {
                idcg += 1.0 / Math.Log2(i + 2);
            }

            recall += (double)credited.Count / relevant.Count;
            precision += (double)credited.Count / k;
            mrr += firstRelevantRank == 0 ? 0 : 1.0 / firstRelevantRank;
            ndcg += dcg / idcg;
        }

        if (scored == 0)
        {
            return new RetrievalMetrics(0, 0, 0, 0, k, 0, excluded);
        }

        return new RetrievalMetrics(
            RecallAtK: recall / scored,
            PrecisionAtK: precision / scored,
            Mrr: mrr / scored,
            NdcgAtK: ndcg / scored,
            K: k,
            QueryCount: scored,
            UnscoredQueries: excluded);
    }
}
