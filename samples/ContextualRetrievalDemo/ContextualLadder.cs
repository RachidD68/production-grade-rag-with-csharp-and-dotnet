using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Offline;
using SmartDocs.Evaluation;
using SmartDocs.Evaluation.Runs;
using SmartDocs.Ingestion.Chunking;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Reranking;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.VectorStores;

namespace RagInDotNet.Samples.ContextualRetrievalDemo;

/// <summary>Which contextualizer (and reranker) the ladder uses.</summary>
internal enum ContextualizerMode
{
    /// <summary>Deterministic stand-ins: the document-header proxy and a lexical cross-encoder.</summary>
    Offline,

    /// <summary><c>ContextualChunker</c> and <c>LlmRerank</c> over the configured chat client.</summary>
    Configured,
}

/// <summary>How to run the ladder.</summary>
internal sealed record LadderOptions
{
    public ContextualizerMode Mode { get; init; } = ContextualizerMode.Offline;

    /// <summary>The chat client for <see cref="ContextualizerMode.Configured"/>.</summary>
    public IChatClient? Chat { get; init; }

    /// <summary>Names the configured model in the run identity and the report.</summary>
    public string? ChatLabel { get; init; }

    /// <summary>When set, one JSONL run record per rung and the markdown report are written here.</summary>
    public string? OutputDirectory { get; init; }

    /// <summary>Stamps the run identities and times each case. Tests pass a frozen clock.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Candidates each retriever returns before fusion, and that the reranker sees.</summary>
    public int CandidateCount { get; init; } = 20;
}

/// <summary>One measured rung.</summary>
/// <param name="Number">1 to 4.</param>
/// <param name="Key">File-name key, such as <c>contextual-hybrid</c>.</param>
/// <param name="Label">What the rung adds, with every stand-in labelled.</param>
/// <param name="IndexedChunks">The chunk texts this rung indexes.</param>
/// <param name="Metrics">Passage Recall@5, MRR and nDCG@5 (<see cref="PassageMetrics"/>).</param>
/// <param name="Hits">Cases whose relevant section is in the top 5.</param>
/// <param name="RecallInterval">Wilson 95% interval of passage Recall@5 (one passage per case, so a proportion).</param>
/// <param name="Run">The run record, one case per gold question.</param>
/// <param name="VersusPrevious">The paired comparison against the previous rung; null for rung 1.</param>
/// <param name="RecordPath">The JSONL run record, when an output directory was given.</param>
internal sealed record LadderRung(
    int Number,
    string Key,
    string Label,
    IReadOnlyList<DocumentChunk> IndexedChunks,
    RetrievalMetrics Metrics,
    int Hits,
    ConfidenceInterval RecallInterval,
    EvalRunRecord Run,
    PairedComparison? VersusPrevious,
    string? RecordPath);

/// <summary>The four rungs and their report.</summary>
internal sealed record LadderReport(string Title, ContextualizerMode Mode, LadderManifest Manifest, int DocumentCount, int ChunkCount, IReadOnlyList<LadderRung> Rungs)
{
    /// <summary>The report as a markdown table, with no timestamps, so two runs print the same text.</summary>
    public string ToMarkdown()
    {
        var ic = CultureInfo.InvariantCulture;
        var md = new StringBuilder();
        md.Append("## ").Append(Title).Append("\n\n");
        md.Append(ic, $"Corpus: {ChunkCount} chunks of {DocumentCount} synthetic Contoso policies ({Manifest.CorpusFingerprint}). ");
        md.Append(ic, $"Gold set: {Manifest.Name}, {Manifest.CaseCount} cases, one relevant section each ({Manifest.JsonlSha256}). K = {Manifest.K}.\n\n");
        md.Append("| Rung | Configuration | Passage Recall@5 | Wilson 95% CI | MRR | nDCG@5 | Failure rate | vs previous rung: fixed / broken (McNemar p) |\n");
        md.Append("|---|---|---|---|---|---|---|---|\n");
        var baseFailure = 1 - Rungs[0].Metrics.RecallAtK;
        foreach (var rung in Rungs)
        {
            var m = rung.Metrics;
            var failure = 1 - m.RecallAtK;
            var failureText = rung.Number == 1 || baseFailure == 0
                ? string.Create(ic, $"{failure * 100:F1}%")
                : string.Create(ic, $"{failure * 100:F1}% ({(failure - baseFailure) / baseFailure * 100:+0.0;-0.0;0.0}% vs rung 1)");
            var versus = rung.VersusPrevious is { } p
                ? string.Create(ic, $"{p.HitFlips.BaselineFailCandidatePass} / {p.HitFlips.BaselinePassCandidateFail} (p = {p.HitFlips.PValue:F3})")
                : "—";
            md.Append(ic, $"| {rung.Number} | {rung.Label} | {m.RecallAtK:F3} ({rung.Hits}/{m.QueryCount}) | ");
            md.Append(ic, $"[{rung.RecallInterval.Lower:F3}, {rung.RecallInterval.Upper:F3}] | {m.Mrr:F3} | {m.NdcgAtK:F3} | {failureText} | {versus} |\n");
        }
        md.Append('\n');
        md.Append("Failure rate is 1 − passage Recall@5, the quantity whose reduction Anthropic reports. ");
        md.Append("A hit is the relevant section (document id and section path) among the top 5 chunks. ");
        md.Append("The run records hold retrieval only: no answer is generated or judged.\n");
        return md.ToString();
    }
}

