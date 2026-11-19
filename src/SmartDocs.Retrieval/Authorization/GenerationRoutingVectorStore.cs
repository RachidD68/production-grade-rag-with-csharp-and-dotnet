using System.Collections.Concurrent;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Generations;

namespace SmartDocs.Retrieval.Authorization;

/// <summary>
/// The reader path of index generations: every search goes to the physical index the
/// request was pinned to at its start (<see cref="RetrievalContext.IndexGeneration"/> and
/// <see cref="RetrievalContext.PhysicalIndexName"/>), never to the alias. A publish that
/// moves the active pointer mid-request does not change what the request reads; the next
/// request reads the new generation.
/// </summary>
/// <remarks>
/// <para>
/// The generation is looked up once in the <see cref="IIndexGenerationRegistry"/> and
/// opened once with <see cref="IGenerationIndexProvisioner.Open"/>, which never creates an
/// index; one store per generation id is then reused. A pinned generation stays queryable
/// through the lifecycle's retention period, so in-flight requests finish on it.
/// </para>
/// <para>
/// Writes throw <see cref="NotSupportedException"/>: writers name their generation
/// explicitly (the publication service writes to the store the provisioner created).
/// <see cref="EnsureCollectionExistsAsync"/> is a no-op, because a reader never creates
/// an index.
/// </para>
/// </remarks>
public sealed class GenerationRoutingVectorStore : IVectorStore
{
    private readonly IIndexGenerationRegistry _generations;
    private readonly IGenerationIndexProvisioner _provisioner;
    private readonly IRetrievalContextAccessor _accessor;
    private readonly string _logicalName;
    private readonly ConcurrentDictionary<string, Lazy<Task<(IndexGeneration Generation, IVectorStore Store)>>> _stores = new(StringComparer.Ordinal);

    /// <summary>Create the routing store.</summary>
    /// <param name="generations">The generation registry the pinned id is resolved in.</param>
    /// <param name="provisioner">Opens a generation's physical index.</param>
    /// <param name="accessor">The ambient context accessor.</param>
    /// <param name="logicalName">The alias name, reported as <see cref="CollectionName"/> outside a request.</param>
    public GenerationRoutingVectorStore(
        IIndexGenerationRegistry generations,
        IGenerationIndexProvisioner provisioner,
        IRetrievalContextAccessor accessor,
        string logicalName = "smartdocs")
    {
        ArgumentNullException.ThrowIfNull(generations);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalName);
        _generations = generations;
        _provisioner = provisioner;
        _accessor = accessor;
        _logicalName = logicalName;
    }

    /// <summary>The pinned physical index inside a request; the alias name outside one.</summary>
    public string CollectionName => _accessor.Current?.PhysicalIndexName ?? _logicalName;

    /// <summary>A no-op: readers never create an index; the provisioner does, from <c>CreateAsync</c>.</summary>
    public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        throw WritesRefused();

    /// <inheritdoc />
    /// <exception cref="RetrievalContextRequiredException">No ambient context.</exception>
    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        var ctx = _accessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        var store = await OpenAsync(ctx, cancellationToken).ConfigureAwait(false);
        return await store.SearchAsync(queryVector, topK, filter, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) =>
        throw WritesRefused();

    /// <inheritdoc />
    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default) =>
        throw WritesRefused();

    private async Task<IVectorStore> OpenAsync(RetrievalContext ctx, CancellationToken cancellationToken)
    {
        var lazy = _stores.GetOrAdd(ctx.IndexGeneration, id => new Lazy<Task<(IndexGeneration Generation, IVectorStore Store)>>(() => ResolveAsync(id, cancellationToken)));
        (IndexGeneration Generation, IVectorStore Store) opened;
        try
        {
            opened = await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            _stores.TryRemove(new KeyValuePair<string, Lazy<Task<(IndexGeneration Generation, IVectorStore Store)>>>(ctx.IndexGeneration, lazy));
            throw;
        }
        if (!string.Equals(opened.Generation.PhysicalIndexName, ctx.PhysicalIndexName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Request '{ctx.RequestId}' is pinned to '{ctx.PhysicalIndexName}', but generation '{ctx.IndexGeneration}' is the physical index '{opened.Generation.PhysicalIndexName}'.");
        }
        return opened.Store;
    }

    private async Task<(IndexGeneration Generation, IVectorStore Store)> ResolveAsync(string generationId, CancellationToken cancellationToken)
    {
        var generation = await _generations.GetAsync(generationId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Generation '{generationId}' is not in the generation registry.");
        if (generation.State is IndexGenerationState.Collected or IndexGenerationState.Failed)
        {
            throw new InvalidOperationException($"Generation '{generationId}' is {generation.State} and cannot be read.");
        }
        return (generation, _provisioner.Open(generation));
    }

    private static NotSupportedException WritesRefused() =>
        new("GenerationRoutingVectorStore is read-only: writers name their generation and write to the store the provisioner created.");
}
