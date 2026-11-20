using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Tokens;
using SmartDocs.Evaluation;
using SmartDocs.Evaluation.Runs;
using SmartDocs.Generation;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.VectorStores;

namespace RagInDotNet.Samples.MeasuredBaseline;

/// <summary>
/// One recorded run of the gold set at a given K: the Core offline clients
/// (<see cref="HashingEmbeddingGenerator"/> for retrieval,
/// <see cref="OfflineExtractiveChatClient"/> for the answer) and the
/// <see cref="WordOverlapJudge"/> stand-in, with every case handed to an
/// <see cref="IEvalResultRecorder"/> as soon as it is scored.
/// </summary>
internal static partial class BaselineRun
{
    /// <summary>The judge name recorded in the run identity.</summary>
    public const string JudgeName = WordOverlapJudge.Name;

    /// <summary>The composition recorded in the run identity.</summary>
    public const string Composition = "measured-baseline: in-memory dense retrieval, Core offline clients, RagPipeline";

    /// <summary>The thresholds a scored case must meet to pass (the library defaults).</summary>
    public static readonly OutcomePolicy Policy = new();

    public static async Task<EvalRunRecord> RunAsync(
        BaselineData data,
        int k,
        IEvalResultRecorder recorder,
        TimeProvider time,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);

