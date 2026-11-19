using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Tokens;
using SmartDocs.Evaluation;
using SmartDocs.Generation;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.VectorStores;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>What happened when the pipeline was asked one gold question.</summary>
internal enum AnswerStatus
{
    /// <summary>The pipeline returned a non-empty answer that is not the refusal sentence.</summary>
    Answered,

    /// <summary>The pipeline returned the template's refusal sentence.</summary>
    Abstained,

    /// <summary>The pipeline returned an empty or whitespace answer.</summary>
    Empty,

    /// <summary>The pipeline threw; the message is kept in <see cref="CaseResult.Error"/>.</summary>
    Failed,
}

/// <summary>The chat clients a run uses, with the names recorded in its baseline.</summary>
/// <param name="Generator">Answers the RAG prompt (the pipeline's <see cref="IChatClient"/>).</param>
/// <param name="GeneratorName">Recorded name, e.g. <c>offline-extractive</c>.</param>
/// <param name="Judge">Grades the generated answer's claims for faithfulness.</param>
/// <param name="JudgeName">Recorded name, e.g. <c>offline-word-overlap</c>.</param>
internal sealed record EvalClients(IChatClient Generator, string GeneratorName, IChatClient Judge, string JudgeName)
{
    /// <summary>The deterministic offline pair used in CI.</summary>
    public static EvalClients Offline() => new(
        new OfflineExtractiveGenerator(), OfflineExtractiveGenerator.Name,
        new DeterministicFaithfulnessJudge(), DeterministicFaithfulnessJudge.Name);
}

/// <summary>Per-case outcome of one run.</summary>
/// <param name="CaseId">The stable case id.</param>
/// <param name="Query">The gold question.</param>
/// <param name="Hit">Whether the top-K retrieved chunks contain a gold document.</param>
/// <param name="ReferenceSupport">
/// Harness check: how well the retrieved passages support the hand-written
/// reference answer (word-overlap judge). Tracks retrieval coverage, not generation.
/// </param>
/// <param name="Status">What the pipeline returned.</param>
/// <param name="Answer">The generated answer text.</param>
/// <param name="SourceChunkIds">Chunk ids of the sources the pipeline put in the prompt, in order.</param>
/// <param name="Faithfulness">
/// Faithfulness of the generated answer to its sources; 0 unless <paramref name="Status"/> is Answered.
/// </param>
/// <param name="SupportedClaims">Judge verdicts for the generated answer.</param>
/// <param name="PartiallySupportedClaims">Judge verdicts for the generated answer.</param>
/// <param name="NotSupportedClaims">Judge verdicts for the generated answer.</param>
/// <param name="CitesGold">Whether the answer cites at least one source from a gold document.</param>
/// <param name="Correctness">
/// Reference correctness of the generated answer (<see cref="ReferenceCorrectness"/>):
/// token F1 against the case's reference answer, or 0 when a stated number
/// contradicts the reference; 0 unless <paramref name="Status"/> is Answered.
/// </param>
/// <param name="ReferenceF1">Token F1 of the answer against the reference answer, before the number check.</param>
/// <param name="NumbersConsistent">Whether every number the answer states agrees with the reference.</param>
/// <param name="Contradictions">The contradicting numbers, one line each (empty when consistent).</param>
/// <param name="ExpectAbstain">
/// The case is unanswerable from the corpus: abstaining scores correctness 1,
/// anything else 0. Such cases are left out of hit-rate, answer rate,
/// faithfulness and reference support, which only make sense when an answer exists.
/// </param>
/// <param name="Error">The exception message when <paramref name="Status"/> is Failed.</param>
internal sealed record CaseResult(
    string CaseId,
    string Query,
    bool Hit,
    double ReferenceSupport,
    AnswerStatus Status,
    string Answer,
    IReadOnlyList<string> SourceChunkIds,
    double Faithfulness,
    int SupportedClaims,
    int PartiallySupportedClaims,
    int NotSupportedClaims,
    bool CitesGold,
    double Correctness = 0,
    double ReferenceF1 = 0,
    bool NumbersConsistent = true,
    IReadOnlyList<string>? Contradictions = null,
    bool ExpectAbstain = false,
    string? Error = null)
{
    /// <summary><see langword="true"/> when <see cref="Status"/> is <see cref="AnswerStatus.Answered"/>.</summary>
    public bool Answered => Status == AnswerStatus.Answered;
}

