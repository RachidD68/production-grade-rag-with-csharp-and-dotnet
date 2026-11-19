using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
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

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>The chat clients a run uses, with the names recorded in its identity.</summary>
/// <param name="Generator">Answers the RAG prompt (the pipeline's <see cref="IChatClient"/>).</param>
/// <param name="GeneratorName">Recorded name, e.g. <c>offline-extractive</c>.</param>
/// <param name="Judge">Grades the generated answer's claims for faithfulness.</param>
/// <param name="JudgeName">Recorded name, e.g. <c>offline-word-overlap</c>.</param>
internal sealed record EvalClients(IChatClient Generator, string GeneratorName, IChatClient Judge, string JudgeName)
{
    /// <summary>The deterministic offline pair used in CI: the Core extractive client and the word-overlap judge.</summary>
    public static EvalClients Offline() => new(
        new OfflineExtractiveChatClient(), OfflineExtractiveChatClient.Name,
        new DeterministicFaithfulnessJudge(), DeterministicFaithfulnessJudge.Name);
}

/// <summary>
/// One eval run as the runner prints it: the recorded <see cref="EvalRunRecord"/>
/// plus the corpus size and the document-level retrieval metrics.
/// </summary>
/// <param name="Record">The schema 4 run: identity and one record per case.</param>
/// <param name="ChunkCount">Chunks in the eval corpus.</param>
/// <param name="Retrieval">Document-level retrieval metrics.</param>
internal sealed record EvalRunReport(EvalRunRecord Record, int ChunkCount, RetrievalMetrics Retrieval)
{
    public string Generator => Record.Identity.Generator;

    public string Judge => Record.Identity.Judge;

    public int K => Record.Identity.K;

    public string CorpusFingerprint => Record.Identity.CorpusFingerprint;

    public IReadOnlyList<EvalCaseRecord> Cases => Record.Cases;

    /// <summary>The cases the corpus can answer: the population of hit-rate, answer rate and faithfulness.</summary>
    public IReadOnlyList<EvalCaseRecord> Answerable => [.. Cases.Where(c => !c.ExpectAbstain)];

    /// <summary>The cases the corpus cannot answer, where abstaining is correct.</summary>
    public IReadOnlyList<EvalCaseRecord> Unanswerable => [.. Cases.Where(c => c.ExpectAbstain)];

    public int HitCount => Cases.Count(c => !c.ExpectAbstain && c.Hit);

    /// <summary>Answerable cases that got a real answer (not empty, not a refusal, no error).</summary>
    public int AnsweredCount => Cases.Count(c => !c.ExpectAbstain && c.Answer == AnswerKind.Answered);

    /// <summary>Unanswerable cases where the pipeline abstained, as it should.</summary>
    public int AbstainedCorrectlyCount => Cases.Count(c => c.ExpectAbstain && c.Answer == AnswerKind.Abstained);

    public double HitRate => Record.HitRate;

    /// <summary>Share of answerable cases that got a real answer.</summary>
    public double AnswerRate => Record.AnswerRate;

    /// <summary>Share of unanswerable cases where the pipeline abstained (0 when there are none).</summary>
    public double AbstentionAccuracy => Share(AbstainedCorrectlyCount, Unanswerable.Count);

    public double CitesGoldRate => Share(Cases.Count(c => !c.ExpectAbstain && c.CitesGold), Answerable.Count);

    public double MeanReferenceSupport => Mean(Answerable, c => c.ReferenceSupport);

    /// <summary>Mean faithfulness over answerable cases, an unanswered case counting 0 — a gated signal.</summary>
    public double MeanFaithfulness => Mean(Answerable, c => c.Faithfulness);

    /// <summary>Mean faithfulness over answered cases only (0 when none were answered).</summary>
    public double MeanFaithfulnessAnswered => Mean([.. Answerable.Where(c => c.Answer == AnswerKind.Answered)], c => c.Faithfulness);

    /// <summary>
    /// Mean reference correctness over every case — an unanswered answerable case
    /// counts 0, an unanswerable case counts 1 when the pipeline abstained — a gated signal.
    /// </summary>
    public double MeanCorrectness => Mean(Cases, c => c.Correctness);

