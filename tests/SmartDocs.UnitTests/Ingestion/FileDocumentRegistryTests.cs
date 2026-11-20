using Microsoft.Extensions.Logging;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Registry;
using static SmartDocs.UnitTests.Ingestion.RegistryFixtures;

namespace SmartDocs.UnitTests.Ingestion;

/// <summary>
/// The durable file registry (Ch5): it survives a restart, refuses a second writer, lets a
/// lock-free reader follow it, recovers from a torn line and replays each op exactly once.
/// </summary>
public sealed class FileDocumentRegistryTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 19, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Records_manifests_and_owners_survive_a_restart()
    {
        using var dir = new TempDirectory();
        var key = Key();
        await using (var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path))
        {
            await PublishAsync(writer, key, sequence: 3, "v1", chunks: 2);
        }

        await using var reopened = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        var record = await reopened.GetAsync(key);

        Assert.NotNull(record);
        Assert.Equal(RegistryDurability.Durable, reopened.Durability);
        Assert.Equal(3, record!.Revision);
        Assert.Equal(3, record.LastSourceSequence);
        Assert.Equal(Revision(key, 3, "v1").Version, record.PublishedVersion);
        var entry = Assert.Single(record.Revisions);
        Assert.Equal(PublicationState.Published, entry.State);
        Assert.Equal(Revision(key, 3, "v1"), entry.Revision);
        Assert.Equal(Entry(Revision(key, 3, "v1"), 2).Chunks, entry.Chunks);

        var owners = await reopened.GetOwnersAsync("gen-0", [entry.Chunks[0].StorageKey, StorageKey.Unstamped("doc-1#0")]);
        Assert.Equal("tenant-a", owners[entry.Chunks[0].StorageKey]);
        Assert.Null(owners[StorageKey.Unstamped("doc-1#0")]);
    }

    [Fact]
    public async Task Two_concurrent_publishes_from_the_same_registry_revision_have_exactly_one_winner()
    {
        using var dir = new TempDirectory();
        await using var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        var key = Key();
        var v1 = Revision(key, 1, "v1");
        var v2 = Revision(key, 2, "v2");
        var r = (await writer.RecordPreparedAsync(key, Entry(v1, 1), 0)).Revision;
        r = (await writer.SetStateAsync(key, v1.Version, PublicationState.Validated, r)).Revision;
        r = (await writer.RecordPreparedAsync(key, Entry(v2, 1), r)).Revision;
        r = (await writer.SetStateAsync(key, v2.Version, PublicationState.Validated, r)).Revision;

        var results = await Task.WhenAll(
            Task.Run(() => writer.PublishAsync(key, v1.Version, r)),
            Task.Run(() => writer.PublishAsync(key, v2.Version, r)));

        Assert.Single(results, x => x.Succeeded);
        var loser = Assert.Single(results, x => !x.Succeeded);
        Assert.Equal("revision", loser.Conflict);
        Assert.Equal(r + 1, loser.Revision);
    }

    [Fact]
    public async Task A_torn_journal_line_drops_the_last_op_and_logs_a_warning()
    {
        using var dir = new TempDirectory();
        var key = Key();
        await using (var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path))
        {
            await PublishAsync(writer, key, sequence: 1, "v1");
        }
        var journal = dir.File(FileDocumentRegistry.JournalFileName);
        var bytes = File.ReadAllBytes(journal);
        File.WriteAllBytes(journal, bytes[..^20]);   // the crash cut the publish line

        var logger = new CapturingLogger();
        await using var reopened = await FileDocumentRegistry.OpenWriterAsync(dir.Path, logger: logger);
        var record = await reopened.GetAsync(key);

        Assert.Equal(2, record!.Revision);                       // prepared + validated survived
        Assert.Null(record.PublishedVersion);                      // the publish was lost
        Assert.Equal(PublicationState.Validated, Assert.Single(record.Revisions).State);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.True((await reopened.PublishAsync(key, record.Revisions[0].Revision.Version, 2)).Succeeded);
    }

    [Fact]
    public async Task The_writer_opens_with_the_positional_signature_of_the_spec()
    {
        using var dir = new TempDirectory();
        var clock = new MutableTimeProvider(Start);
        using var cts = new CancellationTokenSource();

        // Spec 3.2: OpenWriterAsync(string directory, TimeProvider? time, CancellationToken cancellationToken).
        await using var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path, clock, cts.Token);
        await PublishAsync(writer, Key(), sequence: 1, "v1");

        Assert.Equal(Start, (await writer.GetAsync(Key()))!.UpdatedUtc);
    }

    [Fact]
    public async Task A_second_writer_on_the_same_directory_fails_fast()
    {
        using var dir = new TempDirectory();
        await using var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path);

        var ex = await Assert.ThrowsAsync<IOException>(() => FileDocumentRegistry.OpenWriterAsync(dir.Path));

        Assert.Contains("already open by another writer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reader_opened_while_the_writer_holds_the_lock_sees_a_publish_within_the_reload_interval()
    {
        using var dir = new TempDirectory();
        var key = Key();
        var clock = new MutableTimeProvider(Start);
        await using var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        await PublishAsync(writer, key, sequence: 1, "v1");

        await using var reader = await FileDocumentRegistryReader.OpenAsync(dir.Path, TimeSpan.FromSeconds(2), clock);
        Assert.Equal(Revision(key, 1, "v1").Version, (await reader.GetAsync(key))!.PublishedVersion);

        await PublishAsync(writer, key, sequence: 2, "v2");
        clock.Advance(TimeSpan.FromSeconds(2));

        var versions = await reader.GetPublishedVersionsAsync([key]);
        Assert.Equal(Revision(key, 2, "v2").Version, versions[key]);
        Assert.Equal(RegistryDurability.Durable, reader.Durability);
    }

    [Fact]
    public async Task A_reader_follows_the_writer_across_a_compaction()
    {
        using var dir = new TempDirectory();
        var clock = new MutableTimeProvider(Start);
        await using (var first = await FileDocumentRegistry.OpenWriterAsync(dir.Path))
        {
            await PublishAsync(first, Key(document: "doc-1"), 1, "a");
        }
        await using var reader = await FileDocumentRegistryReader.OpenAsync(dir.Path, TimeSpan.FromSeconds(2), clock);

        // Reopening compacts the journal into the snapshot; the reader's journal position is gone.
        await using var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        await PublishAsync(writer, Key(document: "doc-2"), 1, "b");
        clock.Advance(TimeSpan.FromSeconds(2));

        var listed = new List<DocumentRecord>();
        await foreach (var record in reader.ListAsync("gen-0"))
        {
            listed.Add(record);
        }
        Assert.Equal(["doc-1", "doc-2"], listed.Select(r => r.Key.DocumentId));
    }

    [Fact]
    public async Task A_crash_between_the_snapshot_rename_and_the_journal_truncate_replays_each_op_once()
    {
        using var dir = new TempDirectory();
        var key = Key();
        await using (var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path))
        {
            await PublishAsync(writer, key, sequence: 4, "v1");
        }
        var journal = dir.File(FileDocumentRegistry.JournalFileName);
        var uncompacted = File.ReadAllBytes(journal);

        // Reopen: the open compacts (snapshot at seq 3, journal truncated).
        await using (await FileDocumentRegistry.OpenWriterAsync(dir.Path))
        {
        }
        Assert.Equal(0, new FileInfo(journal).Length);

        // The crash: the snapshot was renamed into place, but the truncate never ran.
        File.WriteAllBytes(journal, uncompacted);

        await using var recovered = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        var record = await recovered.GetAsync(key);
        Assert.Equal(3, record!.Revision);
        Assert.Equal(4, record.LastSourceSequence);
        var next = await recovered.AcknowledgeSequenceAsync(key, 5, expectedRevision: 3);
        Assert.True(next.Succeeded);
        Assert.Equal(4, next.Revision);
    }

    [Fact]
    public async Task Writes_follow_the_in_memory_registry_rules()
    {
        using var dir = new TempDirectory();
        await using var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        var key = Key();
        var v1 = Revision(key, 2, "v1");

        Assert.Equal("not-found", (await writer.PublishAsync(key, v1.Version, 0)).Conflict);
        var prepared = await writer.RecordPreparedAsync(key, Entry(v1, 1), 0);
        Assert.Equal("stale-sequence", (await writer.RecordPreparedAsync(key, Entry(Revision(key, 2, "v2"), 1), prepared.Revision)).Conflict);
        Assert.Equal("not-validated", (await writer.PublishAsync(key, v1.Version, prepared.Revision)).Conflict);
        Assert.Equal("revision", (await writer.SetStateAsync(key, v1.Version, PublicationState.Validated, 0)).Conflict);
        Assert.Equal("stale-sequence", (await writer.AcknowledgeSequenceAsync(key, 1, prepared.Revision)).Conflict);
    }

    [Fact]
    public async Task A_rechunk_is_journaled_and_survives_a_restart()
    {
        using var dir = new TempDirectory();
        var key = Key();
        var pending = Revision(key, 2, "chunked-once");
        var rechunked = Revision(key, 2, "chunked-twice");
        await using (var writer = await FileDocumentRegistry.OpenWriterAsync(dir.Path))
        {
            var prepared = await writer.RecordPreparedAsync(key, Entry(pending, 1), 0);
            var result = await writer.RecordRechunkedAsync(key, Entry(rechunked, 2), prepared.Revision);
            Assert.True(result.Succeeded, result.Conflict);
        }

        await using var reopened = await FileDocumentRegistry.OpenWriterAsync(dir.Path);
        var record = (await reopened.GetAsync(key))!;
        var old = record.Revisions.Single(r => r.Revision.Version == pending.Version);
        Assert.Equal((PublicationState.Rejected, RejectionReasons.SupersededByRechunk), (old.State, old.RejectionReason));
        Assert.Equal(2, record.Revisions.Single(r => r.Revision.Version == rechunked.Version).Chunks.Count);
    }

    [Fact]
    public async Task A_reader_on_a_missing_folder_leaves_it_missing_and_returns_no_records()
    {
        using var dir = new TempDirectory();
        var missing = Path.Combine(dir.Path, "not-yet");

        await using var reader = await FileDocumentRegistryReader.OpenAsync(missing);

        Assert.False(Directory.Exists(missing));
        Assert.Null(await reader.GetAsync(Key()));
        Assert.Empty(await reader.ListAsync("gen-0").ToListAsync());
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task A_reader_on_a_missing_folder_sees_the_writer_once_the_folder_appears()
    {
        using var dir = new TempDirectory();
        var later = Path.Combine(dir.Path, "later");
        var clock = new MutableTimeProvider(Start);
        await using var reader = await FileDocumentRegistryReader.OpenAsync(later, TimeSpan.FromSeconds(2), clock);
        Assert.Null(await reader.GetAsync(Key()));

        await using var writer = await FileDocumentRegistry.OpenWriterAsync(later);
        await PublishAsync(writer, Key(), sequence: 1, "v1");
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(Revision(Key(), 1, "v1").Version, (await reader.GetAsync(Key()))!.PublishedVersion);
    }
}
