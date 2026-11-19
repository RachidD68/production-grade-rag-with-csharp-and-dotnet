// BROKEN ON PURPOSE (failure lab "orphans-after-restart", Chapter 28).
//
// A trimmed copy of the re-ingest path SmartDocs shipped before the second edition:
// DocumentReingestService over InMemoryIndexedChunkRegistry (src/SmartDocs.Ingestion/
// Events/). The vector store has no "list the rows of a document" operation, so the
// registry is the only record of which chunk ids belong to a document. The default
// registry lived in process memory. After a restart it is empty, so:
//
//   - a document that shrank leaves its old trailing chunks in the index, and
//   - a delete event (the source no longer has the document, the re-chunk returns no
//     chunks) diffs against an empty prior set and deletes NOTHING.
//
// The deleted document stays retrievable, and nothing reports it. The fix is the
// durable registry plus the publication lifecycle: FileDocumentRegistry (a JSON Lines
// journal on disk) records every revision's storage keys, UnpublishAsync tombstones the
// document, and CollectAsync deletes its rows once the grace period has passed
// (src/SmartDocs.Ingestion/Registry, src/SmartDocs.Ingestion/Publication). Never compose
// these types outside the lab.
using System.Collections.Concurrent;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;

namespace SmartDocs.FailureLabs.Broken;

/// <summary>One chunk id the legacy service last wrote for a document. Reference only.</summary>
internal sealed record IndexedChunkEntry(string ChunkId);

/// <summary>
/// The pre-second-edition default chunk registry: process memory, lost on restart.
/// Broken by design; reference only.
/// </summary>
internal sealed class InMemoryIndexedChunkRegistry
{
    private readonly ConcurrentDictionary<string, IndexedChunkEntry[]> _entries = new(StringComparer.Ordinal);

    public IReadOnlyList<IndexedChunkEntry> Get(string documentId) =>
        _entries.TryGetValue(documentId, out var found) ? found : [];

    public void Set(string documentId, IReadOnlyList<IndexedChunkEntry> entries) => _entries[documentId] = [.. entries];
}

/// <summary>What one legacy re-ingest did. Reference only.</summary>
internal sealed record LegacyReingestOutcome(string DocumentId, int Upserted, IReadOnlyList<string> DeletedChunkIds, bool PriorVersionKnown);

/// <summary>
/// The legacy re-ingest: re-chunk, embed, upsert, then delete the prior chunk ids the
/// new version no longer produces. The "prior" set comes from the volatile registry.
/// Broken by design; reference only.
/// </summary>
internal sealed class LegacyReingestService(
    Func<string, CancellationToken, Task<IReadOnlyList<DocumentChunk>>> rechunk,
    IEmbeddingService embedder,
    IVectorStore store,
    InMemoryIndexedChunkRegistry registry)
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<DocumentChunk>>> _rechunk = rechunk ?? throw new ArgumentNullException(nameof(rechunk));
    private readonly IEmbeddingService _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
    private readonly IVectorStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly InMemoryIndexedChunkRegistry _registry = registry ?? throw new ArgumentNullException(nameof(registry));

    public async Task<LegacyReingestOutcome> ReingestDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        var chunks = await _rechunk(documentId, cancellationToken).ConfigureAwait(false);
        var embedded = new List<EmbeddedChunk>(chunks.Count);
        foreach (var chunk in chunks)
        {
            embedded.Add(await _embedder.EmbedAsync(chunk, cancellationToken).ConfigureAwait(false));
        }

        // THE DEFECT: after a restart this is empty, whatever the index still holds.
        var prior = _registry.Get(documentId);
        var keep = chunks.Select(c => c.ChunkId).ToHashSet(StringComparer.Ordinal);
        string[] leftovers = [.. prior.Select(e => e.ChunkId).Where(id => !keep.Contains(id)).Order(StringComparer.Ordinal)];

        if (embedded.Count > 0)
        {
            await _store.UpsertAsync(embedded, cancellationToken).ConfigureAwait(false);
        }
        if (leftovers.Length > 0)
        {
            await _store.DeleteAsync(leftovers, cancellationToken).ConfigureAwait(false);
        }
        _registry.Set(documentId, [.. chunks.Select(c => new IndexedChunkEntry(c.ChunkId))]);
        return new LegacyReingestOutcome(documentId, embedded.Count, leftovers, PriorVersionKnown: prior.Count > 0);
    }
}