        // Retrieval: the bag-of-words hashing embedder over an in-memory store.
        var embeddings = new EmbeddingService(
            new HashingEmbeddingGenerator(),
            embeddingModel: HashingEmbeddingGenerator.ModelId,
            dimensions: HashingEmbeddingGenerator.Dimensions,
            NullLogger<EmbeddingService>.Instance,
            EmbeddingPrompt.None);
        var store = new InMemoryVectorStore("measured-baseline");
        await store.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var chunk in data.Corpus)
        {
            await store.UpsertAsync([await embeddings.EmbedAsync(chunk, cancellationToken).ConfigureAwait(false)], cancellationToken)
                .ConfigureAwait(false);
        }
        var retriever = new DenseRetriever(embeddings, store);

        // Generation: the extractive offline client answers from the retrieved sources.
        using var generator = new OfflineExtractiveChatClient();
        var pipeline = new RagPipeline(retriever, new PromptTemplateEngine(new TokenCounter()), generator) { TopK = k };
        using var judgeClient = new WordOverlapJudge();
        var judge = new GenerationEvaluator(judgeClient) { RejectUnparsableVerdicts = true };

        var started = time.GetUtcNow();
        var identity = new EvalRunIdentity(
            // The timestamp has second resolution; the suffix keeps back-to-back runs apart.
            RunId: string.Create(CultureInfo.InvariantCulture, $"baseline-k{k}-{started:yyyyMMdd'T'HHmmss'Z'}")
                + "-" + Guid.NewGuid().ToString("N")[..8],
            GoldSetName: data.Name,
            GoldSetSha256: data.GoldSetSha256,
            CorpusFingerprint: data.CorpusFingerprint,
            K: k,
            Generator: OfflineExtractiveChatClient.Name,
            Judge: JudgeName,
            Composition: Composition,
            IndexGeneration: null,
            PromptTemplateVersion: null,
            StartedUtc: started);

        await recorder.BeginAsync(identity, cancellationToken).ConfigureAwait(false);
        foreach (var gold in data.Cases)
        {
            var clock = Stopwatch.StartNew();
            var record = await ScoreAsync(gold, k, pipeline, judge, cancellationToken).ConfigureAwait(false);
            await recorder.RecordAsync(record with { Latency = clock.Elapsed }, cancellationToken).ConfigureAwait(false);
        }
        return await recorder.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<EvalCaseRecord> ScoreAsync(
        GoldCase gold, int k, RagPipeline pipeline, GenerationEvaluator judge, CancellationToken cancellationToken)
    {
        RagResponse response;
        try
        {
            response = await pipeline.AskAsync(gold.Question, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Record(gold, hit: false, AnswerKind.Failed, null, [], 0, 0, numbersConsistent: true, citesGold: false, null, null)
                with
            { Error = ex.GetType().Name + ": " + ex.Message };
        }

        var relevant = gold.RelevantDocumentIds.ToHashSet(StringComparer.Ordinal);
        var hit = response.Sources.Take(k).Any(s => relevant.Contains(s.Chunk.DocumentId));
        var kind = Classify(response.Answer);
        if (kind != AnswerKind.Answered)
        {
            // Abstaining is the right answer to an unanswerable case, and only to one.
            var correctness = gold.ExpectAbstain && kind == AnswerKind.Abstained ? 1.0 : 0.0;
            return Record(gold, hit, kind, response.Answer, response.Sources, 0, correctness, true, false, null, null);
        }

        FaithfulnessAssessment? assessment = null;
        Exception? judgeFailure = null;
        try
        {
            assessment = await judge.AssessAsync(gold.Question, response.Answer, response.Sources, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            judgeFailure = ex;
        }
        var citesGold = CitedSources(response.Answer)
            .Where(n => n >= 1 && n <= response.Sources.Count)
            .Any(n => relevant.Contains(response.Sources[n - 1].Chunk.DocumentId));
        var faithfulness = assessment?.FaithfulnessScore ?? 0;
        if (gold.ExpectAbstain)
        {
            // An answer to a question the corpus cannot answer is wrong, however fluent.
            return Record(gold, hit, kind, response.Answer, response.Sources, faithfulness, 0, true, citesGold, assessment, judgeFailure);
        }
        var reference = ReferenceCorrectness.Assess(response.Answer, gold.ReferenceAnswer);
        return Record(gold, hit, kind, response.Answer, response.Sources, faithfulness, reference.Score,
            reference.NumbersConsistent, citesGold, assessment, judgeFailure) with
        { ReferenceF1 = reference.TokenF1, Contradictions = reference.Contradictions };
    }

    private static EvalCaseRecord Record(
        GoldCase gold,
        bool hit,
        AnswerKind kind,
        string? answer,
        IReadOnlyList<RetrievalResult> sources,
        double faithfulness,
        double correctness,
        bool numbersConsistent,
        bool citesGold,
        FaithfulnessAssessment? assessment,
        Exception? judgeFailure) =>
        new(
            gold.Id, gold.Question, gold.ExpectAbstain,
            CaseOutcomeClassifier.Classify(kind, gold.ExpectAbstain, numbersConsistent, assessment, correctness, judgeFailure, Policy),
            kind, hit, faithfulness, correctness, ReferenceSupport: 0, numbersConsistent, citesGold,
            SourceChunkIds: [.. sources.Select(s => s.Chunk.ChunkId)],
            Evidence: [.. sources.Select(s => s.ToEvidence())],
            AnswerText: answer,
            JudgeError: judgeFailure is null ? null : judgeFailure.GetType().Name + ": " + judgeFailure.Message,
            Error: null,
            Latency: TimeSpan.Zero)
        {
            SupportedClaims = assessment?.SupportedClaims ?? 0,
            PartiallySupportedClaims = assessment?.PartiallySupportedClaims ?? 0,
            NotSupportedClaims = assessment?.NotSupportedClaims ?? 0,
        };

    /// <summary>Answered, abstained (the prompt's refusal sentence) or empty.</summary>
    public static AnswerKind Classify(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return AnswerKind.Empty;
        }
        var trimmed = answer.Trim().Trim('"', '\'', ' ');
        return trimmed.StartsWith(OfflineExtractiveChatClient.AbstentionMarker.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            ? AnswerKind.Abstained
            : AnswerKind.Answered;
    }

    private static IEnumerable<int> CitedSources(string text) =>
        CitationRegex().Matches(text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct();

    [GeneratedRegex(@"\[Source (\d{1,4})\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationRegex();
}
