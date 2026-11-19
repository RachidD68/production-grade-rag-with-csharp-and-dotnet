using SmartDocs.Core.Documents;
using SmartDocs.Performance;

namespace SmartDocs.UnitTests.Performance;

/// <summary>The reverse-dependency index must not grow without bound.</summary>
public sealed class CachedDependencyTrackerBoundTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Entries_whose_ttl_has_passed_are_pruned()
    {
        var time = new MutableTimeProvider(Start);
        var tracker = new CachedDependencyTracker(time);
        for (int i = 0; i < 1000; i++)
        {
            Assert.True(tracker.RegisterEntry($"k{i}", [$"doc-{i}#0"], TimeSpan.FromMinutes(5)));
        }

        Assert.Equal(1000, tracker.TrackedEntryCount);

        // Past the TTL (and the skew grace) every entry is gone from the cache too.
        time.Advance(TimeSpan.FromMinutes(10));
        tracker.RegisterEntry("fresh", ["doc-new#0"], TimeSpan.FromMinutes(5));

        Assert.Equal(1, tracker.TrackedEntryCount);
        Assert.Empty(tracker.ChunksForDocument("doc-0"));
        Assert.Equal(["doc-new#0"], tracker.ChunksForDocument("doc-new"));
    }

    [Fact]
    public void A_full_index_refuses_new_keys_instead_of_growing()
    {
        var time = new MutableTimeProvider(Start);
        var tracker = new CachedDependencyTracker(time, maxTrackedEntries: 2);

        Assert.True(tracker.RegisterEntry("a", ["doc-1#0"], TimeSpan.FromMinutes(5)));
        Assert.True(tracker.RegisterEntry("b", ["doc-1#1"], TimeSpan.FromMinutes(5)));
        Assert.False(tracker.RegisterEntry("c", ["doc-2#0"], TimeSpan.FromMinutes(5)));
        Assert.True(tracker.RegisterEntry("a", ["doc-1#0"], TimeSpan.FromMinutes(5))); // re-registering is not growth

        Assert.Equal(2, tracker.TrackedEntryCount);

        // Once the TTL passes, room is made by pruning.
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.True(tracker.RegisterEntry("c", ["doc-2#0"], TimeSpan.FromMinutes(5)));
        Assert.Equal(1, tracker.TrackedEntryCount);
    }

    [Fact]
    public void Draining_removes_the_keys_from_every_chunk_they_cited()
    {
        var tracker = new CachedDependencyTracker();
        tracker.RegisterEntry("k", ["doc-1#0", "doc-2#0"]);

        Assert.Equal(["k"], tracker.DrainKeysForChunks(["doc-1#0"]));

        Assert.Equal(0, tracker.TrackedEntryCount);
        Assert.Empty(tracker.DrainKeysForChunks(["doc-2#0"]));
        Assert.Empty(tracker.ChunksForDocument("doc-2"));
    }

    [Fact]
    public void Rows_are_tracked_by_storage_key_and_documents_by_tenant()
    {
        var tracker = new CachedDependencyTracker();
        var a1 = Row("tenant-a", "sha-1");
        var a2 = Row("tenant-a", "sha-2");
        var b1 = Row("tenant-b", "sha-1");
        tracker.RegisterEntry("old", [a1]);
        tracker.RegisterEntry("new", [a2]);
        tracker.RegisterEntry("other-tenant", [b1]);

        Assert.Equal([a1.StorageKey, a2.StorageKey], tracker.StorageKeysForDocument("tenant-a", "doc-1").OrderBy(k => k.Version));
        Assert.Equal([b1.StorageKey], tracker.StorageKeysForDocument("tenant-b", "doc-1"));
        Assert.Equal(["old"], tracker.DrainKeysForStorageKeys([a1.StorageKey]));   // one version, one tenant
        Assert.Equal(2, tracker.TrackedEntryCount);
        Assert.Equal(["doc-1#0"], tracker.ChunksForDocument("doc-1"));
    }

    private static DocumentChunk Row(string tenant, string version) =>
        new("doc-1#0", "doc-1", 0, "text", 0, 4,
            new DocumentMetadata("doc-1", "x", "x", "x", "Internal", "Policy", 2026, "x", new DateOnly(2026, 1, 1), "x")
            {
                TenantId = tenant,
                DocumentVersion = version,
            });
}
