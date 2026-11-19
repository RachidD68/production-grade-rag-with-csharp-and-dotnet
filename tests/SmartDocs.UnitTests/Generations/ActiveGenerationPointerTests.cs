using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Generations;

namespace SmartDocs.UnitTests.Generations;

public sealed class FileActiveGenerationPointerTests
{
    private static IndexGeneration Generation(string id) =>
        new(id, IndexGenerationState.Ready, "docs__" + id, GenerationFixtures.Spec, 4, GenerationFixtures.Start, []);

    [Fact]
    public async Task An_unset_pointer_reads_null_and_accepts_a_first_swap_from_null()
    {
        using var folder = new TempFolder();
        var pointer = new FileActiveGenerationPointer(folder.Path);

        Assert.Equal("file", pointer.Kind);
        Assert.Null(await pointer.ReadAsync());
        Assert.True(await pointer.TryCompareAndSwapAsync(null, Generation("g-1")));
        Assert.Equal(new ActiveGeneration("g-1", "docs__g-1", "1"), await pointer.ReadAsync());
    }

    [Fact]
    public async Task It_survives_a_restart()
    {
        using var folder = new TempFolder();
        var first = new FileActiveGenerationPointer(folder.Path);
        Assert.True(await first.TryCompareAndSwapAsync(null, Generation("g-1")));
        Assert.True(await first.TryCompareAndSwapAsync(await first.ReadAsync(), Generation("g-2")));

        var restarted = new FileActiveGenerationPointer(folder.Path);

        Assert.Equal(new ActiveGeneration("g-2", "docs__g-2", "2"), await restarted.ReadAsync());
    }

    [Fact]
    public async Task A_stale_expected_value_loses_and_leaves_the_pointer_unchanged()
    {
        using var folder = new TempFolder();
        var pointer = new FileActiveGenerationPointer(folder.Path);
        Assert.True(await pointer.TryCompareAndSwapAsync(null, Generation("g-1")));
        var seen = await pointer.ReadAsync();
        Assert.True(await pointer.TryCompareAndSwapAsync(seen, Generation("g-2")));

        Assert.False(await pointer.TryCompareAndSwapAsync(seen, Generation("g-3")));
        Assert.False(await pointer.TryCompareAndSwapAsync(null, Generation("g-3")));
        Assert.Equal("g-2", (await pointer.ReadAsync())!.Value.GenerationId);
    }

    [Fact]
    public async Task Concurrent_swaps_from_the_same_expected_value_have_one_winner()
    {
        using var folder = new TempFolder();
        var a = new FileActiveGenerationPointer(folder.Path);
        var b = new FileActiveGenerationPointer(folder.Path);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(i => (i % 2 == 0 ? a : b).TryCompareAndSwapAsync(null, Generation($"g-{i}")).AsTask()));

        Assert.Single(results, r => r);
    }
}

public sealed class CachingActiveGenerationPointerTests
{
    private static IndexGeneration Generation(string id) =>
        new(id, IndexGenerationState.Ready, "docs__" + id, GenerationFixtures.Spec, 4, GenerationFixtures.Start, []);

    [Fact]
    public async Task Reads_are_cached_for_at_most_the_ttl()
    {
        var time = new MutableTimeProvider(GenerationFixtures.Start);
        var inner = new InMemoryActiveGenerationPointer();
        Assert.True(await inner.TryCompareAndSwapAsync(null, Generation("g-1")));
        var cached = new CachingActiveGenerationPointer(inner, TimeSpan.FromSeconds(1), time);
        Assert.Equal("g-1", (await cached.ReadAsync())!.Value.GenerationId);

        // Another writer moves the inner pointer: the cache may serve the old value inside the TTL...
        Assert.True(await inner.TryCompareAndSwapAsync(await inner.ReadAsync(), Generation("g-2")));
        time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal("g-1", (await cached.ReadAsync())!.Value.GenerationId);

        // ...and never past it.
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("g-2", (await cached.ReadAsync())!.Value.GenerationId);
        Assert.Equal("in-memory", cached.Kind);
    }

    [Fact]
    public async Task A_swap_passes_through_and_refreshes_the_cache()
    {
        var time = new MutableTimeProvider(GenerationFixtures.Start);
        var inner = new InMemoryActiveGenerationPointer();
        var cached = new CachingActiveGenerationPointer(inner, TimeSpan.FromMinutes(5), time);
        Assert.Null(await cached.ReadAsync());

        Assert.True(await cached.TryCompareAndSwapAsync(null, Generation("g-1")));
        Assert.Equal("g-1", (await cached.ReadAsync())!.Value.GenerationId);

        // A lost swap refreshes too, so the caller sees the value that beat it.
        Assert.True(await inner.TryCompareAndSwapAsync(await inner.ReadAsync(), Generation("g-2")));
        Assert.False(await cached.TryCompareAndSwapAsync(null, Generation("g-3")));
        Assert.Equal("g-2", (await cached.ReadAsync())!.Value.GenerationId);
    }

    [Fact]
    public void The_default_ttl_is_one_second() =>
        Assert.Equal(TimeSpan.FromSeconds(1), CachingActiveGenerationPointer.DefaultTtl);
}
