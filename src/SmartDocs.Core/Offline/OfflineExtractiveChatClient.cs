using Microsoft.Extensions.AI;

namespace SmartDocs.Core.Offline;

/// <summary>
/// A deterministic, extractive fake chat client for the offline eval gate
/// (<c>--generator offline</c>), the offline composition and the measured-baseline
/// sample. It reads the prompt that <c>PromptTemplateEngine</c> (SmartDocs.Generation)
/// builds, picks the source sentence that
/// shares the most content words with the question (ties go to the
/// higher-ranked source), and answers with that sentence plus a
/// <c>[Source N]</c> citation. With no context, or when the best sentence shares
/// only one content word with a question that has three or more, it abstains
/// with the template's refusal sentence.
/// </summary>
/// <remarks>
/// It exists to exercise the real question → retrieval → prompt → generation →
/// grading path in CI with no model and no key; it is not a quality
/// benchmark. A retrieval regression changes which sentence it extracts, and
/// an empty or failing generator shows up as a lower answer rate. It answers
/// exactly like the eval runner's offline generator, so the committed eval
/// baseline does not move.
/// </remarks>
public sealed class OfflineExtractiveChatClient : IChatClient
{
    /// <summary>The name recorded in reports and baselines.</summary>
    public const string Name = "offline-extractive";

    /// <summary>The prompt template's refusal sentence, returned when the client abstains.</summary>
    public const string AbstentionMarker = "I don't know based on the available sources.";

    private const string SourcePrefix = "[Source ";
    private const string QuestionPrefix = "Question:";

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var prompt = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Answer(prompt))));
    }

    /// <summary>The extractive answer for one prompt (pure, deterministic).</summary>
    public static string Answer(string prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var lines = prompt.Split('\n', StringSplitOptions.TrimEntries);
        var question = lines.LastOrDefault(l => l.StartsWith(QuestionPrefix, StringComparison.Ordinal));
        if (question is null)
        {
            return AbstentionMarker;
        }
        var questionWords = TextTokens.ContentWords(question[QuestionPrefix.Length..]);

        string? best = null;
        int bestSource = 0, bestScore = 0;
        foreach (var line in lines)
        {
            if (!line.StartsWith(SourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }
            var close = line.IndexOf(']', StringComparison.Ordinal);
            if (close < 0 || !int.TryParse(
                    line.AsSpan(SourcePrefix.Length, close - SourcePrefix.Length),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var source))
            {
                continue;
            }
            foreach (var sentence in line[(close + 1)..].Split(
                         ['.', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var score = TextTokens.ContentWords(sentence).Count(questionWords.Contains);
                if (score > bestScore)
                {
                    (best, bestSource, bestScore) = (sentence, source, score);
                }
            }
        }

        // Abstain unless the best sentence shares at least two of the question's
        // content words, or at least half of them: one shared word out of three
        // ("office" in a dress-code question) is not evidence of an answer.
        return best is null || (bestScore < 2 && bestScore * 2 < questionWords.Count)
            ? AbstentionMarker
            : $"{best} [Source {bestSource}].";
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to dispose; the generator is pure computation.
    }
}
