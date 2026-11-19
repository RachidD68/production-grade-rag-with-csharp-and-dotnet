using System.Collections.Concurrent;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;

namespace SmartDocs.Mcp;

/// <summary>
/// Dictionary-backed chunk lookup keyed by <see cref="StorageKey"/>. Use for the
/// samples, unit tests, and the development inner loop where a real document store
/// would be overkill — production binds the lookup to the vector / document store
/// instead.
/// </summary>
/// <remarks>
/// Two ports. <see cref="ITenantChunkLookup"/> is the tenant-qualified one the MCP tools
/// use. <see cref="IChunkLookup.GetByIdAsync"/> is the chunk-id-only port of the
/// compliance code (citation audit, erasure); it returns the row last added under that
/// chunk id, whatever its tenant, so it must not be used to disclose text.
/// </remarks>
public sealed class InMemoryChunkLookup : IChunkLookup, ITenantChunkLookup
{
    private readonly ConcurrentDictionary<StorageKey, DocumentChunk> _byKey = new();
    private readonly ConcurrentDictionary<string, DocumentChunk> _lastById = new(StringComparer.Ordinal);

    /// <summary>Create an empty lookup; add chunks with <see cref="Add"/>.</summary>
    public InMemoryChunkLookup()
    {
    }

    /// <summary>Create a lookup pre-populated from <paramref name="chunks"/>.</summary>
    public InMemoryChunkLookup(IEnumerable<DocumentChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        foreach (var chunk in chunks)
        {
            Add(chunk);
        }
    }

    /// <summary>Insert or replace the row with the chunk's <see cref="DocumentChunk.StorageKey"/>.</summary>
    public void Add(DocumentChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        _byKey[chunk.StorageKey] = chunk;
        _lastById[chunk.ChunkId] = chunk;
    }

    /// <inheritdoc />
    public Task<DocumentChunk?> GetByIdAsync(string chunkId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkId);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_lastById.TryGetValue(chunkId, out var chunk) ? chunk : null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DocumentChunk>> GetVersionsAsync(string tenantId, string chunkId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkId);
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<DocumentChunk> rows = [.. _byKey
            .Where(e => string.Equals(e.Key.TenantId, tenantId, StringComparison.Ordinal)
                && string.Equals(e.Key.ChunkId, chunkId, StringComparison.Ordinal))
            .Select(e => e.Value)];
        return Task.FromResult(rows);
    }
}
