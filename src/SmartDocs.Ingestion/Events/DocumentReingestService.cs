using Microsoft.Extensions.Logging;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Publication;

namespace SmartDocs.Ingestion.Events;

/// <summary>
/// Re-ingests a single document end to end (Ch 22 §6 #1 — the everyday
/// update/delete case). The signature the <see cref="IngestEventConsumer"/> calls
/// when a <see cref="DocumentChanged"/> event arrives.
/// </summary>
public interface IDocumentReingestService
{
    /// <summary>
    /// Re-chunk, re-embed, and re-index <paramref name="documentId"/> in the default tenant
    /// with the next local sequence, then remove the rows of the version it replaced.
    /// </summary>
    Task ReingestAsync(string documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-ingest the document named by <paramref name="change"/>, in its tenant, ordered by
    /// its sequence (<see cref="DocumentChanged.Version"/>).
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the event is stale or a duplicate: its sequence is not
    /// above the one the registry recorded for (generation, tenant, document).
    /// </returns>
    Task<bool> ReingestAsync(DocumentChanged change, CancellationToken cancellationToken = default);
}

/// <summary>Reference (not printed): settings of <see cref="DocumentReingestService"/>.</summary>
public sealed record DocumentReingestOptions
{
    /// <summary>The generation the service writes into. Default <c>gen-0</c>.</summary>
    public string IndexGeneration { get; init; } = "gen-0";

    /// <summary>The tenant of <see cref="DocumentReingestService.ReingestAsync(string, CancellationToken)"/> calls. Default <c>default</c>.</summary>
    public string DefaultTenantId { get; init; } = "default";

    /// <summary>The parser identity recorded on each revision (part of its version).</summary>
    public ParserIdentity Parser { get; init; } = new("rechunk", "1.0.0");

    /// <summary>
    /// The publication settings. The default collects superseded rows immediately after the
    /// publish (grace period zero), which is the first-edition behavior; give a grace period to
    /// keep the previous rows until the next re-ingest of the document collects them.
    /// </summary>
    public PublicationOptions Publication { get; init; } = new() { CollectGracePeriod = TimeSpan.Zero };

    /// <summary>Told after every publish and unpublish (cache invalidation).</summary>
    public IReadOnlyList<IPublicationObserver> Observers { get; init; } = [];

    /// <summary>The clock for the grace period and the revision stamps; the system clock by default.</summary>
    public TimeProvider? Time { get; init; }

    /// <summary>
    /// Receives the publication warnings, such as the one logged when a redelivered event is
    /// re-chunked to another version and its pending revision is rejected
    /// (<see cref="RejectionReasons.SupersededByRechunk"/>). <see langword="null"/> (the default)
    /// discards them.
    /// </summary>
    public ILogger? Logger { get; init; }

