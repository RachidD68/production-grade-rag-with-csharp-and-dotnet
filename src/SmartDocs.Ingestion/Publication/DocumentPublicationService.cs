using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Registry;

namespace SmartDocs.Ingestion.Publication;

/// <summary>
/// The document-scope lifecycle inside one index generation: prepare, validate, publish,
/// collect (Ch5; collect and the grace period in Ch25).
/// </summary>
/// <remarks>
/// <para>
/// <b>Prepare</b> writes the new revision's rows <em>beside</em> the published ones: every
/// chunk is stamped with <c>TenantId</c>, <c>AccessGroup</c>, <c>DocumentVersion</c> and
/// <c>IndexGeneration</c>, so its <see cref="StorageKey"/> differs from the published row's.
/// The rows are invisible to readers until the registry publishes the version (the
/// disclosure guard drops a hit whose version is not the published one). A failure before
/// the publish leaves the published version untouched and searchable.
/// </para>
/// <para>
/// <b>Publish</b> is one compare-and-swap on the registry record; the previous revision
/// becomes <see cref="PublicationState.Superseded"/> and the observers (cache invalidation)
/// are told. <b>Collect</b> deletes superseded, rejected and abandoned rows once the grace
/// period has passed, so requests that started on the previous version can finish.
/// </para>
/// <para>
/// Ordering and identity are separate: a revision whose <see cref="DocumentRevision.SourceSequence"/>
/// is not above the record's <see cref="DocumentRecord.LastSourceSequence"/> is stale and is
/// refused with <see cref="StaleRevisionException"/>; a revision whose
/// <see cref="DocumentRevision.Version"/> equals the published one is a no-op. A retry of a
/// revision whose prepare was recorded but not yet published (the same sequence and
/// version) resumes instead of being refused. A redelivery of that pending event chunked to
/// another version (the same sequence, a new version: a chunker change between deliveries)
/// is not stale either: the pending revision becomes <see cref="PublicationState.Rejected"/>
/// with reason <see cref="RejectionReasons.SupersededByRechunk"/>, a warning is logged, and the
/// new version is prepared and can be published.
/// </para>
/// <para>
/// Every registry write re-reads the record and retries on a <c>revision</c> conflict, and
/// every retry re-checks its precondition (a publish re-checks that its revision is still the
/// newest sequence), so the service is safe beside other writers of the same registry and a
/// retry never overwrites a newer revision. Serializing work per document (as
/// <c>DocumentReingestService</c> does) avoids wasted embedding.
/// </para>
/// </remarks>
public sealed partial class DocumentPublicationService
{
    private const int MaxCasAttempts = 16;

    private const string ConcurrentCollectReason =
        "Rows were collected while the revision was prepared again; it must be prepared from a new event.";

