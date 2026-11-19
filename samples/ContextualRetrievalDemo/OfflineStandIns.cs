using System.Text.RegularExpressions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking;

namespace RagInDotNet.Samples.ContextualRetrievalDemo;

/// <summary>
/// The offline contextualizer of rung 2: prepends the document title and the
/// chunk's section path (<c>Contoso Parking Policy &gt; Limits</c>) to every chunk.
/// </summary>
/// <remarks>
/// This is an <b>offline proxy for an LLM-written context</b>, not Anthropic's
/// method: <c>ContextualChunker</c> asks a model for one or two sentences that
/// situate the chunk, while this proxy writes only what the document already
/// says about itself. Like <c>ContextualChunker</c>, it keeps the chunk id,
/// offsets and locator, so citations still point at the original slice.
/// </remarks>
internal sealed class DocumentHeaderContextualizer(IChunker inner) : IChunker
{
    private readonly IChunker _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public string Strategy => $"document-header({_inner.Strategy})";

    public async IAsyncEnumerable<DocumentChunk> ChunkAsync(
        Document document,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        await foreach (var raw in _inner.ChunkAsync(document, cancellationToken).ConfigureAwait(false))
        {
            var header = raw.Locator?.SectionPath is { Length: > 0 } section
                ? $"{document.Metadata.Title} > {section}"
                : document.Metadata.Title;
            yield return raw with { Text = $"{header}\n\n{raw.Text}" };
        }
    }
}

/// <summary>
/// The offline reranker model of rung 4: a <b>lexical stand-in for a
/// cross-encoder</b>. It scores a passage by the share of the question's content
/// words it contains. It reads the query and the passage together, as a
/// cross-encoder does, but it understands nothing; a real cross-encoder
/// (<c>OnnxCrossEncoderReranker</c> with an ONNX model) or <c>LlmRerank</c>
/// replaces it.
/// </summary>
internal sealed partial class LexicalCrossEncoderModel : ICrossEncoderModel
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "any", "are", "at", "be", "by", "can", "do", "does", "for", "from", "get", "has", "have",
        "how", "i", "if", "in", "is", "it", "its", "long", "many", "may", "me", "much", "must", "my", "of", "on",
        "or", "our", "that", "the", "their", "there", "this", "to", "what", "when", "where", "which", "who", "with",
        "after", "before", "contoso",
    };

    public string ModelId => "lexical-overlap";

    public IReadOnlyList<float> Score(string query, IReadOnlyList<string> documents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(documents);
        var terms = Terms(query);
        var scores = new float[documents.Count];
        if (terms.Count == 0)
        {
            return scores;
        }
        for (int i = 0; i < documents.Count; i++)
        {
            var passage = Terms(documents[i]);
            scores[i] = (float)terms.Count(passage.Contains) / terms.Count;
        }
        return scores;
    }

    private static HashSet<string> Terms(string text)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in WordRegex().Matches(text.ToLowerInvariant()))
        {
            var word = m.Value;
            if (StopWords.Contains(word))
            {
                continue;
            }
            // A crude plural fold, so "permits" meets "permit".
            terms.Add(word.Length > 3 && word.EndsWith('s') ? word[..^1] : word);
        }
        return terms;
    }

    [GeneratedRegex(@"[a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();
}