    /// <summary>
    /// The tenant-aware re-chunk: given (tenant, document), produce that tenant's current chunks.
    /// When set, it is used for every call, the default tenant included, and the constructor's
    /// tenant-unaware <c>rechunk</c> is not called. When it is <see langword="null"/>, an event
    /// for any tenant other than <see cref="DefaultTenantId"/> is refused, because a re-chunk that
    /// is not told the tenant could return another tenant's source.
    /// </summary>
    public Func<string, string, CancellationToken, Task<IReadOnlyList<DocumentChunk>>>? RechunkForTenant { get; init; }
}

/// <summary>
/// What one <see cref="DocumentReingestService.ReingestDocumentAsync(string, CancellationToken)"/> call changed.
/// </summary>
/// <param name="DocumentId">The re-ingested document.</param>
/// <param name="UpsertedChunkIds">The chunk ids of the new version (the document's new chunk set).</param>
/// <param name="DeletedChunkIds">The chunk ids of the previous version that the new version no longer produces.</param>
/// <param name="ChangedTextChunkIds">
/// Ids present before <em>and</em> after the re-ingest whose text cannot be shown to be
/// unchanged: the manifest's content hash differs, or no hash was recorded for the previous
/// version. A positional id surviving a re-ingest keeps a citation <em>resolvable</em>; it
/// does not prove the cited text is the same. Use this list to evict caches and flag
/// citations that pinned these ids.
/// </param>
/// <param name="PriorVersionKnown">
/// <see langword="false"/> when the registry is volatile and had no record of the document
/// (first ingest, or an in-memory registry after a restart). In that case leftovers from an
/// earlier version, if any, could not be identified and were not deleted. Always
/// <see langword="true"/> with a durable registry.
/// </param>
public sealed record ReingestOutcome(
    string DocumentId,
    IReadOnlyList<string> UpsertedChunkIds,
    IReadOnlyList<string> DeletedChunkIds,
    IReadOnlyList<string> ChangedTextChunkIds,
    bool PriorVersionKnown)
{
    /// <summary>True when nothing was written: the same content, parser and ACL stamps as the published version.</summary>
    public bool Unchanged { get; init; }

    /// <summary>The version readers see after the call; <see langword="null"/> after a delete.</summary>
    public string? PublishedVersion { get; init; }
}

/// <summary>
/// Re-ingest implementation over <see cref="DocumentPublicationService"/>: prepare, validate,
/// publish, collect (Ch5, Ch22 §6 #1). Re-chunking shifts boundaries, so a per-chunk-id upsert
/// alone would leave <em>orphan chunks</em>; here the new version is written beside the old
/// one under new storage keys, the registry switches the published version in one
/// compare-and-swap, and the old version's rows are collected by storage key.
/// </summary>
/// <remarks>
/// <para>
/// The order is: read the registry (a stale sequence stops here) → re-chunk → stamp and embed
/// every chunk in one batched call → upsert the new rows → record, validate and publish → delete
/// the superseded rows. A failure or cancellation before the publish leaves the previous version
/// published and searchable; the prepared rows are invisible to readers (the disclosure guard
/// drops a hit whose version is not the published one) and are collected later.
/// </para>
/// <para>
/// The registry is the record of what was indexed, with a content hash per chunk. A durable
/// registry (<c>FileDocumentRegistry</c>) survives a restart, so the first re-ingest after a
/// restart still finds and deletes the previous rows. The default
/// <see cref="InMemoryDocumentRegistry"/> does not; seed it with <see cref="RegisterExistingAsync"/>.
/// </para>
/// <para>
/// Work is serialized per (tenant, document) inside this instance, so concurrent calls for one
/// document cannot interleave and the last one to run reads the newest source. Across
/// processes the registry's compare-and-swap decides: a stale writer is refused.
/// </para>
/// </remarks>
public sealed class DocumentReingestService : IDocumentReingestService
{
    private const string UnknownHash = "";

    private readonly Func<string, CancellationToken, Task<IReadOnlyList<DocumentChunk>>> _rechunk;
    private readonly IDocumentRegistry _registry;
    private readonly DocumentReingestOptions _options;
    private readonly DocumentPublicationService _publication;
    private readonly TimeProvider _time;
    private readonly KeyedAsyncLock _locks = new();

