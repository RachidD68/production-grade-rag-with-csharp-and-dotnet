using System.Text.RegularExpressions;
using SmartDocs.Core.Documents;

namespace SmartDocs.Generation.Citations;

/// <summary>The grounded answer plus its extracted citations.</summary>
public sealed record GroundedAnswer(
    string Answer,
    IReadOnlyList<Citation> Citations,
    double FaithfulnessScore);

/// <summary>
/// Extracts <c>[Source N]</c> markers from a generated answer and maps each
/// back to the corresponding chunk in the supplied source list — the sources
/// that were actually placed in the prompt, in prompt order, so <c>N</c> is the
/// 1-based position in that list. Extraction only <em>parses</em>: every
/// in-range marker comes back <see cref="CitationStatus.Unverified"/> with its
/// evidence pin (chunk text SHA-256, offsets, provenance signature, and the
/// tenant, document version and generation stamps of the row), and an
/// out-of-range marker comes back <see cref="CitationStatus.InvalidMarker"/>.
/// Support is decided afterwards by <see cref="VerifyAsync"/> with an
/// <see cref="ICitationVerifier"/>. Pairs with
/// <c>SmartDocs.Evaluation.GenerationEvaluator</c> for the faithfulness score.
/// </summary>
public sealed partial class CitationPipeline
{
    [GeneratedRegex(@"\[Source (\d+)\]")]
    private static partial Regex CitationMarker();

    [GeneratedRegex(@"\s*\[Source \d+\]")]
    private static partial Regex MarkerWithLeadingSpace();

    /// <summary>
    /// Parse every <c>[Source N]</c> marker in <paramref name="answer"/>, in
    /// order. In-range markers resolve to <paramref name="sources"/>[N-1] and are
    /// pinned to that chunk's text hash and offsets; out-of-range markers are
    /// returned as <see cref="CitationStatus.InvalidMarker"/> with empty ids, never
    /// dropped. No citation is marked <see cref="CitationStatus.Supported"/> here.
    /// </summary>
    /// <param name="answer">The generated answer text.</param>
    /// <param name="sources">The sources in the prompt, in the order they were numbered.</param>
    public static IReadOnlyList<Citation> ExtractCitations(
        string answer,
        IReadOnlyList<RetrievalResult> sources)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(sources);

        var citations = new List<Citation>();
        foreach (Match m in CitationMarker().Matches(answer))
        {
            var claim = ExtractClaim(answer, m.Index);
            if (!int.TryParse(m.Groups[1].Value,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var idx)
                || idx < 1 || idx > sources.Count)
            {
                citations.Add(new Citation(
                    ClaimText: claim,
                    SourceIndex: idx,
                    ChunkId: string.Empty,
                    DocumentId: string.Empty,
                    Title: string.Empty,
                    Status: CitationStatus.InvalidMarker));
                continue;
            }

            var chunk = sources[idx - 1].Chunk;
            citations.Add(new Citation(
                ClaimText: claim,
                SourceIndex: idx,
                ChunkId: chunk.ChunkId,
                DocumentId: chunk.DocumentId,
                Title: chunk.Metadata.Title,
                Status: CitationStatus.Unverified,
                ContentSha256: CitationEvidence.Sha256(chunk.Text),
                StartCharOffset: chunk.StartCharOffset,
                EndCharOffset: chunk.EndCharOffset,
                DocumentVersion: chunk.Metadata.DocumentVersion,
                ProvenanceSignature: chunk.Provenance)
            {
                TenantId = chunk.Metadata.TenantId,
                IndexGeneration = chunk.Metadata.IndexGeneration,
            });
        }
        return citations;
    }

    /// <summary>
    /// Run <paramref name="verifier"/> over each <see cref="CitationStatus.Unverified"/>
    /// citation and return the list with the verifier's verdict applied. Only
    /// the verifier can produce <see cref="CitationStatus.Supported"/>. A
    /// citation whose pinned hash no longer matches the source it is checked
    /// against is not verified (it stays as it is); invalid markers are passed
    /// through untouched.
    /// </summary>
    public static async Task<IReadOnlyList<Citation>> VerifyAsync(
        IReadOnlyList<Citation> citations,
        IReadOnlyList<RetrievalResult> sources,
        ICitationVerifier verifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(citations);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(verifier);

        var result = new List<Citation>(citations.Count);
        foreach (var citation in citations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (citation.Status != CitationStatus.Unverified
                || citation.SourceIndex < 1 || citation.SourceIndex > sources.Count)
            {
                result.Add(citation);
                continue;
            }

            var source = sources[citation.SourceIndex - 1];
            if (CitationEvidence.Check(citation, source.Chunk) != CitationStatus.Unverified)
            {
                // The pin does not match the source we were handed: do not judge
                // support against text the answer never saw.
                result.Add(citation);
                continue;
            }

            var verdict = await verifier.VerifyAsync(citation.ClaimText, source, cancellationToken).ConfigureAwait(false);
            result.Add(verdict is CitationStatus.Supported or CitationStatus.Unsupported
                ? citation with { Status = verdict }
                : citation);
        }
        return result;
    }

    /// <summary>
    /// The sentence a marker annotates, markers stripped. A sentence ends at a
    /// newline or at <c>.</c>, <c>!</c> or <c>?</c> followed by whitespace or the
    /// end of the text (so <c>2.5%</c> is not split). A marker that stands
    /// alone after the full stop (<c>"... per year. [Source 1]"</c>) annotates
    /// the preceding sentence.
    /// </summary>
    private static string ExtractClaim(string text, int markerIndex)
    {
        var start = SentenceStart(text, markerIndex);
        var claim = Clean(text[start..SentenceEnd(text, markerIndex)]);
        while (claim.Length == 0 && start > 0)
        {
            var prevEnd = start;
            start = SentenceStart(text, start - 1);
            claim = Clean(text[start..prevEnd]);
        }
        return claim;
    }

    private static bool IsBoundary(string text, int i) =>
        text[i] == '\n'
        || (text[i] is '.' or '!' or '?' && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1])));

    // Index of the first char of the sentence containing position i.
    private static int SentenceStart(string text, int i)
    {
        var start = i;
        while (start > 0 && !IsBoundary(text, start - 1))
        {
            start--;
        }
        return start;
    }

    // Exclusive end (terminal punctuation included) of the sentence containing position i.
    private static int SentenceEnd(string text, int i)
    {
        var end = i;
        while (end < text.Length && !IsBoundary(text, end))
        {
            end++;
        }
        return end < text.Length && text[end] != '\n' ? end + 1 : end;
    }

    private static string Clean(string sentence) => MarkerWithLeadingSpace().Replace(sentence, string.Empty).Trim();
}
