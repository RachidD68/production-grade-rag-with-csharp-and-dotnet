using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;

namespace SmartDocs.Ingestion.Events;

/// <summary>
/// Re-ingests a single document end to end (Ch 22 §6 #1 — the everyday
/// update/delete case). The signature the <see cref="IngestEventConsumer"/> calls
/// when a <see cref="DocumentChanged"/> event arrives.
/// </summary>
public interface IDocumentReingestService
{
    /// <summary>
    /// Re-chunk, re-embed, and re-index <paramref name="documentId"/>, then remove the
    /// document's previous chunks that the new version no longer produces.
    /// </summary>
    Task ReingestAsync(string documentId, CancellationToken cancellationToken = default);
}

/// <summary>
/// What one <see cref="DocumentReingestService.ReingestDocumentAsync"/> call changed.
/// </summary>
/// <param name="DocumentId">The re-ingested document.</param>
/// <param name="UpsertedChunkIds">The chunk ids written (the document's new chunk set).</param>
/// <param name="DeletedChunkIds">The leftover ids from the previous version that were deleted.</param>
/// <param name="ChangedTextChunkIds">
/// Ids present before <em>and</em> after the re-ingest whose text cannot be shown to be
/// unchanged: the stored <see cref="ChunkContentHash"/> differs, or no hash was recorded
/// for the previous version. A positional id surviving a re-ingest keeps a citation
/// <em>resolvable</em>; it does not prove the cited text is the same. Use this list to
/// evict caches and flag citations that pinned these ids.
/// </param>
/// <param name="PriorVersionKnown">
/// <see langword="false"/> when the registry had no record of the document (first
/// ingest, or a non-durable registry after a restart). In that case leftovers from an
/// earlier version, if any, could not be identified and were not deleted.
/// </param>
public sealed record ReingestOutcome(
    string DocumentId,
    IReadOnlyList<string> UpsertedChunkIds,
    IReadOnlyList<string> DeletedChunkIds,
    IReadOnlyList<string> ChangedTextChunkIds,
    bool PriorVersionKnown);