    /// <summary>
    /// Create the re-ingest service.
    /// </summary>
    /// <param name="rechunk">
    /// Produces the document's current desired chunks (read source, chunk it) in the default
    /// tenant. An empty list means the document no longer exists and all its chunks are
    /// removed. In tests this is a stub returning a fixed set; in production it wraps the load +
    /// chunker path (<c>SmartDocs.Ingestion.Chunking.IChunker</c>). It is not told the tenant,
    /// so it serves only <see cref="DocumentReingestOptions.DefaultTenantId"/>; set
    /// <see cref="DocumentReingestOptions.RechunkForTenant"/> to ingest other tenants' events.
    /// </param>
    /// <param name="embedder">The current embedding service.</param>
    /// <param name="store">The vector store of the generation to upsert into and delete from.</param>
    /// <param name="registry">
    /// The document registry. Defaults to a new <see cref="InMemoryDocumentRegistry"/>, which is
    /// <strong>not durable</strong>: after a restart the first re-ingest of a document cannot see
    /// its previous rows. Pass a <c>FileDocumentRegistry</c> to keep them across restarts.
    /// </param>
    /// <param name="options">Generation, default tenant, parser identity and publication settings.</param>
    public DocumentReingestService(
        Func<string, CancellationToken, Task<IReadOnlyList<DocumentChunk>>> rechunk,
        IEmbeddingService embedder,
        IVectorStore store,
        IDocumentRegistry? registry = null,
        DocumentReingestOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rechunk);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(store);
        _rechunk = rechunk;
        _options = options ?? new DocumentReingestOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.DefaultTenantId, nameof(options));
        _time = _options.Time ?? TimeProvider.System;
        _registry = registry ?? new InMemoryDocumentRegistry(_time);
        _publication = new DocumentPublicationService(
            embedder, store, _registry, _options.IndexGeneration, _options.Publication, _options.Observers, _time, _options.Logger);
    }

    /// <summary>The registry the service records into.</summary>
    public IDocumentRegistry Registry => _registry;

    /// <summary>The publication lifecycle the service runs.</summary>
    public DocumentPublicationService Publication => _publication;

    /// <summary>
    /// Seed the registry with the chunk ids already in the store for a document of the default
    /// tenant, so the first re-ingest knows which rows to delete. Use it at startup when the
    /// index was built before this service was in the loop, or when the registry is not
    /// durable. The ids are recorded as a published revision of <em>unstamped</em> rows with no
    /// content hash, so the next re-ingest deletes them and reports every surviving id in
    /// <see cref="ReingestOutcome.ChangedTextChunkIds"/>.
    /// </summary>
    public async Task RegisterExistingAsync(
        string documentId, IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(chunkIds);
        string[] ids = [.. chunkIds.Distinct(StringComparer.Ordinal)];
        var key = _publication.KeyOf(_options.DefaultTenantId, documentId);

        using (await _locks.AcquireAsync(LockKey(key), cancellationToken).ConfigureAwait(false))
        {
            var record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
            var parser = new ParserIdentity("registered-existing", "1.0.0");
            var sha = ContentHash.Sha256Hex(string.Join('\n', ids));
            var revision = new DocumentRevision(
                key.TenantId, documentId, (record?.LastSourceSequence ?? 0) + 1,
                RevisionFingerprint.VersionOf(sha, parser, key.TenantId, null, string.Empty),
                sha, $"registered:{documentId}", parser, null, string.Empty, _time.GetUtcNow());
            var entry = new RevisionEntry(
                revision,
                PublicationState.Prepared,
                [.. ids.Select(id => new ChunkManifestEntry(id, StorageKey.Unstamped(id), UnknownHash, new EvidenceLocator(0, 0)))],
                _time.GetUtcNow());

            var prepared = Require(await _registry.RecordPreparedAsync(key, entry, record?.Revision ?? 0, cancellationToken).ConfigureAwait(false));
            var validated = Require(await _registry.SetStateAsync(key, revision.Version, PublicationState.Validated, prepared.Revision, null, cancellationToken).ConfigureAwait(false));
            Require(await _registry.PublishAsync(key, revision.Version, validated.Revision, cancellationToken).ConfigureAwait(false));
        }

        static RegistryWriteResult Require(RegistryWriteResult result) =>
            result.Succeeded ? result : throw new InvalidOperationException($"Seeding the registry was refused: {result.Conflict}.");
    }

    /// <inheritdoc />
    public Task ReingestAsync(string documentId, CancellationToken cancellationToken = default) =>
        ReingestDocumentAsync(documentId, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> ReingestAsync(DocumentChanged change, CancellationToken cancellationToken = default)
    {
        try
        {
            await ReingestDocumentAsync(change, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (StaleRevisionException)
        {
            return false;
        }
    }

    /// <summary>
    /// Re-ingest <paramref name="documentId"/> in the default tenant with the next local
    /// sequence (the registry's last sequence plus one), and report what changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The re-chunk returned duplicate ids or chunks of another document (raised before anything
    /// is written), the embedder returned a different chunk set, or validation rejected the revision.
    /// </exception>
    public async Task<ReingestOutcome> ReingestDocumentAsync(
        string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        var key = _publication.KeyOf(_options.DefaultTenantId, documentId);
        using (await _locks.AcquireAsync(LockKey(key), cancellationToken).ConfigureAwait(false))
        {
            var record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
            return await RunAsync(key, (record?.LastSourceSequence ?? 0) + 1, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Re-ingest the document of <paramref name="change"/>: the tenant and the source sequence
    /// come from the event.
    /// </summary>
    /// <exception cref="StaleRevisionException">The event's sequence is not above the registry's.</exception>
    /// <exception cref="InvalidOperationException">
    /// The event is for a tenant other than <see cref="DocumentReingestOptions.DefaultTenantId"/>
    /// and no <see cref="DocumentReingestOptions.RechunkForTenant"/> is configured (raised before
    /// anything is read or written); a re-chunked chunk carries another tenant or access group;
    /// otherwise as for <see cref="ReingestDocumentAsync(string, CancellationToken)"/>.
    /// </exception>
    public async Task<ReingestOutcome> ReingestDocumentAsync(
        DocumentChanged change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentException.ThrowIfNullOrWhiteSpace(change.DocumentId, nameof(change));
        ArgumentException.ThrowIfNullOrWhiteSpace(change.TenantId, nameof(change));
        if (_options.RechunkForTenant is null
            && !string.Equals(change.TenantId, _options.DefaultTenantId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"An event for tenant '{change.TenantId}' needs DocumentReingestOptions.RechunkForTenant: the configured "
                + $"re-chunk is not told the tenant and serves only the default tenant '{_options.DefaultTenantId}'.");
        }
        var key = _publication.KeyOf(change.TenantId, change.DocumentId);
        using (await _locks.AcquireAsync(LockKey(key), cancellationToken).ConfigureAwait(false))
        {
            return await RunAsync(key, change.Version, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ReingestOutcome> RunAsync(DocumentKey key, long sequence, CancellationToken cancellationToken)
    {
        // 1. The cheap guard first: a stale or duplicate event re-chunks nothing. The
        //    registry's compare-and-swap repeats the check atomically at record time.
        var record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
        var pending = record is not null && HasPendingRevision(record, sequence);
        if (record is not null && sequence <= record.LastSourceSequence && !pending)
        {
            throw new StaleRevisionException(key, sequence, record.LastSourceSequence);
        }
        var priorKnown = _registry.Durability == RegistryDurability.Durable || record is not null;
        var prior = record?.Revisions.FirstOrDefault(r => r.State == PublicationState.Published);
        var priorHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in prior?.Chunks ?? [])
        {
            priorHashes.TryAdd(chunk.ChunkId, chunk.ContentSha256);
        }

        // 2. Re-chunk the current document. Boundaries can shift, so the new set may have a
        //    different count than what is indexed today.
        var chunks = _options.RechunkForTenant is { } rechunkForTenant
            ? await rechunkForTenant(key.TenantId, key.DocumentId, cancellationToken).ConfigureAwait(false)
            : await _rechunk(key.DocumentId, cancellationToken).ConfigureAwait(false);
        ValidateChunks(key.DocumentId, chunks);

        if (chunks.Count == 0)
        {
            // A delete: record the sequence, tombstone, collect every row.
            if (!pending)
            {
                await _publication.AcknowledgeAsync(key, sequence, cancellationToken).ConfigureAwait(false);
            }
            var unpublished = await _publication.UnpublishAsync(key, cancellationToken).ConfigureAwait(false);
            await _publication.CollectAsync(key, cancellationToken).ConfigureAwait(false);
            return new ReingestOutcome(key.DocumentId, [], [.. priorHashes.Keys.Order(StringComparer.Ordinal)], [], priorKnown)
            {
                Unchanged = unpublished.Unchanged,
            };
        }

        // 3. Prepare (stamp, embed in one batch, upsert beside the published rows), validate,
        //    publish (one registry CAS), then delete the superseded rows.
        var revision = RevisionOf(key, sequence, chunks);
        var prepared = await _publication.PrepareAsync(revision, chunks, cancellationToken).ConfigureAwait(false);
        string[] upserted = [.. chunks.Select(c => c.ChunkId).Order(StringComparer.Ordinal)];
        if (prepared.IsNoOp)
        {
            return new ReingestOutcome(key.DocumentId, upserted, [], [], priorKnown)
            {
                Unchanged = true,
                PublishedVersion = revision.Version,
            };
        }

        var report = await _publication.ValidateAsync(prepared, cancellationToken).ConfigureAwait(false);
        if (!report.IsValid)
        {
            await _publication.CollectAsync(key, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Revision {revision.Version} of '{key.TenantId}/{key.DocumentId}' was rejected: {string.Join("; ", report.Problems)}");
        }
        var published = await _publication.PublishAsync(prepared, cancellationToken).ConfigureAwait(false);
        await _publication.CollectAsync(key, cancellationToken).ConfigureAwait(false);

        var keep = upserted.ToHashSet(StringComparer.Ordinal);
        var changedText = chunks
            .Where(c => priorHashes.TryGetValue(c.ChunkId, out var oldHash)
                        && !string.Equals(oldHash, ContentHash.Sha256Hex(c.Text), StringComparison.Ordinal))
            .Select(c => c.ChunkId)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return new ReingestOutcome(
            key.DocumentId,
            upserted,
            [.. priorHashes.Keys.Where(id => !keep.Contains(id)).Order(StringComparer.Ordinal)],
            changedText,
            priorKnown)
        {
            PublishedVersion = published.PublishedVersion,
        };
    }

    /// <summary>A retry of an event whose revision was recorded but not yet published.</summary>
    private static bool HasPendingRevision(DocumentRecord record, long sequence) =>
        sequence == record.LastSourceSequence
        && record.Revisions.Any(r => r.Revision.SourceSequence == sequence
            && r.State is PublicationState.Prepared or PublicationState.Validated);

    private DocumentRevision RevisionOf(DocumentKey key, long sequence, IReadOnlyList<DocumentChunk> chunks)
    {
        var first = chunks[0].Metadata;
        if (chunks.Any(c => !string.Equals(c.Metadata.AccessGroup, first.AccessGroup, StringComparison.Ordinal)
            || !string.Equals(c.Metadata.ConfidentialityLevel, first.ConfidentialityLevel, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Re-chunk of '{key.DocumentId}' returned chunks with different access groups or confidentiality levels.");
        }

        // The source bytes are not visible here, so the content hash covers what is indexed:
        // every chunk id with the hash of its text, in order (a boundary shift is a new version).
        var contentSha = ContentHash.Sha256Hex(string.Join('\n', chunks.Select(c => c.ChunkId + "\t" + ContentHash.Sha256Hex(c.Text))));
        return new DocumentRevision(
            key.TenantId,
            key.DocumentId,
            sequence,
            RevisionFingerprint.VersionOf(contentSha, _options.Parser, key.TenantId, first.AccessGroup, first.ConfidentialityLevel),
            contentSha,
            $"rechunk:{key.DocumentId}",
            _options.Parser,
            first.AccessGroup,
            first.ConfidentialityLevel,
            _time.GetUtcNow());
    }

    private static string LockKey(DocumentKey key) => key.TenantId + "\u001f" + key.DocumentId;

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
}
