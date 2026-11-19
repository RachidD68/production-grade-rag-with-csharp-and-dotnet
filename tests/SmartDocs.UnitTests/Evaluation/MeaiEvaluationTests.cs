using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.AI.Evaluation.NLP;
using Microsoft.Extensions.AI.Evaluation.Quality;
using RagInDotNet.Samples.Ch20_MeaiEvaluation;

namespace SmartDocs.UnitTests.Evaluation;

/// <summary>
/// Verifies the Microsoft.Extensions.AI.Evaluation wiring used by the
/// Ch20_MeaiEvaluation sample runs offline: a CompositeEvaluator of the three
/// RAG Quality evaluators, judged by a deterministic stub IChatClient through
/// ChatConfiguration, plus the deterministic NLP BLEU evaluator. These tests
/// pin the exact verified API surface so the manuscript can match it.
/// </summary>
public sealed class MeaiEvaluationTests
{
    // The Quality evaluators send a rubric prompt and expect the verdict wrapped
    // in tagged sections; the integer 1–5 score goes in <S2>…</S2>. A bare number
    // does NOT parse. This stub returns a fixed tagged score so the run is offline
    // and deterministic.
    private sealed class TaggedScoreJudge(int score) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var verdict = $"<S0>Let's think step by step: ok.</S0><S1>Deterministic.</S1><S2>{score}</S2>";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, verdict)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task CompositeEvaluator_scores_retrieval_groundedness_and_relevance_offline()
    {
        var composite = new CompositeEvaluator(
            new RetrievalEvaluator(),
            new GroundednessEvaluator(),
            new RelevanceEvaluator());

        var chatConfiguration = new ChatConfiguration(new TaggedScoreJudge(score: 4));

        var context = "Employees accrue twenty paid vacation days per fiscal year.";
        var messages = new[] { new ChatMessage(ChatRole.User, "How many vacation days do I get?") };
        var response = new ChatResponse(new ChatMessage(
            ChatRole.Assistant, "Employees get twenty paid vacation days per fiscal year."));

        var additionalContext = new EvaluationContext[]
        {
            new RetrievalEvaluatorContext([context]),
            new GroundednessEvaluatorContext(context),
        };

        var result = await composite.EvaluateAsync(messages, response, chatConfiguration, additionalContext);

        // All three metrics present, parsed to the score the stub judge returned.
        foreach (var metricName in new[] { "Retrieval", "Groundedness", "Relevance" })
        {
            Assert.True(result.Metrics.ContainsKey(metricName), $"missing metric {metricName}");
            var metric = result.Get<NumericMetric>(metricName);
            Assert.Equal(4.0, metric.Value);
            Assert.Equal(EvaluationRating.Good, metric.Interpretation?.Rating);
        }
    }

    [Fact]
    public async Task Bleu_evaluator_scores_an_exact_match_as_one_offline()
    {
        var bleu = new BLEUEvaluator();
        const string answer = "Employees get twenty paid vacation days per fiscal year.";

        var messages = new[] { new ChatMessage(ChatRole.User, "How many vacation days?") };
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, answer));

        var result = await bleu.EvaluateAsync(
            messages, response,
            additionalContext: [new BLEUEvaluatorContext([answer])]);

        var metric = result.Get<NumericMetric>(BLEUEvaluator.BLEUMetricName);
        // An identical reference scores a perfect BLEU of 1.0 — and it's deterministic.
        Assert.Equal(1.0, metric.Value!.Value, precision: 6);
    }

    [Fact]
    public async Task AgentJudge_verdicts_parse_and_two_cases_do_not_share_history()
    {
        var model = new ScriptedVerdictModel(" supported\n", "NOT_SUPPORTED");
        var judge = new AgentJudge(model);

        var first = await judge.AssessAsync(
            "How many vacation days do I get?",
            "Employees get twenty paid vacation days per fiscal year.",
            ["Employees accrue twenty paid vacation days per fiscal year."]);
        var second = await judge.AssessAsync(
            "How long is parental leave?",
            "Parental leave is twenty-four weeks.",
            ["Primary caregivers receive sixteen weeks of paid parental leave."]);

        Assert.Equal((1, 0, 0, 1.0), (first.SupportedClaims, first.PartiallySupportedClaims, first.NotSupportedClaims, first.FaithfulnessScore));
        Assert.Equal((0, 0, 1, 0.0), (second.SupportedClaims, second.PartiallySupportedClaims, second.NotSupportedClaims, second.FaithfulnessScore));

        // One model call per claim; each call carries only its own grading prompt.
        var requests = model.Requests.ToList();
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.Single(r.Messages, m => m.Role != ChatRole.System));
        Assert.All(requests, r => Assert.Equal(AgentJudge.Instructions, r.Instructions));
        Assert.Contains("vacation", requests[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("vacation", requests[1].Text, StringComparison.Ordinal);
        Assert.Contains("parental", requests[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentJudge_refuses_a_verdict_it_cannot_parse()
    {
        var judge = new AgentJudge(new ScriptedVerdictModel("Probably fine."));

        await Assert.ThrowsAsync<FormatException>(() => judge.AssessAsync(
            "How many vacation days do I get?",
            "Employees get twenty paid vacation days per fiscal year.",
            ["Employees accrue twenty paid vacation days per fiscal year."]));
    }

    /// <summary>The judge model: returns the scripted verdicts in order and records every request.</summary>
    private sealed class ScriptedVerdictModel(params string[] verdicts) : IChatClient
    {
        private int _next;

        public ConcurrentQueue<(IReadOnlyList<ChatMessage> Messages, string? Instructions, string Text)> Requests { get; } = new();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            Requests.Enqueue((list, options?.Instructions, string.Join("\n", list.Select(m => m.Text))));
            var verdict = verdicts[Math.Min(Interlocked.Increment(ref _next) - 1, verdicts.Length - 1)];
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, verdict)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
