using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Evaluation;

namespace SmartDocs.Operations.Generations;

/// <summary>Thresholds of a <see cref="RetrievalEvaluationGate"/>.</summary>
public sealed record RetrievalGateOptions
{
    /// <summary>Chunk slots inspected per gold query (the K of recall@K). Default 5.</summary>
    public int K { get; init; } = 5;

    /// <summary>The lowest acceptable mean recall@K. Default 0 (no absolute floor).</summary>
    public double MinRecallAtK { get; init; }

    /// <summary>The lowest acceptable mean reciprocal rank. Default 0 (no absolute floor).</summary>
    public double MinMrr { get; init; }

    /// <summary>How far recall@K may fall below the baseline's. Default 0: no regression.</summary>
    public double MaxRecallDrop { get; init; }

    /// <summary>How far MRR may fall below the baseline's. Default 0: no regression.</summary>
    public double MaxMrrDrop { get; init; }

    /// <summary>
    /// When set, only hits of this tenant count (a gold set is written for one tenant's
    /// corpus). <see langword="null"/> counts every tenant's hits.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>How many hits are fetched per slot before unpublished rows are dropped. Default 4.</summary>
    public int OverFetch { get; init; } = 4;
}

/// <summary>
/// The Ch25 release gate over the Ch23 retrieval metrics: an <see cref="IGenerationGate"/>
/// that runs a gold set against the NEW generation's physical index with
/// <see cref="RetrievalEvaluator"/> and passes only when recall@K and MRR clear their floors
/// and do not regress against a baseline (by default the metrics the active generation
/// recorded when it was validated).
/// </summary>
/// <remarks>
/// <para>
/// <b>Fail closed.</b> The query embedder must be the generation's model and dimensions;
/// otherwise the gate fails without searching, because a score across two vector spaces
/// means nothing. A gold set with no scored query fails. With a document registry, only
/// rows of the version the registry publishes in that generation count as hits, so
/// prepared or superseded rows cannot lift the score; rows without a tenant stamp are
/// dropped too.
/// </para>
/// <para>
/// <b>Baseline.</b> The metrics are recorded in <see cref="GenerationValidationReport.Metrics"/>
/// under <see cref="RecallMetric"/>, <see cref="MrrMetric"/> and the others, so the
/// generation that publishes becomes the next build's baseline
/// (<see cref="RecordedMetricsOfActive"/>). A baseline measured at another K is refused
/// rather than compared. The comparison assumes the same gold set: change the gold set and
/// the first build after it should run without a baseline.
/// </para>
/// </remarks>
public sealed class RetrievalEvaluationGate : IGenerationGate
{
    /// <summary>Metric key: mean recall@K.</summary>
    public const string RecallMetric = "retrieval.recall_at_k";

    /// <summary>Metric key: mean precision@K.</summary>
    public const string PrecisionMetric = "retrieval.precision_at_k";

    /// <summary>Metric key: mean reciprocal rank.</summary>
    public const string MrrMetric = "retrieval.mrr";

    /// <summary>Metric key: mean nDCG@K.</summary>
    public const string NdcgMetric = "retrieval.ndcg_at_k";

    /// <summary>Metric key: the K the metrics were measured at.</summary>
    public const string KMetric = "retrieval.k";

    /// <summary>Metric key: the number of scored gold queries.</summary>
    public const string QueriesMetric = "retrieval.queries";

    /// <summary>Metric key: the number of gold queries with no relevant document (not averaged).</summary>
    public const string UnscoredMetric = "retrieval.unscored";

    private const double Tolerance = 1e-9;

    private readonly IReadOnlyList<GoldenItem> _goldSet;
    private readonly Func<IndexGeneration, IEmbeddingService> _embedderFor;
    private readonly IDocumentRegistryReader? _documents;
    private readonly RetrievalGateOptions _options;
    private readonly Func<IndexGeneration, CancellationToken, ValueTask<IReadOnlyDictionary<string, double>?>>? _baseline;