    /// <summary>Mean reference correctness over answered answerable cases only (0 when none).</summary>
    public double MeanCorrectnessAnswered => Mean([.. Answerable.Where(c => c.Answer == AnswerKind.Answered)], c => c.Correctness);

    /// <summary>Answered cases whose answer states a number that contradicts the reference.</summary>
    public int NumberContradictionCount => Cases.Count(c => c.Answer == AnswerKind.Answered && !c.NumbersConsistent);

    private static double Share(int count, int total) => total == 0 ? 0 : (double)count / total;

    private static double Mean(IReadOnlyList<EvalCaseRecord> cases, Func<EvalCaseRecord, double> value) =>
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
internal static partial class EvalHarness
{
    /// <summary>
    /// The refusal sentence <see cref="PromptTemplateEngine"/> tells the model to
    /// reply with when the context does not contain the answer.
    /// </summary>
    public const string AbstentionMarker = OfflineExtractiveChatClient.AbstentionMarker;

    /// <summary>The composition recorded in the run identity.</summary>
    public const string Composition = "eval-runner: in-memory dense retrieval, offline hashing embeddings, RagPipeline";

    /// <summary>The outcome thresholds a case must meet to pass.</summary>
    public static readonly OutcomePolicy Policy = new();

    /// <summary>Run the default eval set (<see cref="EvalSetLoader.LoadDefault"/>).</summary>
    public static Task<EvalRunReport> RunAsync(EvalClients clients, CancellationToken cancellationToken = default) =>
        RunAsync(clients, EvalSetLoader.LoadDefault(), recorder: null, cancellationToken);

