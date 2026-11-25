using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Chunking;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Operations.Generations;
using SmartDocs.UnitTests.Generations;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// The eight reindex verbs over the generation lifecycle and the document lifecycle
/// (Ch25): a model migration is a new generation, built beside the active one and made
/// active by a compare-and-swap.
/// </summary>
public sealed class ReindexCommandsTests
{
    private static readonly GenerationLifecycleOptions ShortRetention = new() { RetentionPeriod = TimeSpan.FromHours(1) };

    [Fact]
    public async Task A_second_generation_is_built_beside_the_active_one_and_published_by_swapping_the_pointer()
    {
        var harness = new ReindexHarness();
        var g1 = await harness.PublishedAsync();

        var g2 = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec with { Reason = "re-chunk at 800" });
        var build = await harness.Commands.BuildAsync(g2.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));
        Assert.Equal(IndexGenerationState.Preparing, build.Generation.State);
        Assert.Equal(4, build.Backfill.Published);
        Assert.Equal(g1.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);   // readers still on g1

        var ready = await harness.Commands.ValidateAsync(g2.Id);
        Assert.Equal(IndexGenerationState.Ready, ready.State);
        Assert.Equal(4, ready.Validation!.ChunkCount);
        var published = await harness.Commands.PublishAsync(g2.Id);

        Assert.Equal(IndexGenerationState.Published, published.State);
        Assert.Equal(g2.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
        Assert.Equal(IndexGenerationState.Retired, (await harness.Generations.GetAsync(g1.Id))!.State);
        var rows = await harness.Provisioner.Open(published).SearchAsync(await ReindexFixtures.Embedder().EmbedQueryAsync("vacation remote parental stock"), 100);
        Assert.All(rows, r => Assert.Equal(g2.Id, r.Chunk.Metadata.IndexGeneration));
    }

    [Fact]
    public async Task Publish_and_rollback_broadcast_the_active_generation_and_every_document_publish()
    {
        var harness = new ReindexHarness(options: new GenerationLifecycleOptions { RetentionPeriod = TimeSpan.FromHours(1) });
        var bus = new SmartDocs.Performance.Caching.InProcessCacheInvalidationBus();
        var messages = new List<SmartDocs.Performance.Caching.CacheInvalidationMessage>();
        using var listener = bus.Subscribe((m, _) => { messages.Add(m); return ValueTask.CompletedTask; });
        var publisher = new SmartDocs.Performance.Caching.CacheInvalidationPublisher(bus, "reindex");
        var commands = new ReindexCommands(harness.Lifecycle, harness.Generations, harness.Pointer, harness.Provisioner, harness.Documents,
            _ => ReindexFixtures.Embedder(),
            new ReindexOptions
            {
                Observers = [publisher],
                GenerationActivated = (active, ct) => publisher.OnGenerationActivatedAsync(active.Id, ct),
            },
            harness.Time);

        var g1 = await commands.DiscoverAsync(ReindexFixtures.Spec);
        await commands.BuildAsync(g1.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));
        await commands.ValidateAsync(g1.Id);
        await commands.PublishAsync(g1.Id);
        var g2 = await commands.DiscoverAsync(ReindexFixtures.Spec with { Reason = "second" });
        await commands.BuildAsync(g2.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));
        await commands.ValidateAsync(g2.Id);
        await commands.PublishAsync(g2.Id);
        await commands.RollbackAsync();

        var generations = messages.Where(m => m.Kind == SmartDocs.Performance.Caching.CacheInvalidationKind.GenerationActivated).Select(m => m.GenerationId);
        Assert.Equal([g1.Id, g2.Id, g1.Id], generations);
        Assert.Equal(ReindexFixtures.Corpus.Length * 2,
            messages.Count(m => m.Kind == SmartDocs.Performance.Caching.CacheInvalidationKind.DocumentPublished));
        Assert.All(messages, m => Assert.Equal("reindex", m.Origin));
    }

    [Fact]
    public async Task Build_refuses_an_embedder_that_does_not_match_the_spec_before_creating_the_index()
    {
        var harness = new ReindexHarness();
        var spec = ReindexFixtures.Spec with { Embedding = new EmbeddingProfile("text-embedding-3-large", 3072, "cosine") };
        var discovered = await harness.Commands.DiscoverAsync(spec);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Commands.BuildAsync(discovered.Id, ReindexFixtures.Source(ReindexFixtures.Corpus)));

        Assert.Contains("text-embedding-3-large/3072", ex.Message, StringComparison.Ordinal);
        Assert.Equal(IndexGenerationState.Discovered, (await harness.Generations.GetAsync(discovered.Id))!.State);
        Assert.Throws<InvalidOperationException>(() => harness.Provisioner.Open(discovered));
    }

    [Fact]
    public async Task Building_a_preparing_generation_again_resumes_and_re_embeds_nothing_already_published()
    {
        var harness = new ReindexHarness();
        var discovered = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec);
        await harness.Commands.BuildAsync(discovered.Id, ReindexFixtures.Source(ReindexFixtures.Corpus[..2]));

        var resumed = await harness.Commands.BuildAsync(discovered.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));

        Assert.Equal(2, resumed.Backfill.Unchanged);
        Assert.Equal(2, resumed.Backfill.Published);
        Assert.Equal(0, resumed.Backfill.Stale);
    }

    [Fact]
    public async Task Rollback_without_an_id_returns_to_the_generation_retired_last()
    {
        var harness = new ReindexHarness();
        var g1 = await harness.PublishedAsync();
        var g2 = await harness.PublishedAsync();

        var restored = await harness.Commands.RollbackAsync();

        Assert.Equal(g1.Id, restored.Id);
        Assert.Equal(g1.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
        Assert.Equal(IndexGenerationState.Retired, (await harness.Generations.GetAsync(g2.Id))!.State);
    }

    [Fact]
    public async Task Retire_takes_a_ready_generation_out_of_the_release_path_and_never_the_active_one()
    {
        var harness = new ReindexHarness();
        var g1 = await harness.PublishedAsync();
        var g2 = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec);
        await harness.Commands.BuildAsync(g2.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));

        await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Commands.RetireAsync(g2.Id));   // still Preparing
        await harness.Commands.ValidateAsync(g2.Id);
        var retired = await harness.Commands.RetireAsync(g2.Id);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Commands.RetireAsync(g1.Id));

        Assert.Equal(IndexGenerationState.Retired, retired.State);
        Assert.Contains("active generation", refused.Message, StringComparison.Ordinal);
        Assert.Equal(g1.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Commands.RollbackAsync());   // g2 was never published
    }

    [Fact]
    public async Task Collect_waits_for_the_retention_period_and_then_drops_the_retired_index()
    {
        var harness = new ReindexHarness(options: ShortRetention);
        var g1 = await harness.PublishedAsync();
        await harness.PublishedAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Commands.CollectAsync(g1.Id));
        harness.Time.Advance(TimeSpan.FromHours(2));
        var collected = await harness.Commands.CollectAsync(g1.Id);

        Assert.Equal(IndexGenerationState.Collected, collected.State);
        Assert.Throws<InvalidOperationException>(() => harness.Provisioner.Open(g1));
    }

    [Fact]
    public async Task Status_names_the_pointer_and_stars_the_active_generation()
    {
        var harness = new ReindexHarness();
        var g1 = await harness.PublishedAsync();
        var g2 = await harness.PublishedAsync();

        var lines = (await harness.Commands.StatusAsync()).Describe();

        Assert.Equal($"active: {g2.Id} -> docs__{g2.Id} (pointer revision 2)", lines[0]);
        Assert.StartsWith($"  {g1.Id}  Retired  ", lines[1], StringComparison.Ordinal);
        Assert.StartsWith($"* {g2.Id}  Published", lines[2], StringComparison.Ordinal);
        Assert.Contains("bag-of-words-256/256  docs=4 chunks=4", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_generation_that_regresses_the_gold_set_fails_validation_and_never_reaches_the_pointer()
    {
        RetrievalEvaluationGate? gate = null;
        var harness = new ReindexHarness(gates: [new DeferredGate(() => gate!)]);
        gate = new RetrievalEvaluationGate(
            ReindexFixtures.GoldSet, _ => ReindexFixtures.Embedder(), harness.Documents,
            new RetrievalGateOptions { K = 3 },
            RetrievalEvaluationGate.RecordedMetricsOfActive(harness.Pointer, harness.Generations));
        var g1 = await harness.PublishedAsync();
        Assert.Equal(1.0, g1.Validation!.Metrics[RetrievalEvaluationGate.RecallMetric]);

        var g2 = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec);
        await harness.Commands.BuildAsync(g2.Id, ReindexFixtures.Source(ReindexFixtures.Corpus[..3]));   // a document lost in the build
        var failed = await harness.Commands.ValidateAsync(g2.Id);

        Assert.Equal(IndexGenerationState.Failed, failed.State);
        Assert.Contains(failed.Validation!.Problems, p => p.Contains("dropped 0.250", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidGenerationTransitionException>(() => harness.Commands.PublishAsync(g2.Id));
        Assert.Equal(g1.Id, (await harness.Pointer.ReadAsync())!.Value.GenerationId);
    }

    private sealed class DeferredGate(Func<IGenerationGate> resolve) : IGenerationGate
    {
        public ValueTask<GenerationValidationReport> EvaluateAsync(IndexGeneration generation, SmartDocs.Core.Abstractions.IVectorStore store, CancellationToken cancellationToken = default) =>
            resolve().EvaluateAsync(generation, store, cancellationToken);
    }

    [Fact]
    public async Task An_erasure_logged_while_a_generation_builds_is_applied_before_it_publishes()
    {
        var harness = new ReindexHarness();
        var discovered = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec);
        await harness.Commands.BuildAsync(discovered.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));
        await harness.Erasures.AppendAsync(new ErasureTombstone(0, "receipt-7", "default", "doc-02", [], harness.Time.GetUtcNow()));
        await harness.Commands.ValidateAsync(discovered.Id);

        var published = await harness.Commands.PublishAsync(discovered.Id);

        Assert.Contains("erasures re-applied: 1 document(s); after erasure: 3 document(s), 3 chunk(s)", published.History[^1].Reason, StringComparison.Ordinal);
        var texts = (await harness.Provisioner.Open(published).SearchAsync(await ReindexFixtures.Embedder().EmbedQueryAsync("vacation remote parental stock"), 100)).Select(r => r.Chunk.DocumentId);
        Assert.DoesNotContain("doc-02", texts);
    }

    private static readonly IndexGenerationSpec Recursive400 = ReindexFixtures.Spec with
    {
        ChunkerId = "recursive-400",
        Parsers = [new ParserIdentity("markdown-frontmatter", "2.0.0"), new ParserIdentity("plain-text", "1.0")],
    };

    [Fact]
    public async Task Build_chunks_with_the_spec_chunker_and_reads_with_the_spec_parsers()
    {
        var harness = new ReindexHarness();
        var discovered = await harness.Commands.DiscoverAsync(Recursive400);
        using var dir = new TempFolder();
        var sentence = "Employees accrue twenty paid vacation days per fiscal year and may carry five over. ";
        await File.WriteAllTextAsync(dir.File("vacation.md"), string.Concat(Enumerable.Repeat(sentence, 12)));
        await File.WriteAllTextAsync(dir.File("remote.txt"), "Remote work is allowed up to three days per week.");
        IChunker? usedChunker = null;
        IReadOnlyList<ParserIdentity>? usedParsers = null;

        var build = await harness.Commands.BuildAsync(discovered.Id, (chunker, parsers) =>
        {
            (usedChunker, usedParsers) = (chunker, parsers);
            return ReindexSources.FromDirectory(dir.Path, "default", chunker, parsers);
        });

        Assert.Equal(400, Assert.IsType<RecursiveCharacterChunker>(usedChunker).MaxChunkSize);
        Assert.Equal(Recursive400.Parsers, usedParsers);
        Assert.Equal(2, build.Backfill.Published);
        var rows = await harness.Provisioner.Open(build.Generation).SearchAsync(await ReindexFixtures.Embedder().EmbedQueryAsync("vacation days remote"), 100);
        var vacation = rows.Where(r => r.Chunk.DocumentId == "vacation").ToList();
        Assert.True(vacation.Count >= 3, $"recursive-400 must split the 1000-character file, got {vacation.Count} chunk(s)");
        Assert.All(vacation, r => Assert.True(r.Chunk.Text.Length <= 400));
        var markdown = await harness.Documents.GetAsync(new DocumentKey(discovered.Id, "default", "vacation"));
        var text = await harness.Documents.GetAsync(new DocumentKey(discovered.Id, "default", "remote"));
        Assert.Equal(new ParserIdentity("markdown-frontmatter", "2.0.0"), markdown!.Revisions[^1].Revision.Parser);
        Assert.Equal(new ParserIdentity("plain-text", "1.0"), text!.Revisions[^1].Revision.Parser);
    }

    [Fact]
    public async Task Build_refuses_an_unknown_chunker_id_before_creating_the_index()
    {
        var harness = new ReindexHarness();
        var discovered = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec with { ChunkerId = "semantic-magic" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Commands.BuildAsync(
            discovered.Id, (chunker, parsers) => ReindexFixtures.Source(ReindexFixtures.Corpus)));

        Assert.Contains("'semantic-magic'", ex.Message, StringComparison.Ordinal);
        Assert.Equal(IndexGenerationState.Discovered, (await harness.Generations.GetAsync(discovered.Id))!.State);
        Assert.Throws<InvalidOperationException>(() => harness.Provisioner.Open(discovered));
    }

    [Fact]
    public async Task Build_refuses_a_chunker_that_does_not_match_the_spec_before_creating_the_index()
    {
        var harness = new ReindexHarness();
        var commands = new ReindexCommands(harness.Lifecycle, harness.Generations, harness.Pointer, harness.Provisioner, harness.Documents,
            _ => ReindexFixtures.Embedder(), time: harness.Time, chunkerFor: _ => new RecursiveCharacterChunker());
        var discovered = await commands.DiscoverAsync(Recursive400);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => commands.BuildAsync(
            discovered.Id, (chunker, parsers) => ReindexFixtures.Source(ReindexFixtures.Corpus)));

        Assert.Equal($"Generation '{discovered.Id}' is specified for chunker recursive-400, but the chunker is recursive-800.", ex.Message);
        Assert.Equal(IndexGenerationState.Discovered, (await harness.Generations.GetAsync(discovered.Id))!.State);
    }
}
