using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Retrieval.VectorStores;
using static SmartDocs.UnitTests.Ingestion.RegistryFixtures;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>
/// The compare-and-swap rules every <see cref="IDocumentRegistry"/> shares, run against the
/// in-memory registry and the durable file registry so the two cannot drift.
/// </summary>
public abstract class DocumentRegistryConformanceTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 19, 8, 0, 0, TimeSpan.Zero);

    /// <summary>Open an empty registry of the implementation under test.</summary>
    private protected abstract Task<OpenRegistry> OpenAsync(TimeProvider time);

    /// <summary>A registry under test plus whatever must be released after the test.</summary>
    private protected sealed class OpenRegistry(IDocumentRegistry registry, Func<ValueTask> release) : IAsyncDisposable
    {
        public IDocumentRegistry Registry { get; } = registry;

        public ValueTask DisposeAsync() => release();
    }

    private async Task<OpenRegistry> OpenAsync() => await OpenAsync(new MutableTimeProvider(Start));

    [Fact]
    public async Task Prepare_validate_publish_records_the_published_version()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();

        var revision = await PublishAsync(registry, key, sequence: 1, "v1");

        var record = (await registry.GetAsync(key))!;
        Assert.Equal(3, revision);
        Assert.Equal(revision, record.Revision);
        Assert.Equal(Revision(key, 1, "v1").Version, record.PublishedVersion);
        Assert.Equal(1, record.LastSourceSequence);
        Assert.Equal(PublicationState.Published, Assert.Single(record.Revisions).State);
    }

    [Fact]
    public async Task Every_write_is_a_compare_and_swap_on_the_record_revision()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();

        Assert.True((await registry.RecordPreparedAsync(key, Entry(Revision(key, 1, "v1"), 1), 0)).Succeeded);
        var again = await registry.RecordPreparedAsync(key, Entry(Revision(key, 2, "v2"), 1), expectedRevision: 0);

        Assert.Equal((false, "revision", 1L), (again.Succeeded, again.Conflict, again.Revision));
    }

    [Fact]
    public async Task A_stale_or_duplicate_sequence_is_refused()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();
        var revision = await PublishAsync(registry, key, sequence: 1, "v1");

        Assert.Equal("stale-sequence", (await registry.RecordPreparedAsync(key, Entry(Revision(key, 1, "v2"), 1), revision)).Conflict);
        Assert.Equal("stale-sequence", (await registry.AcknowledgeSequenceAsync(key, 1, revision)).Conflict);
        Assert.True((await registry.AcknowledgeSequenceAsync(key, 5, revision)).Succeeded);
        Assert.Equal(5, (await registry.GetAsync(key))!.LastSourceSequence);
    }

    [Fact]
    public async Task Publishing_a_new_version_supersedes_the_previous_one()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();
        await PublishAsync(registry, key, sequence: 1, "v1");

        await PublishAsync(registry, key, sequence: 2, "v2");

        var record = (await registry.GetAsync(key))!;
        Assert.Equal(Revision(key, 2, "v2").Version, record.PublishedVersion);
        Assert.Equal(PublicationState.Superseded, record.Revisions.Single(r => r.Revision.SourceSequence == 1).State);
        Assert.Equal(PublicationState.Published, record.Revisions.Single(r => r.Revision.SourceSequence == 2).State);
    }

    [Fact]
    public async Task Only_a_validated_revision_can_be_published_and_a_missing_record_is_not_found()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();
        var v1 = Revision(key, 1, "v1");

        Assert.Equal("not-found", (await registry.PublishAsync(key, v1.Version, 0)).Conflict);
        var prepared = await registry.RecordPreparedAsync(key, Entry(v1, 1), 0);
        Assert.Equal("not-validated", (await registry.PublishAsync(key, v1.Version, prepared.Revision)).Conflict);
        Assert.Equal("unknown-version", (await registry.SetStateAsync(key, "sha-x", PublicationState.Validated, prepared.Revision)).Conflict);
        Assert.Null((await registry.GetAsync(key))!.PublishedVersion);
    }

    [Fact]
    public async Task Tombstone_clears_the_published_version_and_rejects_pending_revisions()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();
        var revision = await PublishAsync(registry, key, sequence: 1, "v1");
        var pending = await registry.RecordPreparedAsync(key, Entry(Revision(key, 2, "v2"), 1), revision);

        Assert.True((await registry.TombstoneAsync(key, pending.Revision)).Succeeded);

        var record = (await registry.GetAsync(key))!;
        Assert.True(record.Tombstoned);
        Assert.Null(record.PublishedVersion);
        Assert.Equal(PublicationState.Superseded, record.Revisions.Single(r => r.Revision.SourceSequence == 1).State);
        Assert.Equal(PublicationState.Rejected, record.Revisions.Single(r => r.Revision.SourceSequence == 2).State);
        Assert.Null((await registry.GetPublishedVersionsAsync([key]))[key]);
    }

    [Fact]
    public async Task Published_versions_owners_and_listings_follow_generation_and_tenant()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var keyA = Key("tenant-a");
        var keyB = Key("tenant-b");
        await PublishAsync(registry, keyA, sequence: 1, "a");
        var entryB = Entry(Revision(keyB, 1, "b"), 1);
        await registry.RecordPreparedAsync(keyB, entryB, 0);
        await registry.RecordPreparedAsync(Key(generation: "gen-1"), Entry(Revision(Key(generation: "gen-1"), 1, "a"), 1), 0);

        var versions = await registry.GetPublishedVersionsAsync([keyA, keyB, Key("tenant-c")]);
        Assert.Equal(Revision(keyA, 1, "a").Version, versions[keyA]);
        Assert.Null(versions[keyB]);
        Assert.Null(versions[Key("tenant-c")]);

        var storageA = Entry(Revision(keyA, 1, "a"), 1).Chunks[0].StorageKey;
        var unknown = new StorageKey("tenant-a", "doc-9#0", "sha-x");
        var owners = await registry.GetOwnersAsync("gen-0", [storageA, entryB.Chunks[0].StorageKey, unknown]);
        Assert.Equal("tenant-a", owners[storageA]);
        Assert.Equal("tenant-b", owners[entryB.Chunks[0].StorageKey]);
        Assert.Null(owners[unknown]);
        Assert.Null((await registry.GetOwnersAsync("gen-2", [storageA]))[storageA]);

        Assert.Equal(2, (await registry.ListAsync("gen-0").ToListAsync()).Count);
        Assert.Equal(keyB, Assert.Single(await registry.ListAsync("gen-0", "tenant-b").ToListAsync()).Key);
    }

    [Fact]
    public async Task A_revision_for_another_document_is_rejected()
    {
        await using var open = await OpenAsync();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            open.Registry.RecordPreparedAsync(Key("tenant-a"), Entry(Revision(Key("tenant-b"), 1, "b"), 1), 0));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            open.Registry.RecordRechunkedAsync(Key("tenant-a"), Entry(Revision(Key("tenant-b"), 1, "b"), 1), 0));
    }

    [Fact]
    public async Task Rejected_and_superseded_revisions_can_be_collected_but_the_published_one_cannot()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();
        var revision = await PublishAsync(registry, key, sequence: 1, "v1");
        var second = Revision(key, 2, "v2");
        var r1 = await registry.RecordPreparedAsync(key, Entry(second, 1), revision);
        var r2 = await registry.SetStateAsync(key, second.Version, PublicationState.Rejected, r1.Revision, reason: "dimension mismatch");
        var r3 = await registry.SetStateAsync(key, second.Version, PublicationState.Collected, r2.Revision);
        var bad = await registry.SetStateAsync(key, Revision(key, 1, "v1").Version, PublicationState.Collected, r3.Revision);

        Assert.True(r3.Succeeded, r3.Conflict);
        Assert.Equal("invalid-transition", bad.Conflict);
        var collected = (await registry.GetAsync(key))!.Revisions.Single(r => r.Revision.Version == second.Version);
        Assert.Equal((PublicationState.Collected, "dimension mismatch"), (collected.State, collected.RejectionReason));
    }

    [Fact]
    public async Task Only_the_newest_collected_revisions_are_kept()
    {
        var clock = new MutableTimeProvider(Start);
        await using var open = await OpenAsync(clock);
        var registry = open.Registry;
        var key = Key();
        long revision = 0;
        const int Written = InMemoryDocumentRegistry.CollectedRevisionsKept + 3;
        for (var sequence = 1; sequence <= Written; sequence++)
        {
            var entry = Revision(key, sequence, $"v{sequence}");
            revision = (await registry.RecordPreparedAsync(key, Entry(entry, 1), revision)).Revision;
            revision = (await registry.SetStateAsync(key, entry.Version, PublicationState.Rejected, revision)).Revision;
            clock.Advance(TimeSpan.FromSeconds(1));
            var collected = await registry.SetStateAsync(key, entry.Version, PublicationState.Collected, revision);
            Assert.True(collected.Succeeded, collected.Conflict);
            revision = collected.Revision;
        }

        var record = (await registry.GetAsync(key))!;
        Assert.Equal(
            Enumerable.Range(Written - InMemoryDocumentRegistry.CollectedRevisionsKept + 1, InMemoryDocumentRegistry.CollectedRevisionsKept).Select(i => (long)i),
            record.Revisions.Select(r => r.Revision.SourceSequence));
        Assert.All(record.Revisions, r => Assert.Equal(PublicationState.Collected, r.State));
    }

    [Fact]
    public async Task A_rechunk_replaces_only_a_pending_revision_of_the_newest_sequence()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();
        var revision = await PublishAsync(registry, key, sequence: 1, "v1");

        // Sequence 1 was published: a re-chunk of it is stale, like any duplicate.
        Assert.Equal("stale-sequence", (await registry.RecordRechunkedAsync(key, Entry(Revision(key, 1, "v1-rechunked"), 1), revision)).Conflict);

        var pending = Revision(key, 2, "v2");
        var recorded = await registry.RecordPreparedAsync(key, Entry(pending, 1), revision);
        Assert.Equal("stale-sequence", (await registry.RecordRechunkedAsync(key, Entry(Revision(key, 3, "v3"), 1), recorded.Revision)).Conflict);
        Assert.Equal("stale-sequence", (await registry.RecordRechunkedAsync(key, Entry(pending, 1), recorded.Revision)).Conflict);

        var rechunked = Revision(key, 2, "v2-rechunked");
        var result = await registry.RecordRechunkedAsync(key, Entry(rechunked, 2), recorded.Revision);

        Assert.True(result.Succeeded, result.Conflict);
        var record = (await registry.GetAsync(key))!;
        Assert.Equal(2, record.LastSourceSequence);
        var old = record.Revisions.Single(r => r.Revision.Version == pending.Version);
        Assert.Equal((PublicationState.Rejected, RejectionReasons.SupersededByRechunk), (old.State, old.RejectionReason));
        var current = record.Revisions.Single(r => r.Revision.Version == rechunked.Version);
        Assert.Equal((PublicationState.Prepared, 2), (current.State, current.Chunks.Count));
    }

    [Fact]
    public async Task A_rechunk_back_to_the_published_version_retires_the_pending_revision_and_records_nothing_new()
    {
        await using var open = await OpenAsync();
        var registry = open.Registry;
        var key = Key();
        var revision = await PublishAsync(registry, key, sequence: 1, "v1");
        var pending = Revision(key, 2, "v2");
        var recorded = await registry.RecordPreparedAsync(key, Entry(pending, 1), revision);

        // The redelivered sequence 2 now chunks to the published version's content.
        var result = await registry.RecordRechunkedAsync(key, Entry(Revision(key, 2, "v1"), 1), recorded.Revision);

        Assert.True(result.Succeeded, result.Conflict);
        var record = (await registry.GetAsync(key))!;
        Assert.Equal(2, record.Revisions.Count);
        Assert.Equal(Revision(key, 1, "v1").Version, record.PublishedVersion);
        Assert.Equal(PublicationState.Published, record.Revisions.Single(r => r.Revision.Version == record.PublishedVersion).State);
        var old = record.Revisions.Single(r => r.Revision.Version == pending.Version);
        Assert.Equal((PublicationState.Rejected, RejectionReasons.SupersededByRechunk), (old.State, old.RejectionReason));
    }

    [Fact]
    public async Task A_rechunk_of_a_missing_record_is_not_found()
    {
        await using var open = await OpenAsync();

        var result = await open.Registry.RecordRechunkedAsync(Key(), Entry(Revision(Key(), 1, "v1"), 1), 0);

        Assert.Equal("not-found", result.Conflict);
    }
}