/// <summary>The outcome of one eval run, with its identity (data, K, clients).</summary>
internal sealed record EvalRunReport(
    string Generator,
    string Judge,
    int K,
    string CorpusFingerprint,
    int ChunkCount,
    RetrievalMetrics Retrieval,
    IReadOnlyList<CaseResult> Cases)
{
    /// <summary>The cases the corpus can answer: the population of hit-rate, answer rate and faithfulness.</summary>
    public IReadOnlyList<CaseResult> Answerable => [.. Cases.Where(c => !c.ExpectAbstain)];

    /// <summary>The cases the corpus cannot answer, where abstaining is correct.</summary>
    public IReadOnlyList<CaseResult> Unanswerable => [.. Cases.Where(c => c.ExpectAbstain)];

    public int HitCount => Cases.Count(c => !c.ExpectAbstain && c.Hit);

    /// <summary>Answerable cases that got a real answer (not empty, not a refusal, no error).</summary>
    public int AnsweredCount => Cases.Count(c => !c.ExpectAbstain && c.Answered);

    /// <summary>Unanswerable cases where the pipeline abstained, as it should.</summary>
    public int AbstainedCorrectlyCount => Cases.Count(c => c.ExpectAbstain && c.Status == AnswerStatus.Abstained);

    public double HitRate => Share(HitCount, Answerable.Count);

    /// <summary>Share of answerable cases that got a real answer.</summary>
    public double AnswerRate => Share(AnsweredCount, Answerable.Count);

    /// <summary>Share of unanswerable cases where the pipeline abstained (0 when there are none).</summary>
    public double AbstentionAccuracy => Share(AbstainedCorrectlyCount, Unanswerable.Count);

    public double CitesGoldRate => Share(Cases.Count(c => !c.ExpectAbstain && c.CitesGold), Answerable.Count);

    public double MeanReferenceSupport => Mean(Answerable, c => c.ReferenceSupport);

    /// <summary>Mean faithfulness over answerable cases, an unanswered case counting 0 — a gated signal.</summary>
    public double MeanFaithfulness => Mean(Answerable, c => c.Faithfulness);

    /// <summary>Mean faithfulness over answered cases only (0 when none were answered).</summary>
    public double MeanFaithfulnessAnswered => Mean([.. Answerable.Where(c => c.Answered)], c => c.Faithfulness);

    /// <summary>
    /// Mean reference correctness over every case — an unanswered answerable case
    /// counts 0, an unanswerable case counts 1 when the pipeline abstained — a gated signal.
    /// </summary>
    public double MeanCorrectness => Mean(Cases, c => c.Correctness);

    /// <summary>Mean reference correctness over answered answerable cases only (0 when none).</summary>
    public double MeanCorrectnessAnswered => Mean([.. Answerable.Where(c => c.Answered)], c => c.Correctness);

    /// <summary>Answered cases whose answer states a number that contradicts the reference.</summary>
    public int NumberContradictionCount => Cases.Count(c => c.Answered && !c.NumbersConsistent);

    private static double Share(int count, int total) => total == 0 ? 0 : (double)count / total;

    private static double Mean(IReadOnlyList<CaseResult> cases, Func<CaseResult, double> value) =>
        cases.Count == 0 ? 0 : cases.Average(value);
}

/// <summary>
/// Runs the SmartDocs HR gold set (<c>data/eval-sets/smartdocs-hr.jsonl</c>) through two paths:
/// <list type="number">
///   <item><b>Reference-answer support (harness check)</b>: retrieve, then grade
///   the hand-written reference answer against the retrieved passages. This
///   checks the eval harness and retrieval coverage; no generation happens.</item>
///   <item><b>Real answers</b>: question → retrieval → prompt → generation through
///   <see cref="RagPipeline"/>, then grade the generated answer for faithfulness
///   against the sources the pipeline used, and for correctness against the
///   case's reference answer (<see cref="ReferenceCorrectness"/>).</item>
/// </list>
/// Retrieval is the offline bag-of-words dense retriever over an in-memory store,
/// so the retrieval half is deterministic whatever generator is used.
/// </summary>
internal static class EvalHarness
{
    /// <summary>
    /// The refusal sentence <see cref="PromptTemplateEngine"/> tells the model to
    /// reply with when the context does not contain the answer.
    /// </summary>
    public const string AbstentionMarker = "I don't know based on the available sources.";

    /// <summary>Run the default eval set (<see cref="EvalSetLoader.LoadDefault"/>).</summary>
    public static Task<EvalRunReport> RunAsync(EvalClients clients, CancellationToken cancellationToken = default) =>
        RunAsync(clients, EvalSetLoader.LoadDefault(), cancellationToken);

    /// <summary>Run <paramref name="evalSet"/>, already loaded and checked against its manifest.</summary>
    public static async Task<EvalRunReport> RunAsync(EvalClients clients, EvalSet evalSet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(evalSet);
        var chunks = EvalCorpus.BuildChunks();
        var cases = evalSet.Cases;
        const int k = EvalCorpus.K;

        var embeddingService = new EmbeddingService(
            new BagOfWordsEmbeddingGenerator(),
            embeddingModel: "bag-of-words-256",
            dimensions: BagOfWordsEmbeddingGenerator.Dimensions,
            NullLogger<EmbeddingService>.Instance,
            EmbeddingPrompt.None);

        var store = new InMemoryVectorStore("eval-runner");
        await store.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var chunk in chunks)
        {
            var embedded = await embeddingService.EmbedAsync(chunk, cancellationToken).ConfigureAwait(false);
            await store.UpsertAsync([embedded], cancellationToken).ConfigureAwait(false);
        }
        var retriever = new DenseRetriever(embeddingService, store);

