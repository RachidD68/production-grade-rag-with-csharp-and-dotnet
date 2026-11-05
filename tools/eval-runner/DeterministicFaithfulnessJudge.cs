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
internal sealed class DeterministicFaithfulnessJudge : IChatClient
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

        var contextWords = TextTokens.ContentWords(context);
        var claimWords = TextTokens.ContentWords(claim);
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
