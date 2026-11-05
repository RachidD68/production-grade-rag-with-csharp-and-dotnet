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
}