    /// <summary>Create the gate.</summary>
    /// <param name="goldSet">The labelled queries (document ids as the relevance key).</param>
    /// <param name="embedderFor">The query embedder of a generation (its own model).</param>
    /// <param name="documents">
    /// The document registry, to count only published rows. <see langword="null"/> counts
    /// every row of the index (a store written outside the publication service).
    /// </param>
    /// <param name="options">K and thresholds.</param>
    /// <param name="baseline">
    /// The metrics to compare with, or <see langword="null"/> for none; see
    /// <see cref="RecordedMetricsOfActive"/>.
    /// </param>
    public RetrievalEvaluationGate(
        IReadOnlyList<GoldenItem> goldSet,
        Func<IndexGeneration, IEmbeddingService> embedderFor,
        IDocumentRegistryReader? documents = null,
        RetrievalGateOptions? options = null,
        Func<IndexGeneration, CancellationToken, ValueTask<IReadOnlyDictionary<string, double>?>>? baseline = null)
    {
        ArgumentNullException.ThrowIfNull(goldSet);
        ArgumentNullException.ThrowIfNull(embedderFor);
        _goldSet = goldSet;
        _embedderFor = embedderFor;
        _documents = documents;
        _options = options ?? new RetrievalGateOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.K, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.OverFetch, nameof(options));
        _baseline = baseline;
    }

    /// <summary>
    /// A baseline source: the metrics the active generation recorded at validation, or
    /// <see langword="null"/> when the pointer is unset, names the candidate itself, or
    /// names a generation with no recorded metrics (one seeded outside the lifecycle).
    /// </summary>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name",
        Justification = "'pointer' is the active-generation pointer of the contracts design, not a native pointer.")]
    public static Func<IndexGeneration, CancellationToken, ValueTask<IReadOnlyDictionary<string, double>?>> RecordedMetricsOfActive(
        IActiveGenerationPointer pointer, IIndexGenerationRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(pointer);
        ArgumentNullException.ThrowIfNull(registry);
        return async (candidate, cancellationToken) =>
        {
            var active = await pointer.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (active is not { } current || string.Equals(current.GenerationId, candidate.Id, StringComparison.Ordinal))
            {
                return null;
            }
            var generation = await registry.GetAsync(current.GenerationId, cancellationToken).ConfigureAwait(false);
            return generation?.Validation?.Metrics is { Count: > 0 } metrics ? metrics : null;
        };
    }

    /// <inheritdoc />
    public async ValueTask<GenerationValidationReport> EvaluateAsync(IndexGeneration generation, IVectorStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(store);

        var embedder = _embedderFor(generation);
        var profile = generation.Spec.Embedding;
        if (!string.Equals(embedder.EmbeddingModel, profile.ModelId, StringComparison.Ordinal) || embedder.Dimensions != profile.Dimensions)
        {
            return Fail(
                $"retrieval gate: the query embedder is {embedder.EmbeddingModel}/{embedder.Dimensions} but generation '{generation.Id}' is {profile.ModelId}/{profile.Dimensions}; nothing was measured.");
        }

        var k = _options.K;
        var samples = new List<(GoldenItem Gold, IReadOnlyList<RetrievalResult> Hits)>(_goldSet.Count);
        foreach (var gold in _goldSet)
        {
            var vector = await embedder.EmbedQueryAsync(gold.Query, cancellationToken).ConfigureAwait(false);
            var hits = await store.SearchAsync(vector, k * _options.OverFetch, cancellationToken: cancellationToken).ConfigureAwait(false);
            samples.Add((gold, await CountableAsync(generation.Id, hits, cancellationToken).ConfigureAwait(false)));
        }

        var measured = RetrievalEvaluator.Evaluate(samples, k);
        var metrics = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [RecallMetric] = measured.RecallAtK,
            [PrecisionMetric] = measured.PrecisionAtK,
            [MrrMetric] = measured.Mrr,
            [NdcgMetric] = measured.NdcgAtK,
            [KMetric] = k,
            [QueriesMetric] = measured.QueryCount,
            [UnscoredMetric] = measured.UnscoredQueries,
        };

        List<string> problems = [];
        if (measured.QueryCount == 0)
        {
            problems.Add($"retrieval gate: no gold query has a relevant document ({measured.UnscoredQueries} unscored); nothing was measured.");
        }
        if (measured.RecallAtK + Tolerance < _options.MinRecallAtK)
        {
            problems.Add($"retrieval gate: recall@{k} {F(measured.RecallAtK)} is below the minimum {F(_options.MinRecallAtK)}.");
        }
        if (measured.Mrr + Tolerance < _options.MinMrr)
        {
            problems.Add($"retrieval gate: MRR {F(measured.Mrr)} is below the minimum {F(_options.MinMrr)}.");
        }
        if (_baseline is not null
            && await _baseline(generation, cancellationToken).ConfigureAwait(false) is { } baseline)
        {
            CompareWithBaseline(baseline, measured, problems);
        }

        return new GenerationValidationReport(problems.Count == 0, 0, 0, problems, metrics);
    }

    private void CompareWithBaseline(IReadOnlyDictionary<string, double> baseline, RetrievalMetrics measured, List<string> problems)
    {
        var k = _options.K;
        if (baseline.TryGetValue(KMetric, out var baselineK) && Math.Abs(baselineK - k) > Tolerance)
        {
            problems.Add($"retrieval gate: the baseline was measured at K={F0(baselineK)}, this gate uses K={k}; the two cannot be compared.");
            return;
        }
        if (baseline.TryGetValue(RecallMetric, out var recall) && recall - measured.RecallAtK > _options.MaxRecallDrop + Tolerance)
        {
            problems.Add($"retrieval gate: recall@{k} dropped {F(recall - measured.RecallAtK)} from the active generation's {F(recall)} (allowed {F(_options.MaxRecallDrop)}).");
        }
        if (baseline.TryGetValue(MrrMetric, out var mrr) && mrr - measured.Mrr > _options.MaxMrrDrop + Tolerance)
        {
            problems.Add($"retrieval gate: MRR dropped {F(mrr - measured.Mrr)} from the active generation's {F(mrr)} (allowed {F(_options.MaxMrrDrop)}).");
        }
    }

    // Keep the hits a reader of this generation could see: the published version of a
    // stamped row (and the gate's tenant, when set). Then the first K slots.
    private async Task<IReadOnlyList<RetrievalResult>> CountableAsync(string generationId, IReadOnlyList<RetrievalResult> hits, CancellationToken cancellationToken)
    {
        IEnumerable<RetrievalResult> kept = hits;
        if (_options.TenantId is { } tenant)
        {
            kept = kept.Where(h => string.Equals(h.Chunk.Metadata.TenantId, tenant, StringComparison.Ordinal));
        }
        if (_documents is not null)
        {
            var stamped = kept.Where(h => h.Chunk.Metadata.TenantId is not null).ToList();
            var keys = stamped
                .Select(h => new DocumentKey(generationId, h.Chunk.Metadata.TenantId!, h.Chunk.DocumentId))
                .Distinct()
                .ToList();
            var published = keys.Count == 0
                ? new Dictionary<DocumentKey, string?>()
                : await _documents.GetPublishedVersionsAsync(keys, cancellationToken).ConfigureAwait(false);
            kept = stamped.Where(h =>
                published.TryGetValue(new DocumentKey(generationId, h.Chunk.Metadata.TenantId!, h.Chunk.DocumentId), out var version)
                && version is not null
                && string.Equals(version, h.Chunk.Metadata.DocumentVersion, StringComparison.Ordinal));
        }
        return [.. kept.Take(_options.K)];
    }

    private static GenerationValidationReport Fail(string problem) =>
        new(false, 0, 0, [problem], new Dictionary<string, double>(StringComparer.Ordinal));

    private static string F(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);

    private static string F0(double value) => value.ToString("0", CultureInfo.InvariantCulture);
}
