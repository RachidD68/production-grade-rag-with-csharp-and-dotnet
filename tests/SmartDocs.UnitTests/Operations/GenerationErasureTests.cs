using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;
using SmartDocs.UnitTests.Generations;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// Contracts design section 4.4 (4D): <see cref="GenerationAwareErasureStore"/> erases a
/// subject's documents in every generation that is not Collected, from the registry
/// manifests of every revision, tombstones them, logs one <see cref="ErasureTombstone"/>
/// per document, and reports the per-generation counts on the receipt.
/// </summary>
public sealed class GenerationErasureTests
{
    private const string Subject = "subject-4711";
    private const string Erased = "The medical leave of employee 4711 runs until March.";
    private const string ErasedV2 = "The medical leave of employee 4711 now runs until May.";
    private const string Kept = "Remote work is allowed two days a week.";

    private static InMemorySubjectDataInventory Inventory(string? tenant = "tenant-a", params string[] documents)
    {
        var inventory = new InMemorySubjectDataInventory();
        if (tenant is not null)
        {
            inventory.SetTenant(Subject, tenant);
        }
        foreach (var document in documents.Length == 0 ? ["doc-2"] : documents)
        {
            inventory.AddSourceDocument(Subject, document);
        }
        return inventory;
    }

    private static GenerationAwareErasureStore Store(LifecycleHarness harness, ISubjectDataInventory inventory) =>
        new(harness.Registry, harness.Provisioner, harness.Documents, harness.Erasures, inventory, GenerationFixtures.Vector, time: harness.Time);

    private static ErasureRequest Request(LifecycleHarness harness, string id = "req-1") =>
        new(id, Subject, "dpo@contoso.example", harness.Time.GetUtcNow());

    private static GdprDeletionPipeline Pipeline(IErasureStore store) => new([store], audit: _ => { });

