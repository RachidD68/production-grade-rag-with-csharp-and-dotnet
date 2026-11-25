using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Generations;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.UnitTests.Generations;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// A receipt is complete only when every registered store confirms the subject's data is
/// gone. A partial erasure (the subject's chunk inside someone else's document) is verified
/// by a scroll over every matching row when the store has one; over a search-only store, a
/// probe page full of other people's rows is inconclusive, never a silent "verified", and
/// the pipeline reports the run as partial with the failing and pending stores.
/// </summary>
public sealed class PartialErasureVerificationTests
{
    private const string Subject = "subject-4711";
    private const string Kept = "Remote work is allowed two days a week.";
    private const string Erased = "Employee 4711 asked for a standing desk.";
    private static readonly float[] Probe = [1f, 0f, 0f];
    private static readonly float[] Farther = [0.5f, 0.5f, 0f];   // ranks below every exact match

    // ----- single-index store ------------------------------------------------

    [Fact]
    public async Task A_search_only_store_whose_probe_page_is_full_of_other_rows_is_inconclusive_not_verified()
    {
        var inner = await SharedDocumentAsync();
        var store = new VectorStoreErasureStore(new SearchOnlyStore(inner), Inventory(), Probe, pageSize: 2);

        await store.EraseAsync(Subject);

        // The subject's row ranks below a full page of other rows: a search never reaches it.
        Assert.Contains(Erased, await TextsAsync(inner));
        var inconclusive = await Assert.ThrowsAsync<ErasureVerificationInconclusiveException>(() => store.CountRemainingAsync(Subject));
        Assert.Equal("vector-store", inconclusive.StoreName);
    }

    [Fact]
    public async Task A_scrolling_store_erases_and_verifies_the_row_beyond_the_probe_page()
    {
        var inner = await SharedDocumentAsync();
        var store = new VectorStoreErasureStore(inner, Inventory(), Probe, pageSize: 2);

        Assert.Equal(1, await store.CountRemainingAsync(Subject));
        Assert.Equal(1, await store.EraseAsync(Subject));

        Assert.Equal(0, await store.CountRemainingAsync(Subject));
        Assert.Equal([Kept, Kept, Kept], await TextsAsync(inner));
    }

    // ----- the pipeline and the receipt --------------------------------------

