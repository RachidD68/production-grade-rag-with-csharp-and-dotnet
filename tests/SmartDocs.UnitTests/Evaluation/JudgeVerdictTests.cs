using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>
/// An unparsable judge verdict: graded as partial support by default (the existing
/// behavior), refused with <see cref="FormatException"/> when
/// <see cref="GenerationEvaluator.RejectUnparsableVerdicts"/> is set, so the
/// eval runner can record the case as a judge error instead of a score.
/// </summary>
public sealed class JudgeVerdictTests
{
    private sealed class FixedJudge(string verdict) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, verdict)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static IReadOnlyList<RetrievalResult> Sources()
    {
        var meta = new DocumentMetadata("d", "x", "x", "x", "Internal", "Policy", 2026, "x", new DateOnly(2026, 1, 1), "x");
        return [new RetrievalResult(new DocumentChunk("d#0", "d", 0, "Twenty days.", 0, 12, meta), 1.0)];
    }

    [Fact]
    public async Task An_unparsable_verdict_counts_as_partial_by_default()
    {
        var evaluator = new GenerationEvaluator(new FixedJudge("I think so"));

        var assessment = await evaluator.AssessAsync("q", "You get twenty days.", Sources());

        Assert.Equal(1, assessment.PartiallySupportedClaims);
        Assert.Equal(0.5, assessment.FaithfulnessScore);
    }

    [Theory]
    [InlineData("I think so")]
    [InlineData("")]
    [InlineData("MAYBE")]
    public async Task An_unparsable_verdict_is_refused_when_asked(string verdict)
    {
        var evaluator = new GenerationEvaluator(new FixedJudge(verdict)) { RejectUnparsableVerdicts = true };

        await Assert.ThrowsAsync<FormatException>(() => evaluator.AssessAsync("q", "You get twenty days.", Sources()));
    }

    private sealed class TextlessJudge(ChatResponse response) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(response);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    public static TheoryData<string> TextlessResponses => ["no message", "a message with no text"];

    [Theory]
    [MemberData(nameof(TextlessResponses))]
    public async Task A_response_with_no_text_is_refused_when_strict_not_graded_partial(string shape)
    {
        var response = shape == "no message"
            ? new ChatResponse([])
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, (string?)null));
        var evaluator = new GenerationEvaluator(new TextlessJudge(response)) { RejectUnparsableVerdicts = true };

        await Assert.ThrowsAsync<FormatException>(() => evaluator.AssessAsync("q", "You get twenty days.", Sources()));
    }

    [Fact]
    public void A_null_verdict_text_is_a_judge_error_when_strict_not_partial_support()
    {
        // ChatResponse.Text is empty rather than null today, but IChatClient adapters
        // are not bound by that: a null text must not be graded as partial support.
        Assert.Throws<FormatException>(() => GenerationEvaluator.ParseVerdict(null, rejectUnparsable: true));
        Assert.Equal(ClaimVerdict.PartiallySupported, GenerationEvaluator.ParseVerdict(null, rejectUnparsable: false));
    }

    [Theory]
    [InlineData("SUPPORTED", 1.0)]
    [InlineData("supported.", 1.0)]
    [InlineData("PARTIALLY_SUPPORTED", 0.5)]
    [InlineData("NOT_SUPPORTED", 0.0)]
    public async Task The_three_verdicts_still_parse_when_strict(string verdict, double score)
    {
        var evaluator = new GenerationEvaluator(new FixedJudge(verdict)) { RejectUnparsableVerdicts = true };

        var assessment = await evaluator.AssessAsync("q", "You get twenty days.", Sources());

        Assert.Equal(score, assessment.FaithfulnessScore);
    }
}