    // g1 Retired (doc-2 v1), g2 Published (doc-2 v1 superseded by v2), g3 Ready (doc-2 v1).
    private static async Task<(IndexGeneration G1, IndexGeneration G2, IndexGeneration G3)> ThreeGenerationsAsync(LifecycleHarness harness)
    {
        var g1 = await harness.PublishedAsync(Kept, Erased);
        var (g2, store2) = await harness.PreparingAsync();
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store2, g2.Id, "tenant-a", "doc-1", Kept, harness.Time.GetUtcNow());
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store2, g2.Id, "tenant-a", "doc-2", Erased, harness.Time.GetUtcNow());
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store2, g2.Id, "tenant-a", "doc-2", ErasedV2, harness.Time.GetUtcNow(), sourceSequence: 2);
        await harness.Lifecycle.ValidateAsync(g2.Id);
        await harness.Lifecycle.PublishAsync(g2.Id, await harness.Pointer.ReadAsync());
        var g3 = await harness.ReadyAsync(Kept, Erased);
        return (await harness.GetAsync(g1.Id), await harness.GetAsync(g2.Id), g3);
    }

    [Fact]
    public async Task The_receipt_counts_span_the_retired_published_and_ready_generations()
    {
        var harness = new LifecycleHarness();
        var (g1, g2, g3) = await ThreeGenerationsAsync(harness);
        Assert.Equal(IndexGenerationState.Retired, g1.State);
        Assert.Equal(IndexGenerationState.Published, g2.State);
        Assert.Equal(IndexGenerationState.Ready, g3.State);

        var deletion = await Pipeline(Store(harness, Inventory())).RunAsync(Request(harness));

        Assert.True(deletion.Complete);
        var line = Assert.Single(deletion.Stores);
        Assert.Equal(GenerationAwareErasureStore.DefaultName, line.Name);
        Assert.Equal(4, line.RecordsErased);
        Assert.Equal(0, line.Remaining);
        Assert.Equal(
            [
                new GenerationErasureCount(g1.Id, IndexGenerationState.Retired, 1),
                new GenerationErasureCount(g2.Id, IndexGenerationState.Published, 2),
                new GenerationErasureCount(g3.Id, IndexGenerationState.Ready, 1),
            ],
            line.Generations);

        using var signer = EcdsaErasureReceiptSigner.Create("test-key");
        var generator = new ErasureReceiptGenerator(signer);
        var json = ErasureReceiptGenerator.ToJson(generator.Build(deletion));
        Assert.Contains("\"generations\"", json, StringComparison.Ordinal);
        Assert.Contains("\"Retired\"", json, StringComparison.Ordinal);
        var parsed = ErasureReceiptGenerator.FromJson(json);
        Assert.True(generator.Verify(parsed));
        Assert.Equal(line.Generations, parsed.Stores[0].Generations);
    }

    [Fact]
    public async Task A_superseded_revisions_rows_are_deleted_and_every_generation_loses_the_erased_text()
    {
        var harness = new LifecycleHarness();
        var (g1, g2, g3) = await ThreeGenerationsAsync(harness);
        Assert.Contains(Erased, await harness.TextsAsync(g2));   // the superseded v1 row is still stored

        await Pipeline(Store(harness, Inventory())).RunAsync(Request(harness));

        foreach (var generation in new[] { g1, g2, g3 })
        {
            Assert.Equal([Kept], await harness.TextsAsync(generation));
            var record = await harness.Documents.GetAsync(new DocumentKey(generation.Id, "tenant-a", "doc-2"));
            Assert.True(record!.Tombstoned);
            Assert.Null(record.PublishedVersion);
            Assert.All(record.Revisions, r => Assert.Equal(PublicationState.Collected, r.State));
        }
    }

    [Fact]
    public async Task One_tombstone_per_document_is_logged_under_the_request_id_and_a_rerun_adds_none()
    {
        var harness = new LifecycleHarness();
        await ThreeGenerationsAsync(harness);
        var pipeline = Pipeline(Store(harness, Inventory("tenant-a", "doc-2", "doc-9")));

        await pipeline.RunAsync(Request(harness, "req-42"));
        var rerun = await pipeline.RunAsync(Request(harness, "req-42"));

        Assert.True(rerun.Complete);
        List<ErasureTombstone> log = [];
        await foreach (var tombstone in harness.Erasures.ReadSinceAsync(0))
        {
            log.Add(tombstone);
        }
        Assert.Equal(["doc-2", "doc-9"], log.Select(t => t.DocumentId).Order(StringComparer.Ordinal));
        Assert.All(log, t =>
        {
            Assert.Equal("req-42", t.ReceiptId);
            Assert.Equal("tenant-a", t.TenantId);
            Assert.Empty(t.ChunkIds);
        });
    }

    [Fact]
    public async Task Rolling_back_to_the_retired_generation_after_the_erasure_does_not_resurrect_the_text()
    {
        var harness = new LifecycleHarness();
        var (g1, _, _) = await ThreeGenerationsAsync(harness);
        await Pipeline(Store(harness, Inventory())).RunAsync(Request(harness));

        var restored = await harness.Lifecycle.RollbackAsync(g1.Id, (await harness.Pointer.ReadAsync())!.Value);

        Assert.Equal([Kept], await harness.TextsAsync(restored));
    }

    [Fact]
    public async Task A_generation_still_preparing_that_writes_the_document_after_the_erasure_cannot_publish_it()
    {
        var harness = new LifecycleHarness();
        await harness.PublishedAsync(Kept, Erased);
        var (g2, store) = await harness.PreparingAsync();
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g2.Id, "tenant-a", "doc-1", Kept, harness.Time.GetUtcNow());

        await Pipeline(Store(harness, Inventory())).RunAsync(Request(harness));
        // The build reaches doc-2 after the erasure (its source was read before the purge).
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g2.Id, "tenant-a", "doc-2", Erased, harness.Time.GetUtcNow());
        await harness.Lifecycle.ValidateAsync(g2.Id);

        var published = await harness.Lifecycle.PublishAsync(g2.Id, await harness.Pointer.ReadAsync());

        Assert.Equal([Kept], await harness.TextsAsync(published));
    }

    [Fact]
    public async Task Another_tenants_document_with_the_same_id_is_never_touched()
    {
        var harness = new LifecycleHarness();
        var (g2, store) = await harness.PreparingAsync();
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g2.Id, "tenant-a", "doc-2", Erased, harness.Time.GetUtcNow());
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g2.Id, "tenant-b", "doc-2", Kept, harness.Time.GetUtcNow());
        await harness.Lifecycle.ValidateAsync(g2.Id);

        var deletion = await Pipeline(Store(harness, Inventory())).RunAsync(Request(harness));

        Assert.Equal(1, deletion.Stores[0].RecordsErased);
        Assert.Equal([Kept], await GenerationFixtures.TextsAsync(store));
        var other = await harness.Documents.GetAsync(new DocumentKey(g2.Id, "tenant-b", "doc-2"));
        Assert.False(other!.Tombstoned);
        Assert.NotNull(other.PublishedVersion);
    }

    [Fact]
    public async Task A_chunk_about_the_subject_in_someone_elses_document_is_erased_alone()
    {
        var harness = new LifecycleHarness();
        var (g1, store) = await harness.PreparingAsync();
        await GenerationFixtures.SeedDocumentAsync(harness.Documents, store, g1.Id, "tenant-a", "doc-5", "Team minutes", harness.Time.GetUtcNow(), chunkCount: 3);
        await harness.Lifecycle.ValidateAsync(g1.Id);
        var inventory = new InMemorySubjectDataInventory();
        inventory.SetTenant(Subject, "tenant-a");
        inventory.AddChunk(Subject, "doc-5#1", "doc-5");

        var deletion = await Pipeline(Store(harness, inventory)).RunAsync(Request(harness));

        Assert.Equal(1, deletion.Stores[0].RecordsErased);
        Assert.Equal(["Team minutes (part 0)", "Team minutes (part 2)"], (await GenerationFixtures.TextsAsync(store)).Order(StringComparer.Ordinal));
        var record = await harness.Documents.GetAsync(new DocumentKey(g1.Id, "tenant-a", "doc-5"));
        Assert.False(record!.Tombstoned);
        var tombstone = Assert.Single(await ToListAsync(harness.Erasures.ReadSinceAsync(0)));
        Assert.Equal(["doc-5#1"], tombstone.ChunkIds);
    }

    [Fact]
    public async Task Collected_and_discovered_generations_are_skipped()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync(Kept, Erased);
        await harness.PublishedAsync(Kept);
        harness.Time.Advance(TimeSpan.FromDays(2));
        await harness.Lifecycle.CollectAsync(g1.Id);
        var discovered = await harness.Lifecycle.DiscoverAsync(GenerationFixtures.Spec);

        var deletion = await Pipeline(Store(harness, Inventory())).RunAsync(Request(harness));

        Assert.True(deletion.Complete);
        Assert.DoesNotContain(deletion.Stores[0].Generations!, g => g.GenerationId == g1.Id || g.GenerationId == discovered.Id);
    }

    [Fact]
    public async Task A_subject_with_no_tenant_is_refused_and_leaves_the_run_incomplete()
    {
        var harness = new LifecycleHarness();
        await harness.PublishedAsync(Kept, Erased);

        var deletion = await Pipeline(Store(harness, Inventory(tenant: null))).RunAsync(Request(harness));

        Assert.False(deletion.Complete);
        Assert.False(deletion.Stores[0].Verified);
        Assert.Contains("tenant", deletion.Stores[0].Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await ToListAsync(harness.Erasures.ReadSinceAsync(0)));
    }

    [Fact]
    public async Task Count_remaining_reports_rows_that_came_back_in_any_generation()
    {
        var harness = new LifecycleHarness();
        var (_, _, g3) = await ThreeGenerationsAsync(harness);
        var store = Store(harness, Inventory());
        await store.EraseAsync(Subject);
        Assert.Equal(0, await store.CountRemainingAsync(Subject));

        await GenerationFixtures.SeedDocumentAsync(harness.Documents, harness.Provisioner.Open(g3), g3.Id, "tenant-a", "doc-2", Erased,
            harness.Time.GetUtcNow(), sourceSequence: 3);

        Assert.True(await store.CountRemainingAsync(Subject) > 0);
    }

    // A row written straight into the index, with no registry manifest behind it.
    private static EmbeddedChunk UnlistedRow(
        IndexGeneration generation, string tenantId, string documentId, int index, string text, float[]? vector = null)
    {
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Title " + documentId)
        {
            TenantId = tenantId,
            DocumentVersion = "v1",
            IndexGeneration = generation.Id,
        };
        var chunk = new DocumentChunk($"{documentId}#{index}", documentId, index, text, 0, text.Length, metadata);
        return new EmbeddedChunk(chunk, vector ?? GenerationFixtures.Vector, "hashing-256");
    }

    [Fact]
    public async Task Unlisted_rows_of_a_partial_document_that_fill_the_probe_page_do_not_hide_a_whole_documents_rows()
    {
        var harness = new LifecycleHarness();
        var (g1, index) = await harness.PreparingAsync();
        float[] farther = [0.5f, 0.5f, 0f];   // ranks below the probe vector's exact matches
        await index.UpsertAsync(
        [
            UnlistedRow(g1, "tenant-a", "doc-5", 0, Kept),
            UnlistedRow(g1, "tenant-a", "doc-5", 1, Kept),
            UnlistedRow(g1, "tenant-a", "doc-5", 2, Kept),
            UnlistedRow(g1, "tenant-a", "doc-2", 0, Erased, farther),
            UnlistedRow(g1, "tenant-a", "doc-2", 1, Erased, farther),
            UnlistedRow(g1, "tenant-a", "doc-2", 2, Erased, farther),
        ]);
        var inventory = Inventory("tenant-a", "doc-2");
        inventory.AddChunk(Subject, "doc-5#9", "doc-5");   // a chunk of doc-5 the index does not hold
        var store = new GenerationAwareErasureStore(
            harness.Registry, harness.Provisioner, harness.Documents, harness.Erasures, inventory, GenerationFixtures.Vector,
            pageSize: 2, time: harness.Time);

        Assert.True(await store.CountRemainingAsync(Subject) > 0);
        Assert.Equal(3, await store.EraseAsync(Subject));

        Assert.Equal(0, await store.CountRemainingAsync(Subject));
        Assert.Equal([Kept, Kept, Kept], await GenerationFixtures.TextsAsync(index));
    }

    [Fact]
    public async Task A_failed_generation_whose_open_fails_for_another_reason_fails_the_erasure()
    {
        var harness = new LifecycleHarness();
        await harness.PublishedAsync(Kept, Erased);
        var failed = await GenerationFixtures.DriveAsync(
            harness.Registry, await harness.Lifecycle.DiscoverAsync(GenerationFixtures.Spec), IndexGenerationState.Failed);
        var provisioner = new BrokenOpenProvisioner(harness.Provisioner, failed.Id);
        var store = new GenerationAwareErasureStore(
            harness.Registry, provisioner, harness.Documents, harness.Erasures, Inventory(), GenerationFixtures.Vector, time: harness.Time);

        var erase = await Assert.ThrowsAsync<InvalidOperationException>(() => store.EraseForReceiptAsync(Subject, "req-10"));
        Assert.Equal(BrokenOpenProvisioner.Message, erase.Message);
        var count = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CountRemainingAsync(Subject));
        Assert.Equal(BrokenOpenProvisioner.Message, count.Message);
    }

    [Fact]
    public async Task A_failed_generation_reported_absent_is_skipped_without_opening_it()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync(Kept, Erased);
        var failed = await GenerationFixtures.DriveAsync(
            harness.Registry, await harness.Lifecycle.DiscoverAsync(GenerationFixtures.Spec), IndexGenerationState.Failed);
        var provisioner = new ExistenceProvisioner(harness.Provisioner, failed.Id);
        var store = new GenerationAwareErasureStore(
            harness.Registry, provisioner, harness.Documents, harness.Erasures, Inventory(), GenerationFixtures.Vector, time: harness.Time);

        var counts = await store.EraseForReceiptAsync(Subject, "req-11");

        Assert.Equal(0, await store.CountRemainingAsync(Subject));
        Assert.Equal([Kept], await harness.TextsAsync(g1));
        var skipped = counts.Single(c => c.GenerationId == failed.Id);
        Assert.Equal(new GenerationErasureCount(failed.Id, IndexGenerationState.Failed, 0) { IndexAbsent = true }, skipped);
        Assert.Contains(failed.Id, provisioner.Asked);
        Assert.DoesNotContain(failed.Id, provisioner.Opened);
    }

    [Fact]
    public async Task The_in_memory_provisioner_reports_whether_a_generation_index_exists()
    {
        var harness = new LifecycleHarness();
        var discovered = await harness.Lifecycle.DiscoverAsync(GenerationFixtures.Spec);
        IGenerationIndexProvisioner provisioner = harness.Provisioner;

        Assert.False(await provisioner.ExistsAsync(discovered));
        var (preparing, _) = await harness.Lifecycle.BeginPreparingAsync(discovered.Id);
        Assert.True(await provisioner.ExistsAsync(preparing));
        await provisioner.DropAsync(preparing);
        Assert.False(await provisioner.ExistsAsync(preparing));
    }

    [Fact]
    public async Task Other_tenants_rows_that_fill_the_probe_page_do_not_hide_the_subjects_unlisted_row()
    {
        var harness = new LifecycleHarness();
        var (g1, index) = await harness.PreparingAsync();
        await index.UpsertAsync(
        [
            UnlistedRow(g1, "tenant-b", "doc-2", 0, Kept),
            UnlistedRow(g1, "tenant-b", "doc-2", 1, Kept),
            UnlistedRow(g1, "tenant-b", "doc-2", 2, Kept),
            UnlistedRow(g1, "tenant-a", "doc-2", 0, Erased),
        ]);
        var store = new GenerationAwareErasureStore(
            harness.Registry, harness.Provisioner, harness.Documents, harness.Erasures, Inventory(), GenerationFixtures.Vector,
            pageSize: 2, time: harness.Time);

        Assert.Equal(1, await store.CountRemainingAsync(Subject));
        Assert.Equal(1, await store.EraseAsync(Subject));

        Assert.Equal(0, await store.CountRemainingAsync(Subject));
        Assert.Equal([Kept, Kept, Kept], await GenerationFixtures.TextsAsync(index));
    }

    [Fact]
    public async Task A_failed_generation_without_an_index_is_skipped_and_reported()
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync(Kept, Erased);
        var failed = await GenerationFixtures.DriveAsync(
            harness.Registry, await harness.Lifecycle.DiscoverAsync(GenerationFixtures.Spec), IndexGenerationState.Failed);
        var store = Store(harness, Inventory());

        var counts = await store.EraseForReceiptAsync(Subject, "req-7");

        Assert.Equal(0, await store.CountRemainingAsync(Subject));
        Assert.Equal([Kept], await harness.TextsAsync(g1));
        Assert.Equal(new GenerationErasureCount(g1.Id, IndexGenerationState.Published, 1), counts.Single(c => c.GenerationId == g1.Id));
        var skipped = counts.Single(c => c.GenerationId == failed.Id);
        Assert.Equal(IndexGenerationState.Failed, skipped.State);
        Assert.Equal(0, skipped.RowsErased);
        Assert.True(skipped.IndexAbsent);
        Assert.Contains("\"indexAbsent\":true", System.Text.Json.JsonSerializer.Serialize(skipped), StringComparison.Ordinal);
        Assert.DoesNotContain("indexAbsent", System.Text.Json.JsonSerializer.Serialize(counts.Single(c => c.GenerationId == g1.Id)), StringComparison.Ordinal);
    }

    public static TheoryData<string> MissingIndexErrors => ["qdrant", "azure"];

    private static Exception MissingIndexError(string backend) => backend switch
    {
        "qdrant" => new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.NotFound, "Collection `g2` doesn't exist!")),
        "azure" => new Azure.RequestFailedException(404, "The index 'g2' was not found."),
        _ => throw new ArgumentOutOfRangeException(nameof(backend)),
    };

    [Theory]
    [MemberData(nameof(MissingIndexErrors))]
    public async Task A_failed_generation_whose_backend_reports_the_index_missing_is_skipped(string backend)
    {
        var harness = new LifecycleHarness();
        var g1 = await harness.PublishedAsync(Kept, Erased);
        var failed = await GenerationFixtures.DriveAsync(
            harness.Registry, await harness.Lifecycle.DiscoverAsync(GenerationFixtures.Spec), IndexGenerationState.Failed);
        var provisioner = new LazyOpenProvisioner(harness.Provisioner, () => MissingIndexError(backend));
        var store = new GenerationAwareErasureStore(
            harness.Registry, provisioner, harness.Documents, harness.Erasures, Inventory(), GenerationFixtures.Vector, time: harness.Time);

        var counts = await store.EraseForReceiptAsync(Subject, "req-8");

        Assert.Equal(0, await store.CountRemainingAsync(Subject));
        Assert.Equal([Kept], await harness.TextsAsync(g1));
        var skipped = counts.Single(c => c.GenerationId == failed.Id);
        Assert.Equal(0, skipped.RowsErased);
        Assert.True(skipped.IndexAbsent);
    }

    [Fact]
    public async Task A_failed_generation_whose_backend_fails_otherwise_still_fails_the_erasure()
    {
        var harness = new LifecycleHarness();
        await harness.PublishedAsync(Kept, Erased);
        await GenerationFixtures.DriveAsync(
            harness.Registry, await harness.Lifecycle.DiscoverAsync(GenerationFixtures.Spec), IndexGenerationState.Failed);
        var provisioner = new LazyOpenProvisioner(
            harness.Provisioner,
            () => new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, "connection refused")));
        var store = new GenerationAwareErasureStore(
            harness.Registry, provisioner, harness.Documents, harness.Erasures, Inventory(), GenerationFixtures.Vector, time: harness.Time);

        await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => store.EraseForReceiptAsync(Subject, "req-9"));
        await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => store.CountRemainingAsync(Subject));
    }

    // A real backend's Open makes no service call: it returns a handle even when the
    // physical index does not exist, and the store call fails later. This wrapper models
    // that for every generation the in-memory reference holds no index for.
    private sealed class LazyOpenProvisioner(IGenerationIndexProvisioner inner, Func<Exception> missing) : IGenerationIndexProvisioner
    {
        public Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(generation, cancellationToken);

        public IVectorStore Open(IndexGeneration generation)
        {
            try
            {
                return inner.Open(generation);
            }
            catch (InvalidOperationException)
            {
                return new MissingIndexStore(generation.PhysicalIndexName, missing);
            }
        }

        public Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
            inner.DropAsync(generation, cancellationToken);
    }

    // Open of one generation fails for a reason that has nothing to do with a missing
    // index; it does not answer ExistsAsync, so the erasure cannot tell either way.
    private sealed class BrokenOpenProvisioner(IGenerationIndexProvisioner inner, string brokenId) : IGenerationIndexProvisioner
    {
        public const string Message = "The index credentials could not be loaded.";

        public Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(generation, cancellationToken);

        public IVectorStore Open(IndexGeneration generation) =>
            generation.Id == brokenId ? throw new InvalidOperationException(Message) : inner.Open(generation);

        public Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
            inner.DropAsync(generation, cancellationToken);
    }

    // Reports one generation's index absent and records every question and every Open.
    private sealed class ExistenceProvisioner(IGenerationIndexProvisioner inner, string absentId) : IGenerationIndexProvisioner
    {
        public List<string> Asked { get; } = [];

        public List<string> Opened { get; } = [];

        public Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(generation, cancellationToken);

        public IVectorStore Open(IndexGeneration generation)
        {
            Opened.Add(generation.Id);
            return generation.Id == absentId
                ? new MissingIndexStore(generation.PhysicalIndexName, () => new InvalidOperationException("searched an absent index"))
                : inner.Open(generation);
        }

        public Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default) =>
            inner.DropAsync(generation, cancellationToken);

        public ValueTask<bool?> ExistsAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
        {
            Asked.Add(generation.Id);
            return generation.Id == absentId ? ValueTask.FromResult<bool?>(false) : inner.ExistsAsync(generation, cancellationToken);
        }
    }

    private sealed class MissingIndexStore(string name, Func<Exception> missing) : IVectorStore
    {
        public string CollectionName => name;

        public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => throw missing();

        public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) => throw missing();

        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
            ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default) =>
            throw missing();

        public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) => throw missing();

        public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default) => throw missing();
    }

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        List<T> items = [];
        await foreach (var item in source)
        {
            items.Add(item);
        }
        return items;
    }
}