    [Fact]
    public async Task An_inconclusive_store_makes_the_run_partial_names_it_and_blocks_the_receipt()
    {
        var inner = await SharedDocumentAsync();
        var consents = new ConsentRegistry();
        var pipeline = new GdprDeletionPipeline(
            [new VectorStoreErasureStore(new SearchOnlyStore(inner), Inventory(), Probe, pageSize: 2), new ConsentLedgerErasureStore(consents)],
            audit: _ => { });

        var run = await pipeline.RunAsync(new ErasureRequest("req-1", Subject, "dpo@contoso.example", DateTimeOffset.UnixEpoch));

        Assert.False(run.Complete);
        Assert.Equal(ErasureCompletion.Partial, run.Status);
        Assert.Equal(["vector-store"], run.FailingStores);
        Assert.Equal(["consent-ledger"], run.PendingStores);   // Derived waits for Index to verify
        var line = run.Describe();
        Assert.StartsWith("partial", line, StringComparison.Ordinal);
        Assert.Contains("vector-store (ErasureVerificationInconclusiveException", line, StringComparison.Ordinal);
        Assert.Contains("pending: consent-ledger", line, StringComparison.Ordinal);

        using var signer = EcdsaErasureReceiptSigner.Create("test-key");
        var refused = Assert.Throws<InvalidOperationException>(() => new ErasureReceiptGenerator(signer).Build(run));
        Assert.Contains("partial", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_is_complete_only_when_every_registered_store_verifies()
    {
        var inner = await SharedDocumentAsync();
        var pipeline = new GdprDeletionPipeline(
            [new VectorStoreErasureStore(inner, Inventory(), Probe, pageSize: 2), new ConsentLedgerErasureStore(new ConsentRegistry())],
            audit: _ => { });

        var run = await pipeline.RunAsync(new ErasureRequest("req-2", Subject, "dpo@contoso.example", DateTimeOffset.UnixEpoch));

        Assert.True(run.Complete);
        Assert.Equal(ErasureCompletion.Complete, run.Status);
        Assert.Empty(run.FailingStores);
        Assert.Empty(run.PendingStores);
        Assert.Equal("complete (2 store(s) verified)", run.Describe());
    }

    [Fact]
    public async Task A_store_that_still_holds_records_is_listed_with_its_remaining_count()
    {
        var pipeline = new GdprDeletionPipeline([new StuckStore()], audit: _ => { });

        var run = await pipeline.RunAsync(new ErasureRequest("req-3", Subject, "dpo@contoso.example", DateTimeOffset.UnixEpoch));

        Assert.Equal(ErasureCompletion.Partial, run.Status);
        Assert.Equal("partial | failing: stuck (2 record(s) remain)", run.Describe());
    }

    // ----- index generations --------------------------------------------------

    [Fact]
    public async Task Generation_erasure_over_a_search_only_index_is_inconclusive_when_the_probe_page_is_full()
    {
        var harness = new LifecycleHarness();
        var (g1, index) = await harness.PreparingAsync();
        await index.UpsertAsync(SharedDocumentRows(g1));
        var store = new GenerationAwareErasureStore(
            harness.Registry, new SearchOnlyProvisioner(harness.Provisioner), harness.Documents, harness.Erasures, Inventory(), Probe,
            pageSize: 2, time: harness.Time);

        await store.EraseAsync(Subject);

        Assert.Contains(Erased, await TextsAsync(index));
        var inconclusive = await Assert.ThrowsAsync<ErasureVerificationInconclusiveException>(() => store.CountRemainingAsync(Subject));
        Assert.Equal(g1.Id, inconclusive.GenerationId);
    }

    [Fact]
    public async Task Generation_erasure_over_a_scrolling_index_reaches_the_row_beyond_the_probe_page()
    {
        var harness = new LifecycleHarness();
        var (g1, index) = await harness.PreparingAsync();
        await index.UpsertAsync(SharedDocumentRows(g1));
        var store = new GenerationAwareErasureStore(
            harness.Registry, harness.Provisioner, harness.Documents, harness.Erasures, Inventory(), Probe, pageSize: 2, time: harness.Time);

        Assert.Equal(1, await store.CountRemainingAsync(Subject));
        var counts = await store.EraseForReceiptAsync(Subject, "req-4");

        Assert.Equal(1, counts.Single(c => c.GenerationId == g1.Id).RowsErased);
        Assert.Equal(0, await store.CountRemainingAsync(Subject));
        Assert.Equal([Kept, Kept, Kept], await TextsAsync(index));
    }

    // doc-5 belongs to someone else: three of its rows rank first, and the subject's one
    // chunk in it (doc-5#3, listed in the inventory) ranks last.
    private static async Task<InMemoryVectorStore> SharedDocumentAsync()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(SharedDocumentRows(generation: null));
        return store;
    }

    private static List<EmbeddedChunk> SharedDocumentRows(IndexGeneration? generation) =>
    [
        Row(generation, 0, Kept, Probe),
        Row(generation, 1, Kept, Probe),
        Row(generation, 2, Kept, Probe),
        Row(generation, 3, Erased, Farther),
    ];

    private static EmbeddedChunk Row(IndexGeneration? generation, int index, string text, float[] vector)
    {
        var metadata = new DocumentMetadata("doc-5", "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Shared document")
        {
            TenantId = "tenant-a",
            DocumentVersion = "v1",
            IndexGeneration = generation?.Id,
        };
        return new EmbeddedChunk(new DocumentChunk($"doc-5#{index}", "doc-5", index, text, 0, text.Length, metadata), vector, "hashing-256");
    }

    private static InMemorySubjectDataInventory Inventory()
    {
        var inventory = new InMemorySubjectDataInventory();
        inventory.SetTenant(Subject, "tenant-a");
        inventory.AddChunk(Subject, "doc-5#3", "doc-5");
        return inventory;
    }

    private static async Task<IReadOnlyList<string>> TextsAsync(IVectorStore store) =>
        [.. (await store.SearchAsync(Probe, 100)).Select(r => r.Chunk.Text)];

    /// <summary>A store with similarity search only: the probe sees one page.</summary>
    private sealed class SearchOnlyStore(IVectorStore inner) : IVectorStore
    {
        public string CollectionName => inner.CollectionName;

        public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => inner.EnsureCollectionExistsAsync(cancellationToken);

        public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) => inner.UpsertAsync(chunks, cancellationToken);

        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryVector, topK, filter, cancellationToken);

        public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) => inner.DeleteAsync(chunkIds, cancellationToken);

        public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default) => inner.DeleteByStorageKeyAsync(keys, cancellationToken);
    }

    private sealed class SearchOnlyProvisioner(IGenerationIndexProvisioner inner) : IGenerationIndexProvisioner
    {
        public Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default) => inner.CreateAsync(generation, cancellationToken);

        public IVectorStore Open(IndexGeneration generation) => new SearchOnlyStore(inner.Open(generation));

        public Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default) => inner.DropAsync(generation, cancellationToken);
    }

    private sealed class StuckStore : IErasureStore
    {
        public string Name => "stuck";

        public ErasureStage Stage => ErasureStage.Derived;

        public ErasureEffect Effect => ErasureEffect.Erased;

        public Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default) => Task.FromResult(2);
    }
}