    private readonly IEmbeddingService _embedder;
    private readonly IVectorStore _store;
    private readonly IDocumentRegistry _registry;
    private readonly string _generation;
    private readonly PublicationOptions _options;
    private readonly IPublicationObserver[] _observers;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    /// <summary>Create the service for one generation.</summary>
    /// <param name="embedder">Embeds the prepared chunks, in one batch per document.</param>
    /// <param name="generationStore">The physical store of <paramref name="indexGeneration"/>. It must support <see cref="IVectorStore.DeleteByStorageKeyAsync"/> for stamped keys.</param>
    /// <param name="registry">The document registry.</param>
    /// <param name="indexGeneration">The generation every row and registry key belongs to.</param>
    /// <param name="options">Grace period and limits.</param>
    /// <param name="observers">Told after every publish and unpublish.</param>
    /// <param name="time">The clock for the grace period.</param>
    /// <param name="logger">Receives a warning when a re-chunked redelivery supersedes a pending revision.</param>
    public DocumentPublicationService(
        IEmbeddingService embedder,
        IVectorStore generationStore,
        IDocumentRegistry registry,
        string indexGeneration,
        PublicationOptions? options = null,
        IEnumerable<IPublicationObserver>? observers = null,
        TimeProvider? time = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(generationStore);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexGeneration);
        _embedder = embedder;
        _store = generationStore;
        _registry = registry;
        _generation = indexGeneration;
        _options = options ?? new PublicationOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.CollectGracePeriod, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxChunksPerDocument, nameof(options));
        _observers = [.. observers ?? []];
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The generation this service writes.</summary>
    public string IndexGeneration => _generation;

    /// <summary>The registry key of <paramref name="tenantId"/>/<paramref name="documentId"/> in this generation.</summary>
    public DocumentKey KeyOf(string tenantId, string documentId) => new(_generation, tenantId, documentId);

    /// <summary>
    /// Prepare <paramref name="revision"/>: stamp, embed in one batch, upsert under the new
    /// storage keys, then record it as <see cref="PublicationState.Prepared"/>.
    /// </summary>
    /// <exception cref="StaleRevisionException">The source sequence is not above the recorded one.</exception>
    /// <exception cref="InvalidOperationException">
    /// A chunk already carries another tenant, or a non-null access group other than the
    /// revision's (raised before anything is embedded or written: a chunk is never relabelled);
    /// or the embedder returned a different chunk set than it was given.
    /// </exception>
    public async Task<PreparedDocument> PrepareAsync(
        DocumentRevision revision,
        IReadOnlyList<DocumentChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(chunks);
        EnsureNoRelabelling(revision, chunks);
        var key = KeyOf(revision.TenantId, revision.DocumentId);

        var record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
        var resuming = record is not null && IsResumable(record, revision);
        var rechunked = record is not null && !resuming && DocumentRegistryState.IsRechunkOf(record, revision);
        if (rechunked && string.Equals(record!.PublishedVersion, revision.Version, StringComparison.Ordinal))
        {
            // The re-chunked event reproduces the published version: retire the pending
            // revision, and there is nothing new to write.
            var retired = await RecordRechunkedAsync(key, NewEntry(revision, []), record, [], cancellationToken).ConfigureAwait(false);
            return new PreparedDocument(key, revision, [], retired, IsNoOp: true);
        }
        if (!resuming && !rechunked)
        {
            if (record is not null && revision.SourceSequence <= record.LastSourceSequence)
            {
                throw new StaleRevisionException(key, revision.SourceSequence, record.LastSourceSequence);
            }
            if (record?.PublishedVersion is { } published
                && string.Equals(published, revision.Version, StringComparison.Ordinal))
            {
                var acknowledged = await AcknowledgeAsync(key, revision.SourceSequence, cancellationToken).ConfigureAwait(false);
                return new PreparedDocument(key, revision, [], acknowledged, IsNoOp: true);
            }
        }

        var stamped = chunks.Select(c => Stamp(c, revision, _generation)).ToList();
        var rows = await EmbedAllAsync(stamped, cancellationToken).ConfigureAwait(false);
        try
        {
            if (rows.Count > 0)
            {
                await _store.UpsertAsync(rows, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await DeleteUnrecordedAsync(key, revision, rows).ConfigureAwait(false);
            throw;
        }

        if (resuming)
        {
            // The same revision was recorded by an earlier attempt that did not publish; the
            // upsert above rewrote the same storage keys, so there is nothing new to record.
            return new PreparedDocument(key, revision, rows, record!.Revision, IsNoOp: false);
        }

        var entry = NewEntry(revision, stamped);
        if (rechunked)
        {
            var recorded = await RecordRechunkedAsync(key, entry, record!, rows, cancellationToken).ConfigureAwait(false);
            return new PreparedDocument(key, revision, rows, recorded, IsNoOp: false);
        }

        for (var attempt = 0; ; attempt++)
        {
            var result = await _registry.RecordPreparedAsync(key, entry, record?.Revision ?? 0, cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                return new PreparedDocument(key, revision, rows, result.Revision, IsNoOp: false);
            }
            record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (result.Conflict != "revision" || attempt >= MaxCasAttempts)
            {
                // Another writer won with a newer sequence (or the same version is already
                // published): our rows are not in any manifest, so remove them again.
                await DeleteUnrecordedAsync(key, revision, rows).ConfigureAwait(false);
                if (result.Conflict == "stale-sequence")
                {
                    throw new StaleRevisionException(key, revision.SourceSequence, record?.LastSourceSequence ?? 0);
                }
                throw new InvalidOperationException(
                    $"Recording revision {revision.Version} of '{key.TenantId}/{key.DocumentId}' was refused: {result.Conflict}.");
            }
        }
    }

    /// <summary>
    /// Check the prepared rows and record <see cref="PublicationState.Validated"/> or
    /// <see cref="PublicationState.Rejected"/>: no duplicate chunk ids, every chunk belongs to
    /// the revision, locators within bounds, the embedding dimension of the generation, a
    /// tenant, a parser identity, and at most <see cref="PublicationOptions.MaxChunksPerDocument"/> chunks.
    /// </summary>
    public async Task<ValidationReport> ValidateAsync(PreparedDocument prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (prepared.IsNoOp)
        {
            return new ValidationReport(true, []);
        }

        var problems = Check(prepared);
        var report = new ValidationReport(problems.Count == 0, problems);
        var target = report.IsValid ? PublicationState.Validated : PublicationState.Rejected;
        var reason = report.IsValid ? null : string.Join("; ", problems);

        await CasAsync(prepared.Key, record =>
        {
            var entry = Find(record, prepared.Revision.Version)
                ?? throw new InvalidOperationException($"Revision {prepared.Revision.Version} of '{prepared.Key.DocumentId}' is not in the registry.");
            if (entry.State == target)
            {
                return null;   // a resumed attempt already validated it
            }
            return (r, ct) => _registry.SetStateAsync(prepared.Key, prepared.Revision.Version, target, r, reason, ct);
        }, missingIsNoOp: false, cancellationToken).ConfigureAwait(false);
        return report;
    }

    /// <summary>
    /// Publish a validated revision: compare-and-swap the registry's published version, move
    /// the previous revision to <see cref="PublicationState.Superseded"/>, and tell the
    /// observers. An ACL-only change is a new version, so observers fire and caches are
    /// invalidated.
    /// </summary>
    /// <remarks>
    /// The compare-and-swap is retried on a <c>revision</c> conflict only while the revision is
    /// still the newest the registry has seen: every attempt re-checks the sequence, so a blind
    /// retry can never put an older revision (older content, possibly a broader ACL) back over a
    /// newer one.
    /// </remarks>
    /// <exception cref="StaleRevisionException">
    /// The registry has seen a newer source sequence for the document than the revision's (a
    /// newer revision was prepared or published, or a newer event was acknowledged).
    /// </exception>
    /// <exception cref="InvalidOperationException">The revision is not validated.</exception>
    public async Task<PublishOutcome> PublishAsync(PreparedDocument prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        var key = prepared.Key;
        var version = prepared.Revision.Version;
        if (prepared.IsNoOp)
        {
            var current = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
            return new PublishOutcome(key, current?.PublishedVersion, current?.PublishedVersion, [], Unchanged: true);
        }

        string? previous = null;
        IReadOnlyList<StorageKey> superseded = [];
        var changed = await CasAsync(key, record =>
        {
            if (string.Equals(record.PublishedVersion, version, StringComparison.Ordinal))
            {
                return null;   // already published by an earlier attempt
            }
            if (prepared.Revision.SourceSequence < record.LastSourceSequence)
            {
                throw new StaleRevisionException(key, prepared.Revision.SourceSequence, record.LastSourceSequence);
            }
            var entry = Find(record, version);
            if (entry is not { State: PublicationState.Validated }
                || entry.Revision.SourceSequence != prepared.Revision.SourceSequence)
            {
                throw new InvalidOperationException(
                    $"Revision {version} of '{key.TenantId}/{key.DocumentId}' cannot be published from state {entry?.State.ToString() ?? "missing"}.");
            }
            previous = record.PublishedVersion;
            superseded = Find(record, previous)?.Chunks.Select(c => c.StorageKey).ToList() ?? [];
            return (r, ct) => _registry.PublishAsync(key, version, r, ct);
        }, missingIsNoOp: false, cancellationToken).ConfigureAwait(false);

        if (!changed)
        {
            return new PublishOutcome(key, version, version, [], Unchanged: true);
        }
        var outcome = new PublishOutcome(key, version, previous, superseded, Unchanged: false);
        await NotifyAsync(new DocumentPublished(key, version, previous, superseded), cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>
    /// Delete the rows of superseded, rejected and abandoned revisions whose state changed at
    /// least <see cref="PublicationOptions.CollectGracePeriod"/> ago, then record them as
    /// <see cref="PublicationState.Collected"/>. A row still listed by a live revision is never deleted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A prepared or validated revision is <em>abandoned</em> once the registry has seen a newer
    /// source sequence for the document: it can no longer be published. A tombstone (a delete
    /// or an erasure) rejects every revision still pending, so those are collected as rejected.
    /// </para>
    /// <para>
    /// The rows to delete are chosen from one read of the registry. Each entry is then recorded
    /// as collected only if it is still the entry of that read (same state, sequence and state
    /// time). If the same version was prepared again meanwhile (a content revert reuses the same
    /// storage keys), that entry is never marked collected; because its rows may have been deleted
    /// under it, it is marked <see cref="PublicationState.Rejected"/> instead, so it cannot be
    /// published incomplete, and the next event for the document prepares it again. Serializing
    /// work per document (as <c>DocumentReingestService</c> does) avoids the race altogether.
    /// </para>
    /// </remarks>
    public async Task<CollectOutcome> CollectAsync(DocumentKey key, CancellationToken cancellationToken = default)
    {
        var record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return new CollectOutcome(key, []);
        }

        var cutoff = _time.GetUtcNow() - _options.CollectGracePeriod;
        var collectable = record.Revisions.Where(e => IsCollectable(e, record, cutoff)).ToList();
        if (collectable.Count == 0)
        {
            return new CollectOutcome(key, []);
        }

        var live = record.Revisions.Except(collectable)
            .Where(e => e.State != PublicationState.Collected)
            .SelectMany(e => e.Chunks)
            .Select(c => c.StorageKey)
            .ToHashSet();
        List<StorageKey> doomed = [.. collectable.SelectMany(e => e.Chunks).Select(c => c.StorageKey).Distinct().Where(k => !live.Contains(k))];
        if (doomed.Count > 0)
        {
            await _store.DeleteByStorageKeyAsync(doomed, cancellationToken).ConfigureAwait(false);
        }

        var deleted = doomed.ToHashSet();
        foreach (var entry in collectable)
        {
            await CasAsync(key, current =>
            {
                var now = Find(current, entry.Revision.Version);
                if (now is null || now.State is PublicationState.Collected or PublicationState.Published)
                {
                    return null;
                }
                if (now.State == entry.State
                    && now.StateChangedUtc == entry.StateChangedUtc
                    && now.Revision.SourceSequence == entry.Revision.SourceSequence)
                {
                    return (r, ct) => _registry.SetStateAsync(key, entry.Revision.Version, PublicationState.Collected, r, null, ct);
                }
                // The same version was prepared again after the read above and reuses the same
                // storage keys: never collect it, and never let it publish with deleted rows.
                return now.State is PublicationState.Prepared or PublicationState.Validated
                       && now.Chunks.Any(c => deleted.Contains(c.StorageKey))
                    ? (r, ct) => _registry.SetStateAsync(key, entry.Revision.Version, PublicationState.Rejected, r, ConcurrentCollectReason, ct)
                    : null;
            }, missingIsNoOp: false, cancellationToken).ConfigureAwait(false);
        }
        return new CollectOutcome(key, doomed);
    }

    /// <summary>
    /// A delete event: tombstone the document (its published revision becomes superseded, every
    /// prepared or validated revision is rejected, and nothing is published), tell the
    /// observers; the next <see cref="CollectAsync"/> removes the rows. A revision prepared
    /// before the tombstone can therefore never publish afterwards.
    /// </summary>
    public async Task<PublishOutcome> UnpublishAsync(DocumentKey key, CancellationToken cancellationToken = default)
    {
        string? previous = null;
        IReadOnlyList<StorageKey> superseded = [];
        var changed = await CasAsync(key, record =>
        {
            if (record.Tombstoned && record.PublishedVersion is null)
            {
                return null;
            }
            previous = record.PublishedVersion;
            superseded = Find(record, previous)?.Chunks.Select(c => c.StorageKey).ToList() ?? [];
            return (r, ct) => _registry.TombstoneAsync(key, r, ct);
        }, missingIsNoOp: true, cancellationToken).ConfigureAwait(false);

        if (!changed)
        {
            return new PublishOutcome(key, null, null, [], Unchanged: true);
        }
        await NotifyAsync(new DocumentPublished(key, null, previous, superseded), cancellationToken).ConfigureAwait(false);
        return new PublishOutcome(key, null, previous, superseded, Unchanged: false);
    }

    /// <summary>
    /// Record <paramref name="sourceSequence"/> for <paramref name="key"/> without a new
    /// revision (an unchanged fingerprint, or a delete event).
    /// </summary>
    /// <exception cref="StaleRevisionException">The sequence is not above the recorded one.</exception>
    public async Task<long> AcknowledgeAsync(DocumentKey key, long sourceSequence, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
            var result = await _registry.AcknowledgeSequenceAsync(key, sourceSequence, record?.Revision ?? 0, cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                return result.Revision;
            }
            if (result.Conflict == "stale-sequence")
            {
                throw new StaleRevisionException(key, sourceSequence, record?.LastSourceSequence ?? 0);
            }
            if (attempt >= MaxCasAttempts)
            {
                throw new InvalidOperationException($"Acknowledging sequence {sourceSequence} of '{key.DocumentId}' kept conflicting: {result.Conflict}.");
            }
        }
    }

    private RevisionEntry NewEntry(DocumentRevision revision, List<DocumentChunk> stamped) =>
        new(revision,
            PublicationState.Prepared,
            [.. stamped.Select(c => new ChunkManifestEntry(c.ChunkId, c.StorageKey, ContentHash.Sha256Hex(c.Text), LocatorOf(c)))],
            _time.GetUtcNow());

    /// <summary>
    /// Record <paramref name="entry"/> over the pending revision of the same sequence, retrying
    /// on a <c>revision</c> conflict, and log which version it superseded. Returns the record revision.
    /// </summary>
    private async Task<long> RecordRechunkedAsync(
        DocumentKey key, RevisionEntry entry, DocumentRecord record, List<EmbeddedChunk> rows, CancellationToken cancellationToken)
    {
        var revision = entry.Revision;
        for (var attempt = 0; ; attempt++)
        {
            var superseded = record.Revisions
                .Where(e => e.Revision.SourceSequence == revision.SourceSequence
                    && e.State is PublicationState.Prepared or PublicationState.Validated
                    && !string.Equals(e.Revision.Version, revision.Version, StringComparison.Ordinal))
                .Select(e => e.Revision.Version)
                .ToList();
            RegistryWriteResult result;
            try
            {
                result = await _registry.RecordRechunkedAsync(key, entry, record.Revision, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // The rows are already upserted but in no manifest: a registry that does not
                // override RecordRechunkedAsync (its default body throws NotSupportedException),
                // or one that fails, must not leave them behind.
                await DeleteUnrecordedAsync(key, revision, rows).ConfigureAwait(false);
                throw;
            }
            if (result.Succeeded)
            {
                Log.SupersededByRechunk(_logger, key.TenantId, key.DocumentId, revision.SourceSequence, string.Join(", ", superseded), revision.Version);
                return result.Revision;
            }
            var current = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (result.Conflict != "revision" || attempt >= MaxCasAttempts || current is null)
            {
                // Another writer moved the record on (a newer sequence, a publish, a tombstone):
                // our rows are not in any manifest, so remove them again.
                await DeleteUnrecordedAsync(key, revision, rows).ConfigureAwait(false);
                if (result.Conflict == "stale-sequence")
                {
                    throw new StaleRevisionException(key, revision.SourceSequence, current?.LastSourceSequence ?? 0);
                }
                throw new InvalidOperationException(
                    $"Recording re-chunked revision {revision.Version} of '{key.TenantId}/{key.DocumentId}' was refused: {result.Conflict}.");
            }
            record = current;
        }
    }

    private static bool IsResumable(DocumentRecord record, DocumentRevision revision) =>
        revision.SourceSequence == record.LastSourceSequence
        && record.Revisions.Any(e =>
            e.Revision.SourceSequence == revision.SourceSequence
            && string.Equals(e.Revision.Version, revision.Version, StringComparison.Ordinal)
            && e.State is PublicationState.Prepared or PublicationState.Validated);

    private static bool IsCollectable(RevisionEntry entry, DocumentRecord record, DateTimeOffset cutoff)
    {
        if (entry.StateChangedUtc > cutoff)
        {
            return false;
        }
        return entry.State switch
        {
            PublicationState.Superseded or PublicationState.Rejected => true,
            // Prepared or validated but overtaken by a newer sequence (a newer revision, or an
            // acknowledged event): it can never be published. A revision pending at a delete is
            // rejected by the tombstone itself, so a revision prepared after it (the document
            // re-created) stays publishable.
            PublicationState.Prepared or PublicationState.Validated =>
                entry.Revision.SourceSequence < record.LastSourceSequence,
            _ => false,
        };
    }

    /// <summary>
    /// Refuse a chunk that already carries another tenant or another (non-null) access group
    /// than <paramref name="revision"/>: stamping would otherwise relabel one tenant's text as
    /// another's, or widen a restricted chunk's ACL. A <see langword="null"/> stamp means
    /// unstamped and takes the revision's.
    /// </summary>
    private static void EnsureNoRelabelling(DocumentRevision revision, IReadOnlyList<DocumentChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            if (chunk is null)
            {
                throw new ArgumentException("The chunk list contains null.", nameof(chunks));
            }
            var metadata = chunk.Metadata;
            if (metadata.TenantId is { } tenant && !string.Equals(tenant, revision.TenantId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Chunk '{chunk.ChunkId}' belongs to tenant '{tenant}' and cannot be prepared for tenant '{revision.TenantId}'.");
            }
            if (metadata.AccessGroup is { } group && !string.Equals(group, revision.AccessGroup, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Chunk '{chunk.ChunkId}' carries access group '{group}' and cannot be prepared for revision {revision.Version} "
                    + $"of '{revision.TenantId}/{revision.DocumentId}', whose access group is '{revision.AccessGroup ?? "(none)"}'.");
            }
        }
    }

    private static RevisionEntry? Find(DocumentRecord record, string? version) =>
        version is null
            ? null
            : record.Revisions.FirstOrDefault(e => string.Equals(e.Revision.Version, version, StringComparison.Ordinal));

    private static DocumentChunk Stamp(DocumentChunk chunk, DocumentRevision revision, string generation) =>
        chunk with
        {
            Metadata = chunk.Metadata with
            {
                TenantId = revision.TenantId,
                AccessGroup = revision.AccessGroup,
                DocumentVersion = revision.Version,
                IndexGeneration = generation,
            },
        };

    private static EvidenceLocator LocatorOf(DocumentChunk chunk) =>
        chunk.Locator ?? new EvidenceLocator(chunk.StartCharOffset, chunk.EndCharOffset);

    private List<string> Check(PreparedDocument prepared)
    {
        var problems = new List<string>();
        var revision = prepared.Revision;
        if (string.IsNullOrWhiteSpace(revision.TenantId))
        {
            problems.Add("The revision has no tenant.");
        }
        if (string.IsNullOrWhiteSpace(revision.Parser?.Name) || string.IsNullOrWhiteSpace(revision.Parser?.Version))
        {
            problems.Add("The revision has no parser identity.");
        }
        if (prepared.Rows.Count > _options.MaxChunksPerDocument)
        {
            problems.Add($"{prepared.Rows.Count} chunks exceed the limit of {_options.MaxChunksPerDocument}.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in prepared.Rows)
        {
            var chunk = row.Chunk;
            if (!seen.Add(chunk.ChunkId))
            {
                problems.Add($"Chunk id '{chunk.ChunkId}' appears more than once.");
            }
            if (!string.Equals(chunk.DocumentId, revision.DocumentId, StringComparison.Ordinal)
                || !string.Equals(chunk.Metadata.TenantId, revision.TenantId, StringComparison.Ordinal)
                || !string.Equals(chunk.Metadata.DocumentVersion, revision.Version, StringComparison.Ordinal)
                || !string.Equals(chunk.Metadata.IndexGeneration, _generation, StringComparison.Ordinal))
            {
                problems.Add($"Chunk '{chunk.ChunkId}' does not belong to revision {revision.Version} of '{revision.DocumentId}'.");
            }
            var locator = LocatorOf(chunk);
            if (locator.StartCharOffset < 0 || locator.EndCharOffset < locator.StartCharOffset
                || locator.PageNumber is < 1
                || locator.Region is { } box && (box.X < 0 || box.Y < 0 || box.Width < 0 || box.Height < 0 || box.X + box.Width > 1 || box.Y + box.Height > 1))
            {
                problems.Add($"Chunk '{chunk.ChunkId}' has a locator out of bounds.");
            }
            if (row.Vector.Length != _embedder.Dimensions)
            {
                problems.Add($"Chunk '{chunk.ChunkId}' has {row.Vector.Length} dimensions; the generation uses {_embedder.Dimensions}.");
            }
        }
        return problems;
    }

    private async Task<List<EmbeddedChunk>> EmbedAllAsync(List<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        var rows = new List<EmbeddedChunk>(chunks.Count);
        if (chunks.Count == 0)
        {
            return rows;
        }
        await foreach (var row in _embedder.EmbedAsync(chunks.ToAsyncEnumerable(), cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(row);
        }

        // Never write a partial revision: the embedder must hand back exactly the chunks it was given.
        var expected = chunks.Select(c => c.ChunkId).ToHashSet(StringComparer.Ordinal);
        if (rows.Count != chunks.Count || !rows.All(r => expected.Contains(r.Chunk.ChunkId)))
        {
            throw new InvalidOperationException(
                $"Embedder returned {rows.Count} vectors for {chunks.Count} chunks of '{chunks[0].DocumentId}'.");
        }
        return rows;
    }

    private async Task DeleteUnrecordedAsync(DocumentKey key, DocumentRevision revision, List<EmbeddedChunk> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }
        // A winner that recorded the same version owns the same storage keys: leave them.
        var record = await _registry.GetAsync(key, CancellationToken.None).ConfigureAwait(false);
        if (record is not null && Find(record, revision.Version) is { State: not PublicationState.Collected })
        {
            return;
        }
        try
        {
            await _store.DeleteByStorageKeyAsync(rows.Select(r => r.Chunk.StorageKey), CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Best effort: the original failure is what the caller must see.
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Read-check-write with retries on a <c>revision</c> conflict. <paramref name="plan"/>
    /// returns <see langword="null"/> when nothing needs writing. Returns whether a write happened.
    /// </summary>
    private async Task<bool> CasAsync(
        DocumentKey key,
        Func<DocumentRecord, Func<long, CancellationToken, Task<RegistryWriteResult>>?> plan,
        bool missingIsNoOp,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var record = await _registry.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                if (missingIsNoOp)
                {
                    return false;
                }
                throw new InvalidOperationException($"'{key.TenantId}/{key.DocumentId}' is not in the registry of '{key.IndexGeneration}'.");
            }
            var write = plan(record);
            if (write is null)
            {
                return false;
            }
            var result = await write(record.Revision, cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                return true;
            }
            if (result.Conflict != "revision" || attempt >= MaxCasAttempts)
            {
                throw new InvalidOperationException(
                    $"Registry write for '{key.TenantId}/{key.DocumentId}' was refused: {result.Conflict}.");
            }
        }
    }

    private async Task NotifyAsync(DocumentPublished change, CancellationToken cancellationToken)
    {
        foreach (var observer in _observers)
        {
            await observer.OnPublishedAsync(change, cancellationToken).ConfigureAwait(false);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
            Message = "Sequence {Sequence} of '{TenantId}/{DocumentId}' was redelivered and chunked to version {NewVersion}; pending revision {SupersededVersions} is rejected (superseded-by-rechunk).")]
        public static partial void SupersededByRechunk(ILogger logger, string tenantId, string documentId, long sequence, string supersededVersions, string newVersion);
    }
}