    /// <summary>
    /// Run <paramref name="evalSet"/>, already loaded and checked against its
    /// manifest, handing every case to <paramref name="recorder"/> as it finishes
    /// (an in-memory recorder when none is given).
    /// </summary>
    public static async Task<EvalRunReport> RunAsync(
        EvalClients clients,
        EvalSet evalSet,
        IEvalResultRecorder? recorder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(evalSet);
        var chunks = EvalCorpus.BuildChunks();
        var cases = evalSet.Cases;
        const int k = EvalCorpus.K;

        var embeddingService = new EmbeddingService(
            new HashingEmbeddingGenerator(),
            embeddingModel: HashingEmbeddingGenerator.ModelId,
            dimensions: HashingEmbeddingGenerator.Dimensions,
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
        // A verdict the judge cannot be held to is a judge error, never half credit.
        var answerJudge = new GenerationEvaluator(clients.Judge) { RejectUnparsableVerdicts = true };

        var started = DateTimeOffset.UtcNow;
        var identity = new EvalRunIdentity(
            RunId: "eval-" + started.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N")[..8],
            GoldSetName: evalSet.Name,
            GoldSetSha256: evalSet.Manifest.JsonlSha256,
            CorpusFingerprint: EvalCorpus.CorpusFingerprint(chunks),
            K: k,
            Generator: clients.GeneratorName,
            Judge: clients.JudgeName,
            Composition: Composition,
            IndexGeneration: null,
            PromptTemplateVersion: null,
            StartedUtc: started);

        var owned = recorder is null ? new InMemoryEvalResultRecorder() : null;
        var sink = recorder ?? owned!;
        try
        {
            await sink.BeginAsync(identity, cancellationToken).ConfigureAwait(false);
            var retrievalSamples = new List<(GoldenItem Gold, IReadOnlyList<RetrievalResult> Hits)>(cases.Count);
            foreach (var c in cases)
            {
                var clock = Stopwatch.StartNew();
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

                var record = await AnswerAsync(c, hit, support, pipeline, answerJudge, cancellationToken)
                    .ConfigureAwait(false);
                await sink.RecordAsync(record with { Latency = clock.Elapsed }, cancellationToken).ConfigureAwait(false);
            }

            var run = await sink.CompleteAsync(cancellationToken).ConfigureAwait(false);
            return new EvalRunReport(run, chunks.Count, RetrievalEvaluator.Evaluate(retrievalSamples, k));
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<EvalCaseRecord> AnswerAsync(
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
            return Record(c, hit, referenceSupport, AnswerKind.Failed, answerText: null, sources: [],
                faithfulness: 0, correctness: 0, numbersConsistent: true, citesGold: false, assessment: null,
                judgeFailure: null) with
            { Error = ex.GetType().Name + ": " + ex.Message };
        }

        var kind = Classify(response.Answer);
        if (kind != AnswerKind.Answered)
        {
            // Abstaining is the correct answer to an unanswerable case, and only to one.
            double abstentionCorrectness = c.ExpectAbstain && kind == AnswerKind.Abstained ? 1.0 : 0.0;
            return Record(c, hit, referenceSupport, kind, response.Answer, response.Sources,
                faithfulness: 0, abstentionCorrectness, numbersConsistent: true, citesGold: false, assessment: null,
                judgeFailure: null) with
            { ReferenceF1 = abstentionCorrectness };
        }

        FaithfulnessAssessment? assessment = null;
        Exception? judgeFailure = null;
        try
        {
            assessment = await judge
                .AssessAsync(c.Gold.Query, response.Answer, response.Sources, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            judgeFailure = ex;
        }
        var citesGold = CitedSources(response.Answer)
            .Where(n => n >= 1 && n <= response.Sources.Count)
            .Any(n => c.Gold.ExpectedDocumentIds.Contains(response.Sources[n - 1].Chunk.DocumentId));
        double faithfulness = assessment?.FaithfulnessScore ?? 0;
        if (c.ExpectAbstain)
        {
            // An answer to a question the corpus cannot answer is wrong, however fluent.
            return Record(c, hit, referenceSupport, kind, response.Answer, response.Sources,
                faithfulness, correctness: 0, numbersConsistent: true, citesGold, assessment, judgeFailure)
                with
            { Contradictions = [] };
        }
        var correctness = ReferenceCorrectness.Assess(response.Answer, c.ReferenceAnswer);
        return Record(c, hit, referenceSupport, kind, response.Answer, response.Sources,
            faithfulness, correctness.Score, correctness.NumbersConsistent, citesGold, assessment, judgeFailure)
            with
        { ReferenceF1 = correctness.TokenF1, Contradictions = correctness.Contradictions };
    }

    private static EvalCaseRecord Record(
        EvalCase c,
        bool hit,
        double referenceSupport,
        AnswerKind kind,
        string? answerText,
        IReadOnlyList<RetrievalResult> sources,
        double faithfulness,
        double correctness,
        bool numbersConsistent,
        bool citesGold,
        FaithfulnessAssessment? assessment,
        Exception? judgeFailure)
    {
        var outcome = CaseOutcomeClassifier.Classify(
            kind, c.ExpectAbstain, numbersConsistent, assessment, correctness, judgeFailure, Policy);
        return new EvalCaseRecord(
            c.Id, c.Gold.Query, c.ExpectAbstain, outcome, kind, hit, faithfulness, correctness, referenceSupport,
            numbersConsistent, citesGold,
            SourceChunkIds: [.. sources.Select(s => s.Chunk.ChunkId)],
            Evidence: [.. sources.Select(s => s.ToEvidence())],
            AnswerText: answerText,
            JudgeError: judgeFailure is null ? null : judgeFailure.GetType().Name + ": " + judgeFailure.Message,
            Error: null,
            Latency: TimeSpan.Zero)
        {
            SupportedClaims = assessment?.SupportedClaims ?? 0,
            PartiallySupportedClaims = assessment?.PartiallySupportedClaims ?? 0,
            NotSupportedClaims = assessment?.NotSupportedClaims ?? 0,
        };
    }

    /// <summary>Classify a pipeline answer as answered, abstained or empty.</summary>
    public static AnswerKind Classify(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return AnswerKind.Empty;
        }
        var trimmed = answer.Trim().Trim('"', '\'', ' ');
        return trimmed.StartsWith(AbstentionMarker.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            ? AnswerKind.Abstained
            : AnswerKind.Answered;
    }

    /// <summary>The 1-based source numbers cited as <c>[Source N]</c>, in order of first appearance.</summary>
    internal static IReadOnlyList<int> CitedSources(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var cited = new List<int>();
        foreach (Match m in CitationRegex().Matches(text))
        {
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (!cited.Contains(n))
            {
                cited.Add(n);
            }
        }
        return cited;
    }

    [GeneratedRegex(@"\[Source (\d{1,4})\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationRegex();
}
