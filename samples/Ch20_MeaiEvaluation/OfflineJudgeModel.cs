using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace RagInDotNet.Samples.Ch20_MeaiEvaluation;

/// <summary>
/// The offline model behind the sample's <see cref="AgentJudge"/>. It reads the
/// <c>Context:</c> and <c>Claim:</c> blocks of the <c>GenerationEvaluator</c> prompt and
/// answers one verdict token: NOT_SUPPORTED when the claim states a number the context
/// does not, else by content-word overlap (SUPPORTED at 60% or more, NOT_SUPPORTED at 20%
/// or less, PARTIALLY_SUPPORTED in between).
/// </summary>
/// <remarks>
/// A harness stand-in, not a judge of truth: it keeps the sample reproducible with no
/// model and no key. It also records how many messages each call carried, so the sample
/// can show that the agent judge sends every claim without history.
/// </remarks>
internal sealed partial class OfflineJudgeModel : IChatClient
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "per", "you", "your", "can", "into", "with", "through", "yes", "get", "gets",
    };

    private static readonly Dictionary<string, string> Digits = new(StringComparer.Ordinal)
    {
        ["3"] = "three",
        ["10"] = "ten",
        ["15"] = "fifteen",
        ["16"] = "sixteen",
        ["20"] = "twenty",
    };

    private static readonly HashSet<string> NumberWords = new(StringComparer.Ordinal)
    {
        "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
        "fifteen", "sixteen", "twenty", "thirty", "hundred", "thousand",
    };

    private int _calls;
    private int _largestRequest;

    /// <summary>How many calls the model received.</summary>
    public int Calls => _calls;

    /// <summary>The most non-system messages any single call carried.</summary>
    public int LargestRequest => _largestRequest;

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var list = messages.Where(m => m.Role != ChatRole.System).ToList();
        Interlocked.Increment(ref _calls);
        InterlockedMax(ref _largestRequest, list.Count);

        var prompt = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        var (context, claim) = Split(prompt);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Grade(context, claim))));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to dispose.
    }

    private static string Grade(string context, string claim)
    {
        var contextWords = ContentWords(context);
        var claimWords = ContentWords(claim);
        if (claimWords.Count == 0)
        {
            return "PARTIALLY_SUPPORTED";
        }
        if (claimWords.Any(w => NumberWords.Contains(w) && !contextWords.Contains(w)))
        {
            return "NOT_SUPPORTED";
        }
        var ratio = (double)claimWords.Count(contextWords.Contains) / claimWords.Count;
        return ratio >= 0.6 ? "SUPPORTED" : ratio <= 0.2 ? "NOT_SUPPORTED" : "PARTIALLY_SUPPORTED";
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

    private static HashSet<string> ContentWords(string text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in WordRegex().Matches(SourceMarker().Replace(text, " ").ToLowerInvariant()))
        {
            var word = Digits.GetValueOrDefault(m.Value, m.Value);
            if ((word.Length > 2 || NumberWords.Contains(word)) && !StopWords.Contains(word))
            {
                words.Add(word);
            }
        }
        return words;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
            {
                return;
            }
            current = seen;
        }
    }

    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"\[Source \d+\]")]
    private static partial Regex SourceMarker();
}
