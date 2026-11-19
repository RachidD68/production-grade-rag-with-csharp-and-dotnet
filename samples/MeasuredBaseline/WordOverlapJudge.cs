using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using SmartDocs.Evaluation;

namespace RagInDotNet.Samples.MeasuredBaseline;

/// <summary>
/// A labelled, deterministic stand-in for an LLM faithfulness judge.
/// <see cref="GenerationEvaluator"/> asks its judge to grade each claim against the
/// context; this stand-in answers by word overlap: SUPPORTED at 60% of the claim's
/// content words found in the context, NOT_SUPPORTED at 20% or less, and
/// PARTIALLY_SUPPORTED in between.
/// </summary>
/// <remarks>
/// Overlap measures coverage, not truth: "thirty days" overlaps "twenty days" on
/// "days". It keeps the sample reproducible with no model and no key; replace it
/// with an <see cref="IChatClient"/> over a real model to grade for real. It
/// follows the rule of the eval runner's offline judge, so the two agree.
/// </remarks>
internal sealed partial class WordOverlapJudge : IChatClient
{
    /// <summary>The name recorded in run identities.</summary>
    public const string Name = "sample-word-overlap";

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "you", "your", "per", "with", "from", "into", "this", "that",
        "how", "what", "when", "where", "who", "which", "can", "does", "get", "has", "have",
        "much", "many", "each", "any", "our", "its", "was", "were", "will", "not",
    };

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var prompt = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        var claimAt = prompt.LastIndexOf("Claim:", StringComparison.Ordinal);
        var head = claimAt < 0 ? prompt : prompt[..claimAt];
        var contextAt = head.IndexOf("Context:", StringComparison.Ordinal);
        var context = contextAt < 0 ? head : head[(contextAt + "Context:".Length)..];
        var claim = claimAt < 0 ? string.Empty : prompt[(claimAt + "Claim:".Length)..];

        var contextWords = ContentWords(context);
        var claimWords = ContentWords(claim);
        var verdict = "PARTIALLY_SUPPORTED";
        if (claimWords.Count > 0)
        {
            var ratio = (double)claimWords.Count(contextWords.Contains) / claimWords.Count;
            verdict = ratio >= 0.6 ? "SUPPORTED" : ratio <= 0.2 ? "NOT_SUPPORTED" : "PARTIALLY_SUPPORTED";
        }
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, verdict)));
    }

    private static HashSet<string> ContentWords(string text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in WordRegex().Matches(CitationRegex().Replace(text, " ").ToLowerInvariant()))
        {
            if (m.Value.Length > 2 && !StopWords.Contains(m.Value))
            {
                words.Add(m.Value);
            }
        }
        return words;
    }

    [GeneratedRegex(@"[a-z0-9]+(?:-[a-z0-9]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"\[Source (\d{1,4})\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationRegex();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The word-overlap judge grades whole verdicts only.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
        // Pure computation: nothing to release.
    }
}
