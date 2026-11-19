using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using SmartDocs.Evaluation;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>
/// A deterministic stand-in for an LLM faithfulness judge, used by the offline
/// gate. <see cref="GenerationEvaluator"/> asks its judge to grade each claim
/// against the context as SUPPORTED / PARTIALLY_SUPPORTED / NOT_SUPPORTED; this
/// stub answers by <em>word overlap</em>: a claim is SUPPORTED when at least 60%
/// of its content words appear in the context block, NOT_SUPPORTED at 20% or
/// less, PARTIALLY_SUPPORTED in between.
/// </summary>
/// <remarks>
/// Word overlap measures coverage, not truth: a claim with a wrong number
/// ("thirty" for "twenty") still overlaps. It is a harness check that keeps CI
/// reproducible with no model and no key. Use <c>--judge configured</c> for a
/// real LLM judge. Only the text between <c>Context:</c> and <c>Claim:</c>
/// counts as evidence — the grading instructions do not.
/// </remarks>
internal sealed partial class DeterministicFaithfulnessJudge : IChatClient
{
    /// <summary>The name recorded in reports and baselines.</summary>
    public const string Name = "offline-word-overlap";

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var prompt = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        var (context, claim) = Split(prompt);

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

    private static (string Context, string Claim) Split(string prompt)
    {
        var claimAt = prompt.LastIndexOf("Claim:", StringComparison.Ordinal);
        if (claimAt < 0)
        {
            return (prompt, string.Empty);
        }
        var head = prompt[..claimAt];
        var contextAt = head.IndexOf("Context:", StringComparison.Ordinal);
        var context = contextAt < 0 ? head : head[(contextAt + "Context:".Length)..];
        return (context, prompt[(claimAt + "Claim:".Length)..]);
    }

    /// <summary>
    /// Lower-cased words of three or more characters that are not stop words, with
    /// <c>[Source N]</c> markers removed first so they never count as evidence. The
    /// same word rule as the Core offline extractive client, so the offline judge and
    /// the offline generator agree on what a content word is.
    /// </summary>
    internal static HashSet<string> ContentWords(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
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

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "you", "your", "per", "with", "from", "into", "this", "that",
        "how", "what", "when", "where", "who", "which", "can", "does", "get", "has", "have",
        "much", "many", "each", "any", "our", "its", "was", "were", "will", "not",
    };

    [GeneratedRegex(@"[a-z0-9]+(?:-[a-z0-9]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"\[Source (\d{1,4})\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationRegex();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
        // Nothing to dispose; the judge is pure computation.
    }
}