/// <summary>
/// Re-ingest implementation that <strong>prepares the new version before touching the
/// old one</strong> (Ch 22 §6 #1). Re-chunking shifts boundaries — the new chunk count
/// and offsets differ from the old ones — so a per-chunk-id upsert alone would leave
/// <em>orphan chunks</em>: stale slices of the previous version that no new chunk
/// overwrites and that keep getting retrieved. The service therefore diffs the new
/// chunk set against the document's previously indexed set and deletes the leftovers.
///
/// <para>
/// The order is: re-chunk → embed every chunk (one batched call through
/// <see cref="IEmbeddingService.EmbedAsync(IAsyncEnumerable{DocumentChunk}, CancellationToken)"/>)
/// → upsert the new rows → delete only the previous ids the new version no longer
/// produces → record the new set in the <see cref="IIndexedChunkRegistry"/>. A failure or
/// cancellation before the upsert leaves the previous version fully searchable. A
/// failure after the upsert leaves the new rows plus some leftovers; the registry still
/// lists the leftovers, so the next re-ingest of the document removes them.
/// </para>
///
/// <para>
/// Not atomic for readers: between the upsert and the leftover delete a query can see
/// the new chunks alongside old trailing chunks. Hiding that window needs a
/// version/generation marker filtered at read time, which this service does not add.
/// </para>
///
/// <para>
/// Work is serialized per document inside this instance (an in-process async lock), so
/// concurrent calls for one document cannot interleave and the last one to run reads the
/// newest source. Calls for different documents run in parallel. The lock does not span
/// processes or service instances: two instances writing the same index (for example two
/// consumer replicas) can still interleave.
/// </para>
///
/// <para>
/// Chunk ids are the positional <c>{DocumentId}#{ChunkIndex}</c> form. They keep a citation
/// resolvable when a slot survives, but the text under a surviving id can change; the
/// registry records a <see cref="ChunkContentHash"/> per id and
/// <see cref="ReingestOutcome.ChangedTextChunkIds"/> reports the ids whose text changed.
/// </para>
/// </summary>
public sealed class DocumentReingestService : IDocumentReingestService
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<DocumentChunk>>> _rechunk;
    private readonly IEmbeddingService _embedder;
    private readonly IVectorStore _store;
    private readonly IIndexedChunkRegistry _registry;
    private readonly KeyedAsyncLock _locks = new();

    /// <summary>
    /// Create the re-ingest service.
    /// </summary>
    /// <param name="rechunk">
    /// Produces the document's current desired chunks (read source, chunk it). An empty
    /// list means the document no longer exists and all its chunks are removed. In tests
    /// this is a stub returning a fixed set; in production it wraps the load + chunker
    /// path (<c>SmartDocs.Ingestion.Chunking.IChunker</c>).
    /// </param>
    /// <param name="embedder">The current embedding service.</param>
    /// <param name="store">The vector store to upsert into and delete from.</param>
    /// <param name="registry">
    /// Where the per-document set of indexed chunk ids (and their content hashes) is kept.
    /// Defaults to a new <see cref="InMemoryIndexedChunkRegistry"/>, which is
    /// <strong>not durable</strong>: see <see cref="IIndexedChunkRegistry"/> for what
    /// happens after a restart.
    /// </param>
    public DocumentReingestService(
        Func<string, CancellationToken, Task<IReadOnlyList<DocumentChunk>>> rechunk,
        IEmbeddingService embedder,
        IVectorStore store,
        IIndexedChunkRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(rechunk);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(store);
        _rechunk = rechunk;
        _embedder = embedder;
        _store = store;
        _registry = registry ?? new InMemoryIndexedChunkRegistry();
    }

    /// <summary>
    /// Seed the registry with the chunk ids already in the store for a document, so the
    /// first re-ingest knows which ids to diff against. Use it at startup when the index
    /// was built before this service was in the loop, or when the registry is not
    /// durable. The seeded entries carry no content hash, so the next re-ingest reports
    /// every surviving id in <see cref="ReingestOutcome.ChangedTextChunkIds"/>.
    /// </summary>
    public async Task RegisterExistingAsync(
        string documentId, IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(chunkIds);
        IndexedChunkEntry[] entries = [.. chunkIds.Distinct(StringComparer.Ordinal).Select(id => new IndexedChunkEntry(id, null))];

        using (await _locks.AcquireAsync(documentId, cancellationToken).ConfigureAwait(false))
        {
            await _registry.SetAsync(documentId, entries, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task ReingestAsync(string documentId, CancellationToken cancellationToken = default) =>
        ReingestDocumentAsync(documentId, cancellationToken);

    /// <summary>
    /// Re-ingest <paramref name="documentId"/> (see the class remarks for the order and
    /// failure behavior) and report what changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The re-chunk returned duplicate ids or chunks of another document, or the embedder
    /// returned a different chunk set than it was given. Raised before anything is written.
    /// </exception>
    public async Task<ReingestOutcome> ReingestDocumentAsync(
        string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        using (await _locks.AcquireAsync(documentId, cancellationToken).ConfigureAwait(false))
        {
            // 1. Re-chunk the current document. Boundaries can shift, so the new set may
            //    have a different count than what is in the index today.
            var newChunks = await _rechunk(documentId, cancellationToken).ConfigureAwait(false);
            ValidateChunks(documentId, newChunks);

            // 2. Embed the whole new version before writing anything. One batched call;
            //    a failure or cancellation here leaves the previous version untouched.
            var embedded = await EmbedAllAsync(newChunks, cancellationToken).ConfigureAwait(false);

            var prior = await _registry.GetAsync(documentId, cancellationToken).ConfigureAwait(false);
            var priorById = prior
                .GroupBy(e => e.ChunkId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().ContentSha256, StringComparer.Ordinal);
            var next = newChunks.Select(c => new IndexedChunkEntry(c.ChunkId, ChunkContentHash.Compute(c.Text))).ToArray();
            var keep = next.Select(e => e.ChunkId).ToHashSet(StringComparer.Ordinal);
            var leftovers = priorById.Keys.Where(id => !keep.Contains(id)).Order(StringComparer.Ordinal).ToArray();
            var changedText = next
                .Where(e => priorById.TryGetValue(e.ChunkId, out var oldHash)
                            && !string.Equals(oldHash, e.ContentSha256, StringComparison.Ordinal))
                .Select(e => e.ChunkId)
                .ToArray();

            if (embedded.Count > 0)
            {
                // 3. Record intent first: a superset of every id that may be in the store
                //    once the upsert starts. If anything after this point fails, the next
                //    run still knows every id to diff against, so no id becomes an
                //    untracked orphan. Ids being overwritten get a null hash ("unknown")
                //    because the store may hold either version until the upsert lands.
                var pending = next
                    .Select(e => priorById.ContainsKey(e.ChunkId) ? e with { ContentSha256 = null } : e)
                    .Concat(leftovers.Select(id => new IndexedChunkEntry(id, priorById[id])))
                    .ToArray();
                await _registry.SetAsync(documentId, pending, cancellationToken).ConfigureAwait(false);

                // 4. Publish the new version.
                await _store.UpsertAsync(embedded, cancellationToken).ConfigureAwait(false);
            }

            // 5. Remove only what the new version no longer produces. For a deleted
            //    document (no new chunks) that is every previously indexed id.
            if (leftovers.Length > 0)
            {
                await _store.DeleteAsync(leftovers, cancellationToken).ConfigureAwait(false);
            }

            // 6. The store now holds exactly the new set.
            await _registry.SetAsync(documentId, next, cancellationToken).ConfigureAwait(false);

            return new ReingestOutcome(
                documentId,
                [.. keep.Order(StringComparer.Ordinal)],
                leftovers,
                changedText,
                PriorVersionKnown: prior.Count > 0);
        }
    }

    private static void ValidateChunks(string documentId, IReadOnlyList<DocumentChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in chunks)
        {
            if (!string.Equals(chunk.DocumentId, documentId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Re-chunk of '{documentId}' returned chunk '{chunk.ChunkId}' of document '{chunk.DocumentId}'.");
            }
            if (!seen.Add(chunk.ChunkId))
            {
                throw new InvalidOperationException(
                    $"Re-chunk of '{documentId}' returned the chunk id '{chunk.ChunkId}' more than once.");
            }
        }
    }

    private async Task<List<EmbeddedChunk>> EmbedAllAsync(
        IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        var embedded = new List<EmbeddedChunk>(chunks.Count);
        if (chunks.Count == 0)
        {
            return embedded;
        }

        await foreach (var item in _embedder.EmbedAsync(chunks.ToAsyncEnumerable(), cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            embedded.Add(item);
        }

        // Never publish a partial version: the embedder must hand back exactly the
        // chunks it was given.
        var expected = chunks.Select(c => c.ChunkId).ToHashSet(StringComparer.Ordinal);
        if (embedded.Count != chunks.Count || !embedded.All(e => expected.Contains(e.Chunk.ChunkId)))
        {
            throw new InvalidOperationException(
                $"Embedder returned {embedded.Count} vectors for {chunks.Count} chunks of '{chunks[0].DocumentId}'.");
        }

        return embedded;
    }
}