/// <summary>
/// Runs the four rungs of the contextual-retrieval ladder over the ladder data
/// and measures each with <see cref="PassageMetrics"/>:
/// 1. plain chunks, dense; 2. contextual embeddings; 3. plus contextual BM25
/// fused with RRF (k = 60); 4. plus rerank.
/// </summary>
internal static class ContextualLadder
{
    /// <summary>The report title in offline mode.</summary>
    public const string OfflineTitle =
        "SmartDocs measurement (offline proxy), not a reproduction of Anthropic's 35 / 49 / 67 % result.";

    private const string Generator = "none (retrieval only)";
    private const string Judge = "passage-qrels";

    public static async Task<LadderReport> RunAsync(LadderDataSet data, LadderOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CandidateCount, LadderDataSet.K);
        bool configured = options.Mode == ContextualizerMode.Configured;
        if (configured && options.Chat is null)
        {
            throw new ArgumentException("Configured mode needs a chat client.", nameof(options));
        }
        var chatLabel = options.ChatLabel ?? "the configured chat client";
        if (options.OutputDirectory is { } outDir)
        {
            Directory.CreateDirectory(outDir);
        }

        var plainChunks = data.PlainChunks;
        IChunker contextualizer = configured
            ? new ContextualChunker(LadderDataSet.CreatePlainChunker(), options.Chat!)
            : new DocumentHeaderContextualizer(LadderDataSet.CreatePlainChunker());
        var contextualChunks = await LadderDataSet.ChunkAllAsync(contextualizer, data.Documents, cancellationToken).ConfigureAwait(false);

        var plainDense = await DenseOverAsync(plainChunks, cancellationToken).ConfigureAwait(false);
        var contextualDense = await DenseOverAsync(contextualChunks, cancellationToken).ConfigureAwait(false);
        var contextualSparse = new SparseRetriever();
        contextualSparse.Index(contextualChunks);
        var rrf = new RrfMerger(k: 60);
        IReranker reranker = configured ? new LlmRerank(options.Chat!) : new OnnxCrossEncoderReranker(new LexicalCrossEncoderModel());
        int candidates = options.CandidateCount;
        int k = LadderDataSet.K;

        async Task<IReadOnlyList<RetrievalResult>> HybridAsync(string query, int topK, CancellationToken ct) =>
            rrf.Merge(
                await contextualDense.RetrieveAsync(query, candidates, ct).ConfigureAwait(false),
                await contextualSparse.RetrieveAsync(query, candidates, ct).ConfigureAwait(false),
                topK);

        var rungs = new (string Key, string Label, IReadOnlyList<DocumentChunk> Chunks, Func<string, CancellationToken, Task<IReadOnlyList<RetrievalResult>>> Retrieve)[]
        {
            ("plain-dense",
                "Plain chunks, dense (offline bag-of-words hashing embedder)",
                plainChunks,
                (q, ct) => plainDense.RetrieveAsync(q, k, ct)),
            ("contextual-dense",
                configured
                    ? $"Contextual embeddings: ContextualChunker context written by {chatLabel}"
                    : "Contextual embeddings: document title + section path prepended (offline proxy for an LLM-written context)",
                contextualChunks,
                (q, ct) => contextualDense.RetrieveAsync(q, k, ct)),
            ("contextual-hybrid",
                "+ contextual BM25 (SparseRetriever), fused with RRF (k = 60)",
                contextualChunks,
                (q, ct) => HybridAsync(q, k, ct)),
            ("contextual-hybrid-rerank",
                configured
                    ? string.Create(CultureInfo.InvariantCulture, $"+ rerank of the top {candidates}: {reranker.Implementation} over {chatLabel}")
                    : string.Create(CultureInfo.InvariantCulture, $"+ rerank of the top {candidates}: lexical-overlap scorer (offline stand-in for a cross-encoder)"),
                contextualChunks,
                async (q, ct) => await reranker.RerankAsync(q, await HybridAsync(q, candidates, ct).ConfigureAwait(false), k, ct).ConfigureAwait(false)),
        };