/// <summary>The conformance suite against <see cref="InMemoryDocumentRegistry"/>.</summary>
public sealed class InMemoryDocumentRegistryConformanceTests : DocumentRegistryConformanceTests
{
    private protected override Task<OpenRegistry> OpenAsync(TimeProvider time) =>
        Task.FromResult(new OpenRegistry(new InMemoryDocumentRegistry(time), () => ValueTask.CompletedTask));
}

/// <summary>The conformance suite against the durable <see cref="FileDocumentRegistry"/>.</summary>
public sealed class FileDocumentRegistryConformanceTests : DocumentRegistryConformanceTests
{
    private protected override async Task<OpenRegistry> OpenAsync(TimeProvider time)
    {
        var dir = new TempDirectory();
        var registry = await FileDocumentRegistry.OpenWriterAsync(dir.Path, time);
        return new OpenRegistry(registry, async () =>
        {
            await registry.DisposeAsync();
            dir.Dispose();
        });
    }
}

/// <summary>
/// A third-party registry written before <see cref="IDocumentRegistry.RecordRechunkedAsync"/>
/// existed still compiles, and calling the new member fails with a clear message.
/// </summary>
public sealed class DocumentRegistryDefaultMemberTests
{
    [Fact]
    public async Task A_registry_that_does_not_override_RecordRechunkedAsync_throws_NotSupportedException()
    {
        IDocumentRegistry registry = new MinimalRegistry();

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            registry.RecordRechunkedAsync(Key(), Entry(Revision(Key(), 1, "v1"), 1), 0));

