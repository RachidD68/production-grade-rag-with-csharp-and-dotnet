using SmartDocs.Core.Documents;

namespace SmartDocs.Evaluation.Runs;

/// <summary>
/// A passage-level relevance label: the section of a document that answers a
/// question (reference; taught with the contextual-retrieval ladder).
/// </summary>
/// <param name="DocumentId">The document.</param>
/// <param name="SectionPath">The section, as <see cref="EvidenceLocator.SectionPath"/> names it.</param>
public sealed record PassageQrel(string DocumentId, string SectionPath);

/// <summary>
/// Retrieval metrics at passage level: a retrieved chunk is relevant when its
/// <see cref="DocumentChunk.DocumentId"/> and its <see cref="EvidenceLocator.SectionPath"/>
/// both match a <see cref="PassageQrel"/>. A chunk without a section path never
/// matches. The credit rules are those of <see cref="RetrievalEvaluator"/>: each
/// relevant passage is credited once, at its first slot, and a case without
/// qrels is counted in <see cref="RetrievalMetrics.UnscoredQueries"/>.
/// </summary>
public static class PassageMetrics
{
    private const char Separator = '\u001F'; // unit separator: cannot appear in an id or a heading path

    /// <summary>Compute Recall@K, Precision@K, MRR and nDCG@K over passage qrels.</summary>
    /// <param name="cases">One (ranked hits, relevant passages) pair per question.</param>
    /// <param name="k">Chunk slots inspected per question (&gt; 0).</param>
    public static RetrievalMetrics Compute(
        IReadOnlyList<(IReadOnlyList<RetrievalResult> Hits, IReadOnlyList<PassageQrel> Relevant)> cases,
        int k)
    {
        ArgumentNullException.ThrowIfNull(cases);
        var samples = new List<(GoldenItem Gold, IReadOnlyList<RetrievalResult> Hits)>(cases.Count);
        foreach (var (hits, relevant) in cases)
        {
            ArgumentNullException.ThrowIfNull(hits);
            ArgumentNullException.ThrowIfNull(relevant);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var qrel in relevant)
            {
                ArgumentNullException.ThrowIfNull(qrel);
                ArgumentException.ThrowIfNullOrWhiteSpace(qrel.DocumentId, nameof(relevant));
                ArgumentException.ThrowIfNullOrWhiteSpace(qrel.SectionPath, nameof(relevant));
                keys.Add(Key(qrel.DocumentId, qrel.SectionPath));
            }
            samples.Add((new GoldenItem("passage", keys), hits));
        }
        return RetrievalEvaluator.Evaluate(samples, k, PassageKey);
    }

    private static string PassageKey(RetrievalResult hit) =>
        hit.Chunk.Locator?.SectionPath is { Length: > 0 } section
            ? Key(hit.Chunk.DocumentId, section)
            : Separator + "no-section" + Separator + hit.Chunk.ChunkId; // matches no qrel key

    private static string Key(string documentId, string sectionPath) => documentId + Separator + sectionPath;
}
