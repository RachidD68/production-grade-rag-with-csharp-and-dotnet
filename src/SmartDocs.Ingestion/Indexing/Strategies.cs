using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;

namespace SmartDocs.Ingestion.Indexing;

/// <summary>
/// Embed the chunk itself; the baseline strategy. The row is the chunk, so it
/// keeps the chunk's own <see cref="DocumentChunk.ChunkId"/>.
/// </summary>
public sealed class ChunkIndexingStrategy : IIndexingStrategy
{
    public string Strategy => "chunk";

    public async IAsyncEnumerable<IndexedItem> IndexAsync(
        DocumentChunk chunk,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        await Task.Yield();
        yield return new IndexedItem(chunk.Text, chunk);
    }
}

/// <summary>
/// Embed the first sentence of the chunk (the "proposition"); retrieve the
/// full chunk. Cheap and surprisingly effective on dense paragraph corpora.
/// The row is keyed <c>{ChunkId}::sub-chunk:0</c> (see
/// <see cref="IndexedRepresentation"/>) so it can share a collection with the
/// chunk's own row.
/// </summary>
public sealed partial class SubChunkIndexingStrategy : IIndexingStrategy
{
    public string Strategy => "sub-chunk";

    [GeneratedRegex(@"(?<=[\.\!\?])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceSplit();

    public async IAsyncEnumerable<IndexedItem> IndexAsync(
        DocumentChunk chunk,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        await Task.Yield();
        var first = SentenceSplit().Split(chunk.Text, count: 2)[0].Trim();
        if (string.IsNullOrEmpty(first))
        {
            yield break;
        }
        yield return new IndexedItem(first, IndexedRepresentation.For(chunk, Strategy, 0));
    }
}

/// <summary>
/// Generate <c>QuestionsPerChunk</c> hypothetical questions per chunk via
/// an <see cref="IChatClient"/>; embed each question; retrieve the parent
/// chunk. Pays an extra LLM call per chunk at index time and produces the
/// strongest top-1 retrieval on FAQ-style corpora. Each question is its own
/// row, keyed <c>{ChunkId}::query:{n}</c> (see <see cref="IndexedRepresentation"/>),
/// so the N rows coexist in the store instead of overwriting each other;
/// search through a <see cref="ParentResolvingVectorStore"/> to get each
/// parent chunk back once.
/// </summary>
public sealed class QueryIndexingStrategy : IIndexingStrategy
{
    private readonly IChatClient _chat;

    /// <summary>
    /// Questions requested per chunk, and the hard upper bound on the rows
    /// written per chunk: extra or duplicate lines in the model's answer are
    /// dropped.
    /// </summary>
    public int QuestionsPerChunk { get; }

    public QueryIndexingStrategy(IChatClient chat, int questionsPerChunk = 3)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(questionsPerChunk);
        _chat = chat;
        QuestionsPerChunk = questionsPerChunk;
    }

    public string Strategy => "query";

    public async IAsyncEnumerable<IndexedItem> IndexAsync(
        DocumentChunk chunk,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        var prompt =
            $"Generate {QuestionsPerChunk} concise, distinct questions whose answers would be found " +
            $"in the following passage. Output one question per line, no numbering, no preamble.\n\n" +
            $"Passage:\n{chunk.Text}";
        var response = await _chat.GetResponseAsync(prompt, cancellationToken: cancellationToken).ConfigureAwait(false);
        var text = response.Text ?? string.Empty;
        // The model does not always obey "one question per line, no preamble":
        // it may add an intro line, repeat a question or write more than were
        // asked for. Duplicates (case-insensitive) are skipped without using an
        // ordinal, and the fan-out stops at QuestionsPerChunk, so ordinals are
        // always 0..QuestionsPerChunk-1 and
        // IndexedRepresentation.CandidateIdsFor(chunkId, "query", QuestionsPerChunk)
        // names every row this strategy can have written for the chunk.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordinal = 0;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ordinal >= QuestionsPerChunk)
            {
                yield break;
            }
            if (!seen.Add(line))
            {
                continue;
            }
            yield return new IndexedItem(line, IndexedRepresentation.For(chunk, Strategy, ordinal++));
        }
    }
}

/// <summary>
/// Embed an LLM-generated summary; retrieve the original chunk. The row is
/// keyed <c>{ChunkId}::summary:0</c> (see <see cref="IndexedRepresentation"/>).
/// </summary>
public sealed class SummaryIndexingStrategy : IIndexingStrategy
{
    private readonly IChatClient _chat;

    public SummaryIndexingStrategy(IChatClient chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        _chat = chat;
    }

    public string Strategy => "summary";

    public async IAsyncEnumerable<IndexedItem> IndexAsync(
        DocumentChunk chunk,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        var prompt = $"Summarize the following passage in one or two sentences.\n\nPassage:\n{chunk.Text}";
        var response = await _chat.GetResponseAsync(prompt, cancellationToken: cancellationToken).ConfigureAwait(false);
        var summary = (response.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(summary))
        {
            yield break;
        }
        yield return new IndexedItem(summary, IndexedRepresentation.For(chunk, Strategy, 0));
    }
}
