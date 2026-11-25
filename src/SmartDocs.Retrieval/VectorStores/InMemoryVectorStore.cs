using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Numerics;

namespace SmartDocs.Retrieval.VectorStores;

/// <summary>
/// Trivial in-memory <see cref="IVectorStore"/> backed by a <c>List</c> with
/// brute-force cosine similarity. Use for unit tests, the Hello-World
/// sample, and the development inner loop where a real vector DB would
/// be overkill.
/// </summary>
/// <remarks>
/// Rows are keyed by <see cref="DocumentChunk.StorageKey"/> (tenant, chunk id,
/// version): an upsert replaces the row with the same key, so two tenants' copies of
/// <c>doc-1#0</c> and two versions of one chunk live side by side.
/// <see cref="DeleteAsync"/> removes unstamped rows only;
/// <see cref="DeleteByStorageKeyAsync"/> removes any row by its full key.
/// <see cref="ScrollAsync"/> returns every row a filter matches, in insertion order.
/// </remarks>
public sealed class InMemoryVectorStore : IVectorStore, IVectorStoreScroll
{
    private readonly List<EmbeddedChunk> _chunks = [];
    private readonly Lock _lock = new();

    public InMemoryVectorStore(string collectionName = "in-memory")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        CollectionName = collectionName;
    }

    public string CollectionName { get; }

    public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        // Always exists. Provided for symmetry with the production implementations.
        return Task.CompletedTask;
    }

    public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        lock (_lock)
        {
            foreach (var c in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = c.Chunk.StorageKey;
                var existing = _chunks.FindIndex(e => e.Chunk.StorageKey == key);
                if (existing >= 0)
                {
                    _chunks[existing] = c;
                }
                else
                {
                    _chunks.Add(c);
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);
        EmbeddedChunk[] snapshot;
        lock (_lock) { snapshot = [.. _chunks]; }

        // True pre-filter: restrict the candidate set to chunks whose metadata
        // satisfies the filter BEFORE ranking, so the top-K is drawn from the
        // matching subset (not a post-filter that could leave fewer than K).
        var ranked = snapshot
            .Where(c => filter is null || filter.Matches(c.Chunk.Metadata))
            .Select(c => new RetrievalResult(c.Chunk, CosineKernel.Cosine(queryVector.Span, c.Vector.Span)))
            .OrderByDescending(r => r.Score)
            .Take(topK)
            .ToList();

        return Task.FromResult<IReadOnlyList<RetrievalResult>>(ranked);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DocumentChunk> ScrollAsync(
        MetadataFilter? filter = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        EmbeddedChunk[] snapshot;
        lock (_lock) { snapshot = [.. _chunks]; }
        foreach (var c in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (filter is null || filter.Matches(c.Chunk.Metadata))
            {
                yield return c.Chunk;
            }
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        var ids = chunkIds.ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            // Unstamped rows only: a tenant- or version-stamped row is addressed by its full key.
            _chunks.RemoveAll(c => !c.Chunk.StorageKey.IsStamped && ids.Contains(c.Chunk.ChunkId));
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var set = keys.ToHashSet();
        lock (_lock)
        {
            _chunks.RemoveAll(c => set.Contains(c.Chunk.StorageKey));
        }
        return Task.CompletedTask;
    }
}
