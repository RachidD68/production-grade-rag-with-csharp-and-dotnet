using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using SmartDocs.Performance;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// The embedding cache key must cover every input the vector depends on (text,
/// model, dimensions), and its entries must be bounded (size + TTL).
/// </summary>
public sealed class EmbeddingCacheKeyTests
{
    [Fact]
    public async Task Two_models_sharing_one_memory_cache_do_not_collide()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var small = new MetadataGenerator("text-embedding-3-small", 1536, [1f, 0f]);
        var large = new MetadataGenerator("text-embedding-3-large", 3072, [0f, 1f]);
        var smallCache = new EmbeddingCache(small, memory);
        var largeCache = new EmbeddingCache(large, memory);

        await smallCache.GenerateAsync(["hello"]);
        var fromLarge = await largeCache.GenerateAsync(["hello"]);

        Assert.Equal(1, large.Calls);
        Assert.Equal([0f, 1f], fromLarge[0].Vector.ToArray());
    }

    [Fact]
    public async Task Different_requested_dimensions_do_not_collide()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var inner = new MetadataGenerator("text-embedding-3-large", 3072, [1f, 0f]);
        var cache = new EmbeddingCache(inner, memory);

        await cache.GenerateAsync(["hello"], new EmbeddingGenerationOptions { Dimensions = 256 });
        await cache.GenerateAsync(["hello"], new EmbeddingGenerationOptions { Dimensions = 1024 });

        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task Works_with_a_size_limited_memory_cache()
    {
        // A size-limited IMemoryCache throws unless every entry declares a Size.
        using var memory = new MemoryCache(new MemoryCacheOptions { SizeLimit = 10 });
        var inner = new MetadataGenerator("m", 2, [1f, 0f]);
        var cache = new EmbeddingCache(inner, memory);

        await cache.GenerateAsync(["a"]);
        await cache.GenerateAsync(["a"]);

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Entries_carry_an_absolute_expiration()
    {
        var recording = new RecordingMemoryCache(new MemoryCache(new MemoryCacheOptions()));
        var cache = new EmbeddingCache(new MetadataGenerator("m", 2, [1f, 0f]), recording);

        await cache.GenerateAsync(["a"]);

        var entry = Assert.Single(recording.Created);
        Assert.True(entry.AbsoluteExpirationRelativeToNow is not null || entry.AbsoluteExpiration is not null);
    }

    /// <summary>An embedding generator that publishes metadata, counts calls, and returns a fixed vector.</summary>
    private sealed class MetadataGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly EmbeddingGeneratorMetadata _metadata;
        private readonly float[] _vector;

        public MetadataGenerator(string modelId, int dimensions, float[] vector)
        {
            _metadata = new EmbeddingGeneratorMetadata("stub", providerUri: null, modelId, dimensions);
            _vector = vector;
        }

        public int Calls { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                [.. values.Select(_ => new Embedding<float>(_vector))]));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata
            : serviceKey is null && serviceType.IsInstanceOfType(this) ? this
            : null;

        public void Dispose() { }
    }

    /// <summary>An <see cref="IMemoryCache"/> decorator that keeps every entry it creates.</summary>
    private sealed class RecordingMemoryCache : IMemoryCache
    {
        private readonly IMemoryCache _inner;
        public RecordingMemoryCache(IMemoryCache inner) => _inner = inner;
        public List<ICacheEntry> Created { get; } = [];

        public ICacheEntry CreateEntry(object key)
        {
            var entry = _inner.CreateEntry(key);
            Created.Add(entry);
            return entry;
        }

        public void Remove(object key) => _inner.Remove(key);
        public bool TryGetValue(object key, out object? value) => _inner.TryGetValue(key, out value);
        public void Dispose() => _inner.Dispose();
    }
}
