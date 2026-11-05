using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using SmartDocs.Performance.Caching;
using SmartDocs.Performance.Observability;

namespace SmartDocs.Performance;

/// <summary>
/// Options for <see cref="EmbeddingCache"/>.
/// </summary>
public sealed class EmbeddingCacheOptions
{
    /// <summary>How long a cached vector lives. Defaults to one hour.</summary>
    public TimeSpan TimeToLive { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// The model identity to key on when the inner generator does not publish
    /// <see cref="EmbeddingGeneratorMetadata.DefaultModelId"/>. When neither is
    /// known, the decorator keys on a per-instance id so it never shares entries
    /// with another decorator over the same <see cref="IMemoryCache"/>.
    /// </summary>
    public string? ModelId { get; init; }
}

/// <summary>
/// Caches embedding vectors keyed by SHA-256 of the input text <em>and</em> the
/// identity of the model that produced them (provider, model id, requested
/// dimensions). Wraps any <see cref="IEmbeddingGenerator{TInput,TEmbedding}"/>; on
/// a miss it delegates to the inner generator and stores the resulting vector.
/// Used to skip the embedding API call for unchanged documents during
/// incremental indexing (Ch 22).
/// <para>
/// This cache is deliberately backed by <see cref="IMemoryCache"/> and is
/// therefore process-local — unlike the response and retrieval caches (Ch 21
/// Layers 1–2), which use <see cref="Microsoft.Extensions.Caching.Distributed.IDistributedCache"/>
/// so a hit is shared across every instance. That is fine here because a vector
/// is a pure function of (text, model, dimensions) and cheap to recompute.
/// </para>
/// <para>
/// Entries are bounded: each carries an absolute expiration
/// (<see cref="EmbeddingCacheOptions.TimeToLive"/>) and a <c>Size</c> of 1, so a
/// host that sets <see cref="MemoryCacheOptions.SizeLimit"/> caps the number of
/// cached vectors. The TTL also bounds how long embedded text survives an erasure
/// request. A request carrying provider-specific
/// <see cref="EmbeddingGenerationOptions.AdditionalProperties"/> or a
/// <see cref="EmbeddingGenerationOptions.RawRepresentationFactory"/> is not cached,
/// since those can change the vector in ways the key cannot see.
/// </para>
/// </summary>
public sealed class EmbeddingCache : IEmbeddingGenerator<string, Embedding<float>>
{
    private const string Layer = "embedding";

    private readonly IEmbeddingGenerator<string, Embedding<float>> _inner;
    private readonly IMemoryCache _cache;
    private readonly TimeSpan _ttl;
    private readonly string _provider;
    private readonly string _defaultModelId;
    private readonly int? _defaultDimensions;

    /// <summary>Create an embedding cache over <paramref name="inner"/> backed by <paramref name="cache"/>.</summary>
    /// <param name="inner">The generator to call on a miss.</param>
    /// <param name="cache">The memory cache holding vectors. May be shared with other components.</param>
    /// <param name="options">Cache options; <see langword="null"/> uses the defaults.</param>
    public EmbeddingCache(
        IEmbeddingGenerator<string, Embedding<float>> inner,
        IMemoryCache cache,
        EmbeddingCacheOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(cache);
        _inner = inner;
        _cache = cache;

        var effective = options ?? new EmbeddingCacheOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(effective.TimeToLive, TimeSpan.Zero, nameof(options));
        _ttl = effective.TimeToLive;

        var metadata = inner.GetService<EmbeddingGeneratorMetadata>();
        _provider = $"{metadata?.ProviderName}|{metadata?.ProviderUri}";
        _defaultModelId = metadata?.DefaultModelId
            ?? effective.ModelId
            ?? "instance-" + Guid.NewGuid().ToString("N");
        _defaultDimensions = metadata?.DefaultModelDimensions;
    }

    /// <inheritdoc />
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var inputs = values.ToList();

        if (options is { RawRepresentationFactory: not null } || options?.AdditionalProperties is { Count: > 0 })
        {
            foreach (var _ in inputs)
            {
                CacheMetrics.RecordLookup(Layer, CacheMetrics.Bypass);
            }

            return await _inner.GenerateAsync(inputs, options, cancellationToken).ConfigureAwait(false);
        }

        var modelId = options?.ModelId ?? _defaultModelId;
        var dimensions = (options?.Dimensions ?? _defaultDimensions)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

        var results = new Embedding<float>?[inputs.Count];
        var keys = new string[inputs.Count];
        var missingIndices = new List<int>();

        for (int i = 0; i < inputs.Count; i++)
        {
            keys[i] = "emb:v2:" + CacheKeys.Digest(_provider, modelId, dimensions, inputs[i]);
            if (_cache.TryGetValue(keys[i], out Embedding<float>? hit) && hit is not null)
            {
                results[i] = hit;
                CacheMetrics.RecordLookup(Layer, CacheMetrics.Hit);
            }
            else
            {
                missingIndices.Add(i);
                CacheMetrics.RecordLookup(Layer, CacheMetrics.Miss);
            }
        }

        if (missingIndices.Count > 0)
        {
            var missingTexts = missingIndices.Select(i => inputs[i]).ToList();
            var generated = await _inner.GenerateAsync(missingTexts, options, cancellationToken).ConfigureAwait(false);
            var entryOptions = new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = _ttl,
                Size = 1,
            };
            for (int i = 0; i < missingIndices.Count; i++)
            {
                var idx = missingIndices[i];
                results[idx] = generated[i];
                _cache.Set(keys[idx], generated[i], entryOptions);
            }
        }

        return new GeneratedEmbeddings<Embedding<float>>(results.Select(r => r!).ToList());
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : _inner.GetService(serviceType, serviceKey);
    }

    /// <inheritdoc />
    public void Dispose() => _inner.Dispose();
}