        Assert.Contains(nameof(MinimalRegistry), ex.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IDocumentRegistry.RecordRechunkedAsync), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rechunk_on_a_registry_without_RecordRechunkedAsync_deletes_the_rows_it_upserted()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 19, 8, 0, 0, TimeSpan.Zero));
        var registry = new FirstEditionRegistry(new InMemoryDocumentRegistry(clock));
        var store = new InMemoryVectorStore();
        var service = new DocumentPublicationService(
            new DocumentReingestServiceTests.ControllableEmbedder(), store, registry, "gen-0", time: clock);
        var key = Key();
        var pending = Revision(key, 1, "chunked-once");
        await service.PrepareAsync(pending, Chunks("chunked-once", 1));

        // The same event is redelivered after a chunker change: same sequence, another version.
        var rechunked = Revision(key, 1, "chunked-twice");
        await Assert.ThrowsAsync<NotSupportedException>(() => service.PrepareAsync(rechunked, Chunks("chunked-twice", 2)));

        // The re-chunked rows were upserted before the registry refused them: none is left behind.
        var rows = (await store.SearchAsync(new ReadOnlyMemory<float>([1f, 1f]), topK: 100)).Select(h => h.Chunk).ToList();
        var row = Assert.Single(rows);
        Assert.Equal(pending.Version, row.Metadata.DocumentVersion);
    }

    private static IReadOnlyList<DocumentChunk> Chunks(string content, int count) =>
        [.. Enumerable.Range(0, count).Select(i => new DocumentChunk(
            $"doc-1#{i}", "doc-1", i, $"{content}-{i}", i * 10, i * 10 + 5,
            new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy",
                2026, "x", new DateOnly(2026, 1, 1), "x")))];

    /// <summary>A working registry written against the first-edition interface: it does not override the new member.</summary>
    private sealed class FirstEditionRegistry(IDocumentRegistry inner) : IDocumentRegistry
    {
        public RegistryDurability Durability => inner.Durability;

        public Task<DocumentRecord?> GetAsync(DocumentKey key, CancellationToken cancellationToken = default) =>
            inner.GetAsync(key, cancellationToken);

        public Task<IReadOnlyDictionary<DocumentKey, string?>> GetPublishedVersionsAsync(
            IReadOnlyCollection<DocumentKey> keys, CancellationToken cancellationToken = default) =>
            inner.GetPublishedVersionsAsync(keys, cancellationToken);

        public Task<IReadOnlyDictionary<StorageKey, string?>> GetOwnersAsync(
            string indexGeneration, IReadOnlyCollection<StorageKey> keys, CancellationToken cancellationToken = default) =>
            inner.GetOwnersAsync(indexGeneration, keys, cancellationToken);

        public IAsyncEnumerable<DocumentRecord> ListAsync(
            string indexGeneration, string? tenantId = null, CancellationToken cancellationToken = default) =>
            inner.ListAsync(indexGeneration, tenantId, cancellationToken);

        public Task<RegistryWriteResult> RecordPreparedAsync(
            DocumentKey key, RevisionEntry prepared, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.RecordPreparedAsync(key, prepared, expectedRevision, cancellationToken);

        public Task<RegistryWriteResult> AcknowledgeSequenceAsync(
            DocumentKey key, long sourceSequence, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.AcknowledgeSequenceAsync(key, sourceSequence, expectedRevision, cancellationToken);

        public Task<RegistryWriteResult> SetStateAsync(
            DocumentKey key, string version, PublicationState state, long expectedRevision,
            string? reason = null, CancellationToken cancellationToken = default) =>
            inner.SetStateAsync(key, version, state, expectedRevision, reason, cancellationToken);

        public Task<RegistryWriteResult> PublishAsync(
            DocumentKey key, string version, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.PublishAsync(key, version, expectedRevision, cancellationToken);

        public Task<RegistryWriteResult> TombstoneAsync(
            DocumentKey key, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.TombstoneAsync(key, expectedRevision, cancellationToken);
    }

    private sealed class MinimalRegistry : IDocumentRegistry
    {
        public RegistryDurability Durability => RegistryDurability.Volatile;

        public Task<DocumentRecord?> GetAsync(DocumentKey key, CancellationToken cancellationToken = default) =>
            Task.FromResult<DocumentRecord?>(null);

        public Task<IReadOnlyDictionary<DocumentKey, string?>> GetPublishedVersionsAsync(
            IReadOnlyCollection<DocumentKey> keys, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyDictionary<StorageKey, string?>> GetOwnersAsync(
            string indexGeneration, IReadOnlyCollection<StorageKey> keys, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public IAsyncEnumerable<DocumentRecord> ListAsync(
            string indexGeneration, string? tenantId = null, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<RegistryWriteResult> RecordPreparedAsync(
            DocumentKey key, RevisionEntry prepared, long expectedRevision, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<RegistryWriteResult> AcknowledgeSequenceAsync(
            DocumentKey key, long sourceSequence, long expectedRevision, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<RegistryWriteResult> SetStateAsync(
            DocumentKey key, string version, PublicationState state, long expectedRevision,
            string? reason = null, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<RegistryWriteResult> PublishAsync(
            DocumentKey key, string version, long expectedRevision, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<RegistryWriteResult> TombstoneAsync(
            DocumentKey key, long expectedRevision, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }
}
