using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Operations;

public sealed class OperationsTests
{
    private static DocumentChunk Chunk(string id, string text)
    {
        var meta = new DocumentMetadata(id, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta);
    }

    [Fact]
    public void MinHashDeduplicator_collapses_near_duplicates()
    {
        var dedup = new MinHashDeduplicator(permutations: 128, threshold: 0.7, seed: 42);
        var input = new[]
        {
            Chunk("a", "Employees receive 20 paid vacation days per fiscal year accrued monthly."),
            Chunk("b", "Employees receive 20 paid vacation days per fiscal year accrued monthly!"),
            Chunk("c", "Sick leave is unlimited for employees in good standing."),
        };
        var unique = dedup.Deduplicate(input);

        Assert.Equal(2, unique.Count);
    }

    [Fact]
    public void DriftAdapter_recovers_known_rotation()
    {
        // Build a known 3-D rotation R (about the z-axis by 35°). Train the adapter
        // on pairs (v, R·v) for a spanning set of v, then a held-out query must map
        // through (the now-learned) R to within tolerance. This is the real
        // Orthogonal-Procrustes recovery the chapter claims, not an identity stub.
        const double Theta = 35.0 * Math.PI / 180.0;
        var c = (float)Math.Cos(Theta);
        var s = (float)Math.Sin(Theta);
        float[] Rotate(float[] v) =>
            [c * v[0] - s * v[1], s * v[0] + c * v[1], v[2]];

        float[][] basis =
        [
            [1f, 0f, 0f],
            [0f, 1f, 0f],
            [0f, 0f, 1f],
            [0.6f, -0.3f, 0.74f],
        ];
        var oldVectors = basis.Select(v => new ReadOnlyMemory<float>(v)).ToArray();
        var newVectors = basis.Select(v => new ReadOnlyMemory<float>(Rotate(v))).ToArray();

        var adapter = new DriftAdapter();
        adapter.Train(oldVectors, newVectors);

        // A held-out unit query (not in the training basis).
        var query = new float[] { 0.2f, 0.5f, 0.84f };
        var qNorm = MathF.Sqrt(query.Sum(x => x * x));
        for (int i = 0; i < query.Length; i++)
        {
            query[i] /= qNorm;
        }

        var mapped = adapter.Apply(query);

        var expected = Rotate(query);
        var eNorm = MathF.Sqrt(expected.Sum(x => x * x));
        for (int i = 0; i < expected.Length; i++)
        {
            expected[i] /= eNorm;
        }

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(expected[i], mapped[i], precision: 3);
        }
    }

    [Fact]
    public void DriftAdapter_trained_on_identical_pairs_is_near_identity()
    {
        // old == new ⇒ the optimal rotation is the identity, so Apply returns the
        // (unit-normalized) input direction unchanged.
        var adapter = new DriftAdapter();
        float[][] basis = [[1f, 0f, 0f], [0f, 1f, 0f], [0f, 0f, 1f]];
        var vectors = basis.Select(v => new ReadOnlyMemory<float>(v)).ToArray();
        adapter.Train(vectors, vectors);

        var input = new float[] { 0.5f, 0.5f, MathF.Sqrt(0.5f) };
        var n = MathF.Sqrt(input.Sum(x => x * x));
        for (int i = 0; i < input.Length; i++)
        {
            input[i] /= n;
        }

        var mapped = adapter.Apply(input);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(input[i], mapped[i], precision: 3);
        }
    }

    [Fact]
    public void DriftAdapter_rejects_dimension_mismatch()
    {
        var adapter = new DriftAdapter();
        Assert.Throws<ArgumentException>(() => adapter.Train(
            [new ReadOnlyMemory<float>([1f, 0f, 0f])],
            [new ReadOnlyMemory<float>([1f, 0f])])); // new is 2-D, old is 3-D
    }

    [Fact]
    public void DriftAdapter_rejects_fewer_pairs_than_dimensions()
    {
        // Two pairs in 3-D leave the rotation unidentified on the third axis: any
        // spin about it fits the training data perfectly. Train must refuse rather
        // than return one arbitrary solution among infinitely many.
        var adapter = new DriftAdapter();
        float[][] pairs = [[1f, 0f, 0f], [0f, 1f, 0f]];
        var vectors = pairs.Select(v => new ReadOnlyMemory<float>(v)).ToArray();

        var ex = Assert.Throws<ArgumentException>(() => adapter.Train(vectors, vectors));
        Assert.Contains("pairs", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DriftAdapter_rejects_rank_deficient_pairs()
    {
        // Enough pairs (4 >= 3) but all in the z = 0 plane: rank(AᵀB) = 2 < 3, so the
        // map is still unidentified out of that plane. Counting pairs is not enough;
        // the guard must check the effective rank.
        var adapter = new DriftAdapter();
        float[][] pairs = [[1f, 0f, 0f], [0f, 1f, 0f], [0.6f, 0.8f, 0f], [-0.8f, 0.6f, 0f]];
        var vectors = pairs.Select(v => new ReadOnlyMemory<float>(v)).ToArray();

        var ex = Assert.Throws<ArgumentException>(() => adapter.Train(vectors, vectors));
        Assert.Contains("rank", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DriftAdapter_enforces_minimum_pairs_per_dimension()
    {
        // 4 independent pairs in 3-D satisfy the mathematical floor (d) but not a
        // practical floor of 2·d = 6 pairs.
        var adapter = new DriftAdapter(minimumPairsPerDimension: 2);
        float[][] pairs = [[1f, 0f, 0f], [0f, 1f, 0f], [0f, 0f, 1f], [0.6f, -0.3f, 0.74f]];
        var vectors = pairs.Select(v => new ReadOnlyMemory<float>(v)).ToArray();

        var ex = Assert.Throws<ArgumentException>(() => adapter.Train(vectors, vectors));
        Assert.Contains("6", ex.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => new DriftAdapter(minimumPairsPerDimension: 0));
    }

    [Fact]
    public void DriftAdapter_fit_report_is_exact_for_a_pure_rotation()
    {
        var rotate = Rotation3D(35.0);
        float[][] basis = [[1f, 0f, 0f], [0f, 1f, 0f], [0f, 0f, 1f], [0.6f, -0.3f, 0.74f]];
        var adapter = new DriftAdapter();

        var fit = adapter.Train(
            basis.Select(v => new ReadOnlyMemory<float>(v)).ToArray(),
            basis.Select(v => new ReadOnlyMemory<float>(rotate(v))).ToArray());

        Assert.Same(fit, adapter.TrainingFit);
        Assert.Equal(4, fit.PairCount);
        Assert.Equal(3, fit.Dimension);
        Assert.Equal(3, fit.EffectiveRank);
        Assert.True(fit.RelativeResidual < 1e-5, $"residual {fit.RelativeResidual}");
        Assert.True(fit.MeanCosine > 0.99999, $"mean cosine {fit.MeanCosine}");
        Assert.True(fit.MinCosine > 0.99999, $"min cosine {fit.MinCosine}");
    }

    [Fact]
    public void DriftAdapter_evaluate_exposes_a_poor_held_out_fit()
    {
        // Train on a pure 35° rotation, then measure on held-out pairs produced by a
        // DIFFERENT map (a reflection of the z axis). The training fit is perfect; the
        // held-out report must show the mismatch instead of inheriting that perfection.
        var rotate = Rotation3D(35.0);
        float[][] train = [[1f, 0f, 0f], [0f, 1f, 0f], [0f, 0f, 1f], [0.6f, -0.3f, 0.74f]];
        var adapter = new DriftAdapter();
        var trainingFit = adapter.Train(
            train.Select(v => new ReadOnlyMemory<float>(v)).ToArray(),
            train.Select(v => new ReadOnlyMemory<float>(rotate(v))).ToArray());

        float[][] heldOut = [[0.2f, 0.5f, 0.84f], [0.7f, 0.1f, 0.7f]];
        float[] Other(float[] v)
        {
            var r = rotate(v);
            return [r[0], r[1], -r[2]];
        }

        var heldOutFit = adapter.Evaluate(
            heldOut.Select(v => new ReadOnlyMemory<float>(v)).ToArray(),
            heldOut.Select(v => new ReadOnlyMemory<float>(Other(v))).ToArray());

        Assert.Equal(2, heldOutFit.PairCount);
        Assert.True(heldOutFit.RelativeResidual > 0.5, $"held-out residual {heldOutFit.RelativeResidual}");
        Assert.True(heldOutFit.MeanCosine < trainingFit.MeanCosine - 0.3, $"held-out cosine {heldOutFit.MeanCosine}");
    }

    [Fact]
    public void DriftAdapter_apply_inverse_maps_new_space_back_to_old()
    {
        // Query-side mode: a new-model vector mapped back must land on the old-model
        // vector of the same text, and Apply/ApplyInverse must round-trip.
        var rotate = Rotation3D(35.0);
        float[][] basis = [[1f, 0f, 0f], [0f, 1f, 0f], [0f, 0f, 1f]];
        var adapter = new DriftAdapter();
        adapter.Train(
            basis.Select(v => new ReadOnlyMemory<float>(v)).ToArray(),
            basis.Select(v => new ReadOnlyMemory<float>(rotate(v))).ToArray());

        var old = new float[] { 0.48f, 0.6f, 0.64f }; // unit length
        var back = adapter.ApplyInverse(rotate(old));
        var roundTrip = adapter.ApplyInverse(adapter.Apply(old));
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(old[i], back[i], precision: 4);
            Assert.Equal(old[i], roundTrip[i], precision: 4);
        }
    }

    [Fact]
    public void DriftAdapter_evaluate_before_train_throws()
    {
        var adapter = new DriftAdapter();
        ReadOnlyMemory<float>[] v = [new([1f, 0f, 0f])];
        Assert.Throws<InvalidOperationException>(() => adapter.Evaluate(v, v));
        Assert.Throws<InvalidOperationException>(() => adapter.ApplyInverse(v[0]));
    }

    private static Func<float[], float[]> Rotation3D(double degrees)
    {
        double theta = degrees * Math.PI / 180.0;
        var c = (float)Math.Cos(theta);
        var s = (float)Math.Sin(theta);
        return v => [c * v[0] - s * v[1], s * v[0] + c * v[1], v[2]];
    }

    [Fact]
    public async Task BackfillScheduler_reembeds_only_old_model_chunks()
    {
        var store = new InMemoryVectorStore();
        var embedder = new StubEmbeddingService("v2");

        // Mixed cohort: two chunks on the old model, one already on the new model.
        var candidates = new[]
        {
            new EmbeddedChunk(Chunk("a", "alpha"), new ReadOnlyMemory<float>([1f, 0f]), "v1"),
            new EmbeddedChunk(Chunk("b", "bravo"), new ReadOnlyMemory<float>([0f, 1f]), "v1"),
            new EmbeddedChunk(Chunk("c", "charlie"), new ReadOnlyMemory<float>([1f, 1f]), "v2"),
        };

        var scheduler = new BackfillScheduler(embedder, store, backoff: _ => TimeSpan.Zero);
        var progress = await scheduler.RunAsync(
            ToAsync(candidates),
            new BackfillOptions(OldModel: "v1", BatchSize: 1));

        Assert.Equal(2, progress.Total);          // only the two v1 chunks are candidates
        Assert.Equal(2, progress.Processed);
        Assert.True(progress.Done);
        Assert.Equal(["a#0", "b#0"], embedder.Embedded.OrderBy(x => x)); // c (v2) never touched
    }

    [Fact]
    public async Task BackfillScheduler_resume_skips_completed_chunks()
    {
        var store = new InMemoryVectorStore();
        var embedder = new StubEmbeddingService("v2");
        var candidates = new[]
        {
            new EmbeddedChunk(Chunk("a", "alpha"), new ReadOnlyMemory<float>([1f, 0f]), "v1"),
            new EmbeddedChunk(Chunk("b", "bravo"), new ReadOnlyMemory<float>([0f, 1f]), "v1"),
        };

        // Resume with a#0 already done.
        var resume = new BackfillProgress(["a#0"]);
        var scheduler = new BackfillScheduler(embedder, store, backoff: _ => TimeSpan.Zero);
        var progress = await scheduler.RunAsync(
            ToAsync(candidates),
            new BackfillOptions(OldModel: "v1", BatchSize: 10),
            resume);

        Assert.Equal(2, progress.Total);
        Assert.True(progress.Done);
        Assert.Equal(["b#0"], embedder.Embedded); // a#0 skipped; only b#0 re-embedded
    }

    // --- BackfillScheduler on generations: the backfill builds a NEW generation through
    // the document lifecycle (prepare -> validate -> publish inside that generation). The
    // cutover is the generation pointer swap, never an in-place overwrite of live rows.

    private static BackfillDocument SourceDocument(string tenant, string id, string text, long sequence = 1)
    {
        var parser = new ParserIdentity("markdown-frontmatter", "2.0.0");
        var sha = ContentHash.Sha256Hex(text);
        var revision = new DocumentRevision(
            tenant, id, sequence, RevisionFingerprint.VersionOf(sha, parser, tenant, null, "Internal"),
            sha, $"file:///{id}.md", parser, null, "Internal", new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero));
        var meta = new DocumentMetadata(id, "hr", "HR", "Paris", "Internal", "Policy", 2026, "author", new DateOnly(2026, 1, 1), "Title " + id);
        return new BackfillDocument(revision, [new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta)]);
    }

    private static async IAsyncEnumerable<BackfillDocument> ToAsync(IEnumerable<BackfillDocument> items)
    {
        foreach (var item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }

    [Fact]
    public async Task BackfillScheduler_on_a_generation_publishes_every_document_into_that_generation_only()
    {
        var store = new InMemoryVectorStore("docs__g2");
        var registry = new InMemoryDocumentRegistry();
        var target = new DocumentPublicationService(new StubEmbeddingService("v2"), store, registry, "g2");
        var scheduler = new BackfillScheduler(target, backoff: _ => TimeSpan.Zero);

        var report = await scheduler.RunAsync(
            ToAsync([SourceDocument("tenant-a", "doc-1", "alpha"), SourceDocument("tenant-a", "doc-2", "bravo")]),
            new GenerationBackfillOptions(BatchSize: 1));

        Assert.Equal("g2", report.IndexGeneration);
        Assert.Equal(2, report.Total);
        Assert.Equal(2, report.Published);
        Assert.Equal(0, report.Rejected);
        var record = await registry.GetAsync(new DocumentKey("g2", "tenant-a", "doc-1"));
        Assert.NotNull(record!.PublishedVersion);
        var rows = await store.SearchAsync(new ReadOnlyMemory<float>([1f, 1f]), 10);
        Assert.All(rows, r => Assert.Equal("g2", r.Chunk.Metadata.IndexGeneration));
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public async Task BackfillScheduler_on_a_generation_resumes_and_counts_an_unchanged_revision_as_a_no_op()
    {
        var store = new InMemoryVectorStore("docs__g2");
        var registry = new InMemoryDocumentRegistry();
        var embedder = new StubEmbeddingService("v2");
        var target = new DocumentPublicationService(embedder, store, registry, "g2");
        var scheduler = new BackfillScheduler(target, backoff: _ => TimeSpan.Zero);
        BackfillDocument[] source = [SourceDocument("tenant-a", "doc-1", "alpha"), SourceDocument("tenant-a", "doc-2", "bravo")];

        var progress = new BackfillProgress(["tenant-a/doc-1"]);
        var first = await scheduler.RunAsync(ToAsync(source), new GenerationBackfillOptions(), progress);
        Assert.Equal(1, first.Published);
        Assert.Equal(["doc-2#0"], embedder.Embedded);   // doc-1 skipped by the cursor
        Assert.True(progress.Done);

        // A second run with a newer sequence and the same content: nothing is embedded again.
        embedder.Embedded.Clear();
        var again = await scheduler.RunAsync(ToAsync([SourceDocument("tenant-a", "doc-2", "bravo", sequence: 2)]), new GenerationBackfillOptions());
        Assert.Equal(1, again.Unchanged);
        Assert.Empty(embedder.Embedded);
    }

    [Fact]
    public async Task BackfillScheduler_shadow_mode_on_a_generation_publishes_nothing_when_one_document_fails()
    {
        var store = new InMemoryVectorStore("docs__g2");
        var registry = new InMemoryDocumentRegistry();
        var embedder = new StubEmbeddingService("v2") { FailOn = "doc-2#0" };
        var target = new DocumentPublicationService(embedder, store, registry, "g2");
        var scheduler = new BackfillScheduler(target, backoff: _ => TimeSpan.Zero);

        await Assert.ThrowsAsync<HttpRequestException>(() => scheduler.RunAsync(
            ToAsync([SourceDocument("tenant-a", "doc-1", "alpha"), SourceDocument("tenant-a", "doc-2", "bravo")]),
            new GenerationBackfillOptions(BackfillSchedule.ParallelShadowThenCutover, MaxRetries: 1)));

        var record = await registry.GetAsync(new DocumentKey("g2", "tenant-a", "doc-1"));
        Assert.Null(record!.PublishedVersion);   // prepared and validated, never published
    }

    [Fact]
    public async Task BackfillScheduler_built_for_a_generation_refuses_the_in_place_run()
    {
        var target = new DocumentPublicationService(new StubEmbeddingService("v2"), new InMemoryVectorStore(), new InMemoryDocumentRegistry(), "g2");
        var scheduler = new BackfillScheduler(target);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scheduler.RunAsync(
            ToAsync(Array.Empty<EmbeddedChunk>()), new BackfillOptions("v1")));
    }

    private static async IAsyncEnumerable<EmbeddedChunk> ToAsync(IEnumerable<EmbeddedChunk> items)
    {
        foreach (var item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }

    /// <summary>A deterministic, offline embedding service that records what it embedded.</summary>
    private sealed class StubEmbeddingService : IEmbeddingService
    {
        public StubEmbeddingService(string model) => EmbeddingModel = model;

        public List<string> Embedded { get; } = [];
        public string EmbeddingModel { get; }
        public int Dimensions => 2;

        /// <summary>A chunk id whose embedding always fails (a provider outage for that input).</summary>
        public string? FailOn { get; init; }

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
        {
            if (string.Equals(chunk.ChunkId, FailOn, StringComparison.Ordinal))
            {
                throw new HttpRequestException("simulated embedding outage");
            }
            Embedded.Add(chunk.ChunkId);
            return Task.FromResult(new EmbeddedChunk(chunk, new ReadOnlyMemory<float>([1f, 1f]), EmbeddingModel));
        }

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReadOnlyMemory<float>([1f, 1f]));

        public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
            IAsyncEnumerable<DocumentChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in chunks.WithCancellation(cancellationToken))
            {
                yield return await EmbedAsync(chunk, cancellationToken);
            }
        }
    }

    [Fact]
    public async Task GdprDeletionPipeline_erases_vector_and_graph_from_the_inventory_then_audits()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(new[]
        {
            new EmbeddedChunk(Chunk("a", "to be removed"), new ReadOnlyMemory<float>([1f, 0f]), "stub"),
        });

        var inventory = new InMemorySubjectDataInventory();
        inventory.AddSourceDocument("subject-1", "a");
        inventory.AddGraphEntity("subject-1", "entity-acme");
        var graph = new HashSet<string>(StringComparer.Ordinal) { "entity-acme" };

        DeletionAuditEntry? logged = null;
        var pipeline = new GdprDeletionPipeline(
            [
                new VectorStoreErasureStore(store, inventory, new ReadOnlyMemory<float>([1f, 0f])),
                KeyedErasureStore.ForGraph(inventory,
                    (id, _) => Task.FromResult(graph.Contains(id)),
                    (id, _) => { graph.Remove(id); return Task.CompletedTask; }),
            ],
            entry => { logged = entry; });

        var entry = await pipeline.RunAsync(new ErasureRequest(
            "req-1", "subject-1", "dpo@contoso.com", DateTimeOffset.UtcNow));

        Assert.Equal("subject-1", entry.SubjectId);
        Assert.True(entry.Complete);
        Assert.Equal([1, 1], entry.Stores.Select(s => s.RecordsErased ?? 0));
        Assert.Empty(graph);
        Assert.NotNull(logged);
        Assert.Equal("dpo@contoso.com", logged.RequestedBy);
        // Vector store no longer returns the deleted chunk.
        var hits = await store.SearchAsync(new ReadOnlyMemory<float>([1f, 0f]), topK: 5);
        Assert.Empty(hits);
    }
}
