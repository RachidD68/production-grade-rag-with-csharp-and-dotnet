using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Evaluation;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Operations.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// The release gate run while a generation validates (Ch25 and Ch23): gold-set retrieval
/// quality on the NEW generation, measured with <see cref="RetrievalEvaluator"/>.
/// </summary>
public sealed class ReindexGateTests
{
    private static IndexGeneration Generation(string id = "g-20261119-002", IndexGenerationSpec? spec = null) =>
        new(id, IndexGenerationState.Validating, "docs__" + id, spec ?? ReindexFixtures.Spec, 3, ReindexFixtures.Start, []);

    private static async Task<(InMemoryVectorStore Store, InMemoryDocumentRegistry Documents)> IndexedAsync(
        IndexGeneration generation, bool publish = true, params (string Id, string Text)[] corpus)
    {
        var store = new InMemoryVectorStore(generation.PhysicalIndexName);
        var documents = new InMemoryDocumentRegistry();
        var publication = new DocumentPublicationService(ReindexFixtures.Embedder(), store, documents, generation.Id);
        foreach (var (id, text) in corpus.Length == 0 ? ReindexFixtures.Corpus : corpus)
        {
            var source = ReindexFixtures.Document("default", id, text);
            var prepared = await publication.PrepareAsync(source.Revision, source.Chunks);
            Assert.True((await publication.ValidateAsync(prepared)).IsValid);
            if (publish)
            {
                await publication.PublishAsync(prepared);
            }
        }
        return (store, documents);
    }

    private static RetrievalEvaluationGate Gate(
        InMemoryDocumentRegistry documents,
        RetrievalGateOptions? options = null,
        IReadOnlyList<GoldenItem>? goldSet = null,
        Func<IndexGeneration, CancellationToken, ValueTask<IReadOnlyDictionary<string, double>?>>? baseline = null) =>
        new(goldSet ?? ReindexFixtures.GoldSet, _ => ReindexFixtures.Embedder(), documents, options, baseline);

    [Fact]
    public async Task A_generation_that_answers_the_gold_set_passes_and_records_its_metrics()
    {
        var generation = Generation();
        var (store, documents) = await IndexedAsync(generation);

        var report = await Gate(documents, new RetrievalGateOptions { K = 3, MinRecallAtK = 0.75 }).EvaluateAsync(generation, store);

        Assert.True(report.Passed, string.Join("; ", report.Problems));
        Assert.Equal(1.0, report.Metrics[RetrievalEvaluationGate.RecallMetric]);
        Assert.Equal(1.0, report.Metrics[RetrievalEvaluationGate.MrrMetric]);
        Assert.Equal(3, report.Metrics[RetrievalEvaluationGate.KMetric]);
        Assert.Equal(4, report.Metrics[RetrievalEvaluationGate.QueriesMetric]);
    }

