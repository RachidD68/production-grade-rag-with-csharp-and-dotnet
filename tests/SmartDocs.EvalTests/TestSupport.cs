using Microsoft.Extensions.AI;
using RagInDotNet.Tools.EvalRunner;
using SmartDocs.Evaluation;

namespace SmartDocs.EvalTests;

/// <summary>Builders and fakes shared by the eval-gate tests.</summary>
internal static class TestSupport
{
    /// <summary>The repository root (the folder holding RAG-in-DotNet.slnx).</summary>
    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RAG-in-DotNet.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("RAG-in-DotNet.slnx not found above the test output.");
    }

    public static string CommittedBaseline() => Path.Combine(RepoRoot(), EvalOptions.DefaultBaselinePath);

    /// <summary>A temp directory deleted when disposed.</summary>
    public sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "smartdocs-evaltests-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    public static CaseResult Case(
        string id,
        bool hit = true,
        AnswerStatus status = AnswerStatus.Answered,
        double faithfulness = 1.0,
        double? correctness = null) =>
        new(id, "q-" + id, hit, ReferenceSupport: 1.0, status,
            Answer: status == AnswerStatus.Answered ? "An answer [Source 1]." : string.Empty,
            SourceChunkIds: ["doc#0"], faithfulness,
            SupportedClaims: 1, PartiallySupportedClaims: 0, NotSupportedClaims: 0, CitesGold: hit,
            Correctness: correctness ?? (status == AnswerStatus.Answered ? 1.0 : 0.0),
            ReferenceF1: correctness ?? (status == AnswerStatus.Answered ? 1.0 : 0.0),
            NumbersConsistent: true);

    public static EvalRunReport Report(IReadOnlyList<CaseResult> cases, string generator = "offline-extractive") =>
        new(generator, "offline-word-overlap", K: 5, CorpusFingerprint: "sha256:test", ChunkCount: cases.Count,
            new RetrievalMetrics(1, 0.2, 1, 1, 5, cases.Count), cases);

    public static IReadOnlyList<CaseResult> Cases(int count, Func<int, CaseResult> make) =>
        [.. Enumerable.Range(0, count).Select(make)];

    /// <summary>A generator that always returns the same text — an empty string simulates an outage.</summary>
    public sealed class FixedAnswerClient(string answer) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A generator that always throws, like a provider outage surfacing as exceptions.</summary>
    public sealed class ThrowingClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new HttpRequestException("503 Service Unavailable");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// The offline extractive generator with every number in its answer swapped
    /// for a different one ("twenty" -> "thirty", "10" -> "11"): fluent, cited,
    /// word-for-word faithful-looking answers that state the wrong quantity.
    /// </summary>
    public sealed class WrongNumberGenerator : IChatClient
    {
        private static readonly Dictionary<string, string> Swaps = new(StringComparer.OrdinalIgnoreCase)
        {
            ["one"] = "two",
            ["two"] = "four",
            ["three"] = "five",
            ["four"] = "six",
            ["five"] = "seven",
            ["six"] = "eight",
            ["seven"] = "nine",
            ["eight"] = "eleven",
            ["nine"] = "twelve",
            ["ten"] = "twelve",
            ["eleven"] = "fourteen",
            ["twelve"] = "eighteen",
            ["fourteen"] = "nineteen",
            ["fifteen"] = "nineteen",
            ["sixteen"] = "six",
            ["eighteen"] = "eight",
            ["twenty"] = "thirty",
            ["thirty"] = "sixty",
            ["forty"] = "eighty",
            ["forty-five"] = "eighty",
            ["sixty"] = "ninety",
            ["seventy-five"] = "ninety",
            ["ninety"] = "sixty",
            ["hundred"] = "thousand",
        };

        private readonly OfflineExtractiveGenerator _inner = new();

        public static string Corrupt(string answer) => System.Text.RegularExpressions.Regex.Replace(
            answer,
            @"(?<![\[\w-])(\d+|[A-Za-z]+(?:-[A-Za-z]+)?)(?![\w\]])",
            m => int.TryParse(m.Value, System.Globalization.CultureInfo.InvariantCulture, out var n)
                ? (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : Swaps.TryGetValue(m.Value, out var swap) ? swap : m.Value);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await _inner.GetResponseAsync(messages, options, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, Corrupt(response.Text)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => _inner.Dispose();
    }

    /// <summary>Offline judge with a substitute generator, keeping the offline generator's recorded name.</summary>
    public static EvalClients OfflineWithGenerator(IChatClient generator) =>
        EvalClients.Offline() with { Generator = generator };
}