        var plainById = plainChunks.ToDictionary(c => c.ChunkId, StringComparer.Ordinal);
        var results = new List<LadderRung>(rungs.Length);
        for (int i = 0; i < rungs.Length; i++)
        {
            var (key, label, chunks, retrieve) = rungs[i];
            var identity = new EvalRunIdentity(
                RunId: $"{data.Manifest.Name}/rung-{i + 1}-{key}",
                GoldSetName: data.Manifest.Name,
                GoldSetSha256: data.GoldSetSha256,
                CorpusFingerprint: data.CorpusFingerprint,
                K: k,
                Generator: Generator,
                Judge: Judge,
                Composition: label,
                IndexGeneration: null,
                PromptTemplateVersion: configured && i > 0 ? "contextual-chunker" : null,
                StartedUtc: options.Clock.GetUtcNow());

            string? recordPath = options.OutputDirectory is { } dir
                ? Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"rung-{i + 1}-{key}.jsonl"))
                : null;
            IEvalResultRecorder recorder = recordPath is null ? new InMemoryEvalResultRecorder() : new JsonlEvalResultRecorder(recordPath);
            var measured = new List<(IReadOnlyList<RetrievalResult> Hits, IReadOnlyList<PassageQrel> Relevant)>(data.Cases.Count);
            EvalRunRecord run;
            await using (recorder.ConfigureAwait(false))
            {
                await recorder.BeginAsync(identity, cancellationToken).ConfigureAwait(false);
                foreach (var gold in data.Cases)
                {
                    long started = options.Clock.GetTimestamp();
                    var hits = await retrieve(gold.Question, cancellationToken).ConfigureAwait(false);
                    var latency = options.Clock.GetElapsedTime(started);
                    var top = hits.Take(k).ToList();
                    measured.Add((top, gold.RelevantPassages));
                    bool hit = PassageMetrics.Compute([(top, gold.RelevantPassages)], k).RecallAtK > 0;
                    await recorder.RecordAsync(CaseRecord(gold, top, hit, latency, plainById), cancellationToken).ConfigureAwait(false);
                }
                run = await recorder.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }

            var metrics = PassageMetrics.Compute(measured, k);
            int hitCount = run.Cases.Count(c => c.Hit);
            results.Add(new LadderRung(
                i + 1, key, label, chunks, metrics, hitCount,
                StatisticalSignificance.WilsonInterval(hitCount, run.Cases.Count),
                run,
                i == 0 ? null : PairedComparer.Compare(results[i - 1].Run, run),
                recordPath));
        }

        var title = configured
            ? $"SmartDocs measurement (configured client: {chatLabel}), not a reproduction of Anthropic's 35 / 49 / 67 % result."
            : OfflineTitle;
        var report = new LadderReport(title, options.Mode, data.Manifest, data.Documents.Count, plainChunks.Count, results);
        if (options.OutputDirectory is { } reportDir)
        {
            await File.WriteAllTextAsync(Path.Combine(reportDir, "ladder-report.md"), report.ToMarkdown(), LadderCorpusTemplate.Utf8, cancellationToken)
                .ConfigureAwait(false);
        }
        return report;
    }

    private static async Task<DenseRetriever> DenseOverAsync(IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        var embeddings = new EmbeddingService(
            new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId, HashingEmbeddingGenerator.Dimensions,
            NullLogger<EmbeddingService>.Instance);
        var store = new InMemoryVectorStore("contextual-ladder");
        var embedded = new List<EmbeddedChunk>(chunks.Count);
        foreach (var chunk in chunks)
        {
            embedded.Add(await embeddings.EmbedAsync(chunk, cancellationToken).ConfigureAwait(false));
        }
        await store.UpsertAsync(embedded, cancellationToken).ConfigureAwait(false);
        return new DenseRetriever(embeddings, store);
    }

    private static EvalCaseRecord CaseRecord(
        LadderCaseLine gold, List<RetrievalResult> top, bool hit, TimeSpan latency,
        Dictionary<string, DocumentChunk> plainById) =>
        new(
            CaseId: gold.Id,
            Query: gold.Question,
            ExpectAbstain: false,
            // A retrieval-only run: a case passes when its relevant section is in the top K.
            Outcome: hit ? CaseOutcome.Pass : CaseOutcome.Fail,
            Answer: top.Count > 0 ? AnswerKind.Answered : AnswerKind.Empty,
            Hit: hit,
            Faithfulness: 0,
            Correctness: 0,
            ReferenceSupport: 0,
            NumbersConsistent: true,
            CitesGold: hit,
            SourceChunkIds: [.. top.Select(r => r.Chunk.ChunkId)],
            // Evidence names the source slice, so its hash is over the original text, not the added context.
            Evidence: [.. top.Select(r => (plainById.TryGetValue(r.Chunk.ChunkId, out var plain) ? plain : r.Chunk).ToEvidence())],
            AnswerText: null,
            JudgeError: null,
            Error: null,
            Latency: latency);
}
