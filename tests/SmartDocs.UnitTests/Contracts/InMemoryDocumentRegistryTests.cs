using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;

namespace SmartDocs.UnitTests.Contracts;

public sealed class InMemoryDocumentRegistryTests
{
    private static readonly ParserIdentity Markdown = new("markdown-frontmatter", "2.0.0");
    private static readonly DocumentKey KeyA = new("g-1", "tenant-a", "doc-1");
    private static readonly DocumentKey KeyB = new("g-1", "tenant-b", "doc-1");

    private static RevisionEntry Prepared(DocumentKey key, long sequence, string text, string? group = null)
    {
        var sha = ContentHash.Sha256Hex(text);
        var version = RevisionFingerprint.VersionOf(sha, Markdown, key.TenantId, group, "Internal");
        var revision = new DocumentRevision(key.TenantId, key.DocumentId, sequence, version, sha,
            $"data/{key.DocumentId}.md", Markdown, group, "Internal", DateTimeOffset.UnixEpoch);
        var chunks = new[]
        {
            new ChunkManifestEntry($"{key.DocumentId}#0", new StorageKey(key.TenantId, $"{key.DocumentId}#0", version),
                ContentHash.Sha256Hex(text), new EvidenceLocator(0, text.Length)),
        };
        return new RevisionEntry(revision, PublicationState.Prepared, chunks, DateTimeOffset.UnixEpoch);
    }

    private static async Task<(InMemoryDocumentRegistry Registry, RevisionEntry Entry, long Revision)> PublishedAsync(DocumentKey key, string text = "v1")
    {
        var registry = new InMemoryDocumentRegistry();
        var entry = Prepared(key, 1, text);
        var r1 = await registry.RecordPreparedAsync(key, entry, expectedRevision: 0);
        var r2 = await registry.SetStateAsync(key, entry.Revision.Version, PublicationState.Validated, r1.Revision);
        var r3 = await registry.PublishAsync(key, entry.Revision.Version, r2.Revision);
        Assert.True(r3.Succeeded);
        return (registry, entry, r3.Revision);
    }

    [Fact]
    public async Task Prepare_validate_publish_records_the_published_version()
    {
        var (registry, entry, revision) = await PublishedAsync(KeyA);

        var record = await registry.GetAsync(KeyA);

        Assert.NotNull(record);
        Assert.Equal(revision, record.Revision);
        Assert.Equal(3, revision);
        Assert.Equal(entry.Revision.Version, record.PublishedVersion);
        Assert.Equal(1, record.LastSourceSequence);
        Assert.Equal(PublicationState.Published, Assert.Single(record.Revisions).State);
        Assert.Equal(RegistryDurability.Volatile, registry.Durability);
    }

    [Fact]
    public async Task Every_write_is_a_compare_and_swap_on_the_record_revision()
    {
        var registry = new InMemoryDocumentRegistry();
        var entry = Prepared(KeyA, 1, "v1");

        Assert.True((await registry.RecordPreparedAsync(KeyA, entry, 0)).Succeeded);
        var again = await registry.RecordPreparedAsync(KeyA, Prepared(KeyA, 2, "v2"), expectedRevision: 0);

        Assert.False(again.Succeeded);
        Assert.Equal("revision", again.Conflict);
        Assert.Equal(1, again.Revision);
    }

    [Fact]
    public async Task A_stale_or_duplicate_sequence_is_refused()
    {
        var (registry, _, revision) = await PublishedAsync(KeyA);

        var duplicate = await registry.RecordPreparedAsync(KeyA, Prepared(KeyA, 1, "v2"), revision);
        var acknowledgedStale = await registry.AcknowledgeSequenceAsync(KeyA, 1, revision);

        Assert.Equal("stale-sequence", duplicate.Conflict);
        Assert.Equal("stale-sequence", acknowledgedStale.Conflict);

        var ack = await registry.AcknowledgeSequenceAsync(KeyA, 5, revision);
        Assert.True(ack.Succeeded);
        Assert.Equal(5, (await registry.GetAsync(KeyA))!.LastSourceSequence);
    }

    [Fact]
    public async Task Publishing_a_new_version_supersedes_the_previous_one()
    {
        var (registry, first, revision) = await PublishedAsync(KeyA);
        var second = Prepared(KeyA, 2, "v2");

        var r1 = await registry.RecordPreparedAsync(KeyA, second, revision);
        var r2 = await registry.SetStateAsync(KeyA, second.Revision.Version, PublicationState.Validated, r1.Revision);
        var r3 = await registry.PublishAsync(KeyA, second.Revision.Version, r2.Revision);

        Assert.True(r3.Succeeded);
        var record = (await registry.GetAsync(KeyA))!;
        Assert.Equal(second.Revision.Version, record.PublishedVersion);
        Assert.Equal(PublicationState.Superseded, record.Revisions.Single(r => r.Revision.Version == first.Revision.Version).State);
        Assert.Equal(PublicationState.Published, record.Revisions.Single(r => r.Revision.Version == second.Revision.Version).State);
    }

    [Fact]
    public async Task Only_a_validated_revision_can_be_published()
    {
        var registry = new InMemoryDocumentRegistry();
        var entry = Prepared(KeyA, 1, "v1");
        var r1 = await registry.RecordPreparedAsync(KeyA, entry, 0);

        var result = await registry.PublishAsync(KeyA, entry.Revision.Version, r1.Revision);

        Assert.False(result.Succeeded);
        Assert.Equal("not-validated", result.Conflict);
        Assert.Null((await registry.GetAsync(KeyA))!.PublishedVersion);
    }