    [Fact]
    public async Task Recall_below_the_minimum_fails_the_gate()
    {
        var generation = Generation();
        var (store, documents) = await IndexedAsync(generation, corpus: ReindexFixtures.Corpus[..2]);

        var report = await Gate(documents, new RetrievalGateOptions { K = 3, MinRecallAtK = 0.75 }).EvaluateAsync(generation, store);

        Assert.False(report.Passed);
        Assert.Contains(report.Problems, p => p.Contains("recall@3 0.500 is below the minimum 0.750", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rows_of_a_version_that_is_not_published_do_not_count_as_hits()
    {
        var generation = Generation();
        var (store, documents) = await IndexedAsync(generation, publish: false);

        var report = await Gate(documents, new RetrievalGateOptions { K = 3, MinRecallAtK = 0.75 }).EvaluateAsync(generation, store);

        Assert.False(report.Passed);
        Assert.Equal(0.0, report.Metrics[RetrievalEvaluationGate.RecallMetric]);
    }

    [Fact]
    public async Task An_embedder_that_does_not_match_the_generation_spec_fails_closed_without_searching()
    {
        var spec = ReindexFixtures.Spec with { Embedding = new EmbeddingProfile("text-embedding-3-large", 3072, "cosine") };
        var generation = Generation(spec: spec);
        var (store, documents) = await IndexedAsync(Generation());

        var report = await Gate(documents).EvaluateAsync(generation, store);

        Assert.False(report.Passed);
        Assert.Contains(report.Problems, p => p.Contains("text-embedding-3-large/3072", StringComparison.Ordinal));
        Assert.Empty(report.Metrics);
    }

    [Fact]
    public async Task A_gold_set_with_no_relevant_document_fails_the_gate()
    {
        var generation = Generation();
        var (store, documents) = await IndexedAsync(generation);
        GoldenItem[] unscored = [new("Anything?", new HashSet<string>(StringComparer.Ordinal))];

        var report = await Gate(documents, goldSet: unscored).EvaluateAsync(generation, store);

        Assert.False(report.Passed);
        Assert.Contains(report.Problems, p => p.Contains("no gold query", StringComparison.Ordinal));
        Assert.Equal(1, report.Metrics[RetrievalEvaluationGate.UnscoredMetric]);
    }

    [Fact]
    public async Task A_generation_that_regresses_against_the_active_baseline_fails()
    {
        var generation = Generation();
        var (store, documents) = await IndexedAsync(generation, corpus: ReindexFixtures.Corpus[..3]);
        IReadOnlyDictionary<string, double> active = new Dictionary<string, double>
        {
            [RetrievalEvaluationGate.KMetric] = 3,
            [RetrievalEvaluationGate.RecallMetric] = 1.0,
            [RetrievalEvaluationGate.MrrMetric] = 1.0,
        };

        var report = await Gate(documents, new RetrievalGateOptions { K = 3, MaxRecallDrop = 0.10 }, baseline: (_, _) => ValueTask.FromResult<IReadOnlyDictionary<string, double>?>(active))
            .EvaluateAsync(generation, store);

        Assert.False(report.Passed);
        Assert.Contains(report.Problems, p => p.Contains("recall@3 dropped 0.250 from the active generation's 1.000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_baseline_measured_at_another_k_is_refused_rather_than_compared()
    {
        var generation = Generation();
        var (store, documents) = await IndexedAsync(generation);
        IReadOnlyDictionary<string, double> active = new Dictionary<string, double>
        {
            [RetrievalEvaluationGate.KMetric] = 5,
            [RetrievalEvaluationGate.RecallMetric] = 1.0,
        };

        var report = await Gate(documents, new RetrievalGateOptions { K = 3 }, baseline: (_, _) => ValueTask.FromResult<IReadOnlyDictionary<string, double>?>(active))
            .EvaluateAsync(generation, store);

        Assert.False(report.Passed);
        Assert.Contains(report.Problems, p => p.Contains("measured at K=5", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_recorded_metrics_of_the_active_generation_are_the_baseline_of_the_next_one()
    {
        var harness = new ReindexHarness();
        var first = await harness.PublishedAsync();
        var withMetrics = await harness.Generations.TransitionAsync(
            first.Id, IndexGenerationState.Retired, first.Revision, "test: record metrics");
        withMetrics = await harness.Generations.TransitionAsync(
            first.Id, IndexGenerationState.Published, withMetrics.Revision, "test: record metrics",
            new GenerationValidationReport(true, 4, 4, [], new Dictionary<string, double> { [RetrievalEvaluationGate.RecallMetric] = 0.9 }));

        var baseline = RetrievalEvaluationGate.RecordedMetricsOfActive(harness.Pointer, harness.Generations);

        Assert.Equal(0.9, (await baseline(Generation("g-next"), default))![RetrievalEvaluationGate.RecallMetric]);
        Assert.Null(await baseline(withMetrics, default));   // a generation is never its own baseline
    }
}
