using SmartDocs.Core.Registry;

namespace SmartDocs.UnitTests.Contracts;

public sealed class ErasureTombstoneLogTests
{
    private static ErasureTombstone Tombstone(string documentId, params string[] chunkIds) =>
        new(0, "receipt-1", "tenant-a", documentId, chunkIds, DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Append_assigns_increasing_sequences_and_read_since_replays_in_order()
    {
        var log = new InMemoryErasureTombstoneLog();

        var s1 = await log.AppendAsync(Tombstone("usr-alice"));
        var s2 = await log.AppendAsync(Tombstone("hr-001", "hr-001#3"));
        var s3 = await log.AppendAsync(Tombstone("hr-002", "hr-002#0"));

        Assert.Equal([1L, 2L, 3L], [s1, s2, s3]);

        var all = await log.ReadSinceAsync(0).ToListAsync();
        Assert.Equal(["usr-alice", "hr-001", "hr-002"], all.Select(t => t.DocumentId));
        Assert.Equal([1L, 2L, 3L], all.Select(t => t.Sequence));
        Assert.Empty(all[0].ChunkIds);   // empty = the whole document

        var since = await log.ReadSinceAsync(s1).ToListAsync();
        Assert.Equal([2L, 3L], since.Select(t => t.Sequence));
        Assert.Empty(await log.ReadSinceAsync(s3).ToListAsync());
    }
}