    [Fact]
    public async Task Tombstone_clears_the_published_version()
    {
        var (registry, entry, revision) = await PublishedAsync(KeyA);

        var result = await registry.TombstoneAsync(KeyA, revision);

        Assert.True(result.Succeeded);
        var record = (await registry.GetAsync(KeyA))!;
        Assert.True(record.Tombstoned);
        Assert.Null(record.PublishedVersion);
        Assert.Equal(PublicationState.Superseded, Assert.Single(record.Revisions).State);
        var published = await registry.GetPublishedVersionsAsync([KeyA]);
        Assert.Null(published[KeyA]);
        Assert.NotNull(entry);
    }

    [Fact]
    public async Task Published_versions_and_owners_are_read_in_one_batch_per_tenant()
    {
        var (registry, entryA, _) = await PublishedAsync(KeyA, "tenant A text");
        var entryB = Prepared(KeyB, 1, "tenant B text");
        await registry.RecordPreparedAsync(KeyB, entryB, 0);

        var versions = await registry.GetPublishedVersionsAsync([KeyA, KeyB, new DocumentKey("g-1", "tenant-c", "doc-1")]);

        Assert.Equal(entryA.Revision.Version, versions[KeyA]);
        Assert.Null(versions[KeyB]);                       // prepared, not published
        Assert.Null(versions[new DocumentKey("g-1", "tenant-c", "doc-1")]);

        var keyA = entryA.Chunks[0].StorageKey;
        var keyB = entryB.Chunks[0].StorageKey;
        var unknown = new StorageKey("tenant-a", "doc-9#0", "sha-x");
        var owners = await registry.GetOwnersAsync("g-1", [keyA, keyB, unknown]);

        Assert.Equal("tenant-a", owners[keyA]);
        Assert.Equal("tenant-b", owners[keyB]);
        Assert.Null(owners[unknown]);
        Assert.Null((await registry.GetOwnersAsync("g-2", [keyA]))[keyA]);   // other generation
    }

    [Fact]
    public async Task List_filters_by_generation_and_tenant()
    {
        var (registry, _, _) = await PublishedAsync(KeyA);
        await registry.RecordPreparedAsync(KeyB, Prepared(KeyB, 1, "b"), 0);
        await registry.RecordPreparedAsync(new DocumentKey("g-2", "tenant-a", "doc-1"), Prepared(new DocumentKey("g-2", "tenant-a", "doc-1"), 1, "a"), 0);

        var all = await registry.ListAsync("g-1").ToListAsync();
        var onlyB = await registry.ListAsync("g-1", "tenant-b").ToListAsync();

        Assert.Equal(2, all.Count);
        Assert.Equal(KeyB, Assert.Single(onlyB).Key);
    }

    [Fact]
    public async Task A_revision_for_another_document_is_rejected()
    {
        var registry = new InMemoryDocumentRegistry();

        await Assert.ThrowsAsync<ArgumentException>(() => registry.RecordPreparedAsync(KeyA, Prepared(KeyB, 1, "b"), 0));
    }

    [Fact]
    public async Task Rejected_and_superseded_revisions_can_be_collected()
    {
        var (registry, first, revision) = await PublishedAsync(KeyA);
        var second = Prepared(KeyA, 2, "v2");
        var r1 = await registry.RecordPreparedAsync(KeyA, second, revision);
        var r2 = await registry.SetStateAsync(KeyA, second.Revision.Version, PublicationState.Rejected, r1.Revision, reason: "dimension mismatch");
        var r3 = await registry.SetStateAsync(KeyA, second.Revision.Version, PublicationState.Collected, r2.Revision);
        var bad = await registry.SetStateAsync(KeyA, first.Revision.Version, PublicationState.Collected, r3.Revision);

        Assert.True(r2.Succeeded);
        Assert.True(r3.Succeeded);
        Assert.Equal("invalid-transition", bad.Conflict);   // the published revision is never collected directly
        var record = (await registry.GetAsync(KeyA))!;
        Assert.Equal("dimension mismatch", record.Revisions.Single(r => r.Revision.Version == second.Revision.Version).RejectionReason);
    }

    [Fact]
    public async Task A_rechunk_replaces_only_a_pending_revision_of_the_newest_sequence()
    {
        var (registry, _, revision) = await PublishedAsync(KeyA);

        // Sequence 1 was published: a re-chunk of it is stale, like any duplicate.
        Assert.Equal("stale-sequence", (await registry.RecordRechunkedAsync(KeyA, Prepared(KeyA, 1, "v1-rechunked"), revision)).Conflict);

        var pending = Prepared(KeyA, 2, "v2");
        var recorded = await registry.RecordPreparedAsync(KeyA, pending, revision);
        Assert.Equal("stale-sequence", (await registry.RecordRechunkedAsync(KeyA, Prepared(KeyA, 3, "v3"), recorded.Revision)).Conflict);

        var rechunked = Prepared(KeyA, 2, "v2-rechunked");
        var result = await registry.RecordRechunkedAsync(KeyA, rechunked, recorded.Revision);

        Assert.True(result.Succeeded, result.Conflict);
        var record = (await registry.GetAsync(KeyA))!;
        Assert.Equal(2, record.LastSourceSequence);
        var old = record.Revisions.Single(r => r.Revision.Version == pending.Revision.Version);
        Assert.Equal((PublicationState.Rejected, RejectionReasons.SupersededByRechunk), (old.State, old.RejectionReason));
        Assert.Equal(PublicationState.Prepared, record.Revisions.Single(r => r.Revision.Version == rechunked.Revision.Version).State);
    }
}
