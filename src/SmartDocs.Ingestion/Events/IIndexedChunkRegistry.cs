using System.Collections.Concurrent;

namespace SmartDocs.Ingestion.Events;

/// <summary>
/// One chunk the <see cref="DocumentReingestService"/> last wrote to the vector store
/// for a document: its id and the SHA-256 of the text stored under that id.
/// </summary>
/// <param name="ChunkId">The positional <c>{DocumentId}#{ChunkIndex}</c> chunk id.</param>
/// <param name="ContentSha256">
/// Lower-case hex SHA-256 of the chunk text as indexed (see <see cref="ChunkContentHash"/>),
/// or <see langword="null"/> when the entry was seeded from an existing index whose text
/// was not hashed. A positional id only proves that a slot still exists; comparing this
/// hash is what proves the text under it is unchanged.
/// </param>
public sealed record IndexedChunkEntry(string ChunkId, string? ContentSha256);

/// <summary>
/// The per-document manifest of what was last indexed — the "prior id set" the
/// <see cref="DocumentReingestService"/> diffs against to find leftover (orphan) chunks
/// to delete. The SmartDocs <see cref="SmartDocs.Core.Abstractions.IVectorStore"/> port
/// has no enumerate-by-document or delete-by-document operation, so this manifest is
/// the only record of which ids belong to a document.
/// </summary>
/// <remarks>
/// <para>
/// Durability is the implementation's property, and it decides what happens after a
/// restart. The shipped default, <see cref="InMemoryIndexedChunkRegistry"/>, is
/// <strong>not durable</strong>: after a process restart it is empty, so the first
/// re-ingest of each document cannot see the previous chunk set. A document that
/// shrank then leaves its old trailing chunks in the index, and a delete event (a
/// re-chunk that returns no chunks) deletes nothing. A durable implementation (a
/// database table keyed by document id, written in the same unit of work as the
/// publish step) is planned; until then, seed the registry at startup with
/// <see cref="DocumentReingestService.RegisterExistingAsync"/> from a scan of the store.
/// </para>
/// <para>
/// Implementations must be safe for concurrent calls on <em>different</em> documents.
/// Calls for the <em>same</em> document are serialized by the re-ingest service.
/// </para>
/// </remarks>
public interface IIndexedChunkRegistry
{
    /// <summary>
    /// The chunks last indexed for <paramref name="documentId"/>, or an empty list when
    /// the registry has no record of it (never indexed, or lost on restart for a
    /// non-durable registry).
    /// </summary>
    Task<IReadOnlyList<IndexedChunkEntry>> GetAsync(string documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replace the record for <paramref name="documentId"/> with <paramref name="entries"/>.
    /// An empty list records that the document currently has no indexed chunks.
    /// </summary>
    Task SetAsync(string documentId, IReadOnlyList<IndexedChunkEntry> entries, CancellationToken cancellationToken = default);
}

/// <summary>
/// Process-memory <see cref="IIndexedChunkRegistry"/> — the default. Fast and
/// dependency-free, but <strong>not durable</strong>: its contents are lost when the
/// process stops, with the consequences described on <see cref="IIndexedChunkRegistry"/>.
/// Suitable for tests, the dev inner loop, and single-process demos; production needs a
/// durable implementation.
/// </summary>
public sealed class InMemoryIndexedChunkRegistry : IIndexedChunkRegistry
{
    private readonly ConcurrentDictionary<string, IndexedChunkEntry[]> _entries = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<IReadOnlyList<IndexedChunkEntry>> GetAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        IReadOnlyList<IndexedChunkEntry> result = _entries.TryGetValue(documentId, out var found) ? found : [];
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public Task SetAsync(string documentId, IReadOnlyList<IndexedChunkEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(entries);
        _entries[documentId] = [.. entries];
        return Task.CompletedTask;
    }
}