        var pipeline = new RagPipeline(retriever, new PromptTemplateEngine(new TokenCounter()), clients.Generator)
        {
            TopK = k,
        };
        var referenceSupport = new GenerationEvaluator(new DeterministicFaithfulnessJudge());
        var answerJudge = new GenerationEvaluator(clients.Judge);

        var retrievalSamples = new List<(GoldenItem Gold, IReadOnlyList<RetrievalResult> Hits)>(cases.Count);
        var results = new List<CaseResult>(cases.Count);
        foreach (var c in cases)
        {
            var hits = await retriever.RetrieveAsync(c.Gold.Query, k, cancellationToken).ConfigureAwait(false);
            retrievalSamples.Add((c.Gold, hits));
            var hit = hits.Take(k).Any(h => c.Gold.ExpectedDocumentIds.Contains(h.Chunk.DocumentId));

            // The harness check grades a reference answer the corpus supports;
            // an unanswerable case has none, so it is not graded (recorded as 0).
            double support = 0;
            if (!c.ExpectAbstain)
            {
                var reference = await referenceSupport
                    .AssessAsync(c.Gold.Query, c.ReferenceAnswer, hits, cancellationToken).ConfigureAwait(false);
                support = reference.FaithfulnessScore;
            }

            results.Add(await AnswerAsync(c, hit, support, pipeline, answerJudge, cancellationToken)
                .ConfigureAwait(false));
        }

        return new EvalRunReport(
            clients.GeneratorName,
            clients.JudgeName,
            k,
            EvalCorpus.Fingerprint(chunks, cases),
            chunks.Count,
            RetrievalEvaluator.Evaluate(retrievalSamples, k),
            results);
    }

    private static async Task<CaseResult> AnswerAsync(
        EvalCase c,
        bool hit,
        double referenceSupport,
        RagPipeline pipeline,
        GenerationEvaluator judge,
        CancellationToken cancellationToken)
    {
        RagResponse response;
        try
        {
            response = await pipeline.AskAsync(c.Gold.Query, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CaseResult(c.Id, c.Gold.Query, hit, referenceSupport, AnswerStatus.Failed,
                string.Empty, [], 0, 0, 0, 0, CitesGold: false, ExpectAbstain: c.ExpectAbstain,
                Error: ex.GetType().Name + ": " + ex.Message);
        }

        var sourceIds = response.Sources.Select(s => s.Chunk.ChunkId).ToList();
        var status = Classify(response.Answer);
        if (status != AnswerStatus.Answered)
        {
            // Abstaining is the correct answer to an unanswerable case, and only to one.
            double abstentionCorrectness = c.ExpectAbstain && status == AnswerStatus.Abstained ? 1.0 : 0.0;
            return new CaseResult(c.Id, c.Gold.Query, hit, referenceSupport, status,
                response.Answer, sourceIds, 0, 0, 0, 0, CitesGold: false,
                Correctness: abstentionCorrectness, ReferenceF1: abstentionCorrectness, ExpectAbstain: c.ExpectAbstain);
        }

        var assessment = await judge
            .AssessAsync(c.Gold.Query, response.Answer, response.Sources, cancellationToken).ConfigureAwait(false);
        var citesGold = TextTokens.CitedSources(response.Answer)
            .Where(n => n >= 1 && n <= response.Sources.Count)
            .Any(n => c.Gold.ExpectedDocumentIds.Contains(response.Sources[n - 1].Chunk.DocumentId));
        if (c.ExpectAbstain)
        {
            // An answer to a question the corpus cannot answer is wrong, however fluent.
            return new CaseResult(c.Id, c.Gold.Query, hit, referenceSupport, status,
                response.Answer, sourceIds, assessment.FaithfulnessScore,
                assessment.SupportedClaims, assessment.PartiallySupportedClaims, assessment.NotSupportedClaims,
                citesGold, Correctness: 0, ReferenceF1: 0, NumbersConsistent: true, Contradictions: [],
                ExpectAbstain: true);
        }
        var correctness = ReferenceCorrectness.Assess(response.Answer, c.ReferenceAnswer);

        return new CaseResult(c.Id, c.Gold.Query, hit, referenceSupport, status,
            response.Answer, sourceIds, assessment.FaithfulnessScore,
            assessment.SupportedClaims, assessment.PartiallySupportedClaims, assessment.NotSupportedClaims,
            citesGold, correctness.Score, correctness.TokenF1, correctness.NumbersConsistent, correctness.Contradictions);
    }

    /// <summary>Classify a pipeline answer as answered, abstained or empty.</summary>
    public static AnswerStatus Classify(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return AnswerStatus.Empty;
        }
        var trimmed = answer.Trim().Trim('"', '\'', ' ');
        return trimmed.StartsWith(AbstentionMarker.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            ? AnswerStatus.Abstained
            : AnswerStatus.Answered;
    }
}
