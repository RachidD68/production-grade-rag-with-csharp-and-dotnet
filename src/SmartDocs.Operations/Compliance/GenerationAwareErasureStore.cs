using System.Text.Json.Serialization;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;

namespace SmartDocs.Operations.Compliance;

/// <summary>Reference: how many rows an erasure removed from one index generation.</summary>
/// <param name="GenerationId">The generation.</param>
/// <param name="State">Its state when the erasure ran.</param>
/// <param name="RowsErased">Rows present and deleted, over every revision of the erased documents.</param>
public sealed record GenerationErasureCount(
    [property: JsonPropertyName("generationId")] string GenerationId,
    [property: JsonPropertyName("state"), JsonConverter(typeof(JsonStringEnumConverter<IndexGenerationState>))] IndexGenerationState State,
    [property: JsonPropertyName("rowsErased")] int RowsErased)
{
    /// <summary>
    /// <see langword="true"/> when the generation is <see cref="IndexGenerationState.Failed"/>
    /// and its physical index does not exist, so there were no rows to erase; the line
    /// records that the generation was seen and skipped. Absent from the receipt JSON
    /// when <see langword="false"/>, so receipts of other generations are unchanged.
    /// </summary>
    [JsonPropertyName("indexAbsent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IndexAbsent { get; init; }
}

/// <summary>
/// Reference: an <see cref="IErasureStore"/> that needs the erasure request id (it writes
/// it into a durable log) and reports its counts per index generation.
/// <see cref="GdprDeletionPipeline"/> calls <see cref="EraseForReceiptAsync"/> instead of
/// <see cref="IErasureStore.EraseAsync"/> and prints the counts on the receipt.
/// </summary>
public interface IReceiptAwareErasureStore : IErasureStore
{
    /// <summary>
    /// Erase <paramref name="subjectId"/> under the request <paramref name="receiptId"/>
    /// and return one count per generation visited. Idempotent, like <see cref="IErasureStore.EraseAsync"/>.
    /// </summary>
    Task<IReadOnlyList<GenerationErasureCount>> EraseForReceiptAsync(
        string subjectId,
        string receiptId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// GDPR erasure as a registry operation: for EVERY index generation that is not
/// Collected, it opens the generation's physical index, deletes the subject's rows of
/// EVERY revision (Prepared, Validated, Published, Superseded, Rejected, and Collected
/// ones too, in case a collect crashed before its delete), tombstones the documents in
/// the document registry, and appends one <see cref="ErasureTombstone"/> per document
/// to the <see cref="IErasureTombstoneLog"/>. The receipt lists the rows erased per
/// generation (<see cref="ErasureStoreResult.Generations"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>The log is written first.</b> The tombstones are appended before any row is
/// deleted. A generation that is still being built, or one discovered later, cannot
/// publish the erased rows: <c>IndexGenerationLifecycle</c> re-applies every tombstone
/// past its watermark before the pointer moves, and a crash halfway through this store
/// leaves a log that a resumed run or the next publish completes.
/// </para>
/// <para>
/// <b>The watermark is not advanced.</b> <see cref="IIndexGenerationRegistry"/> moves
/// <see cref="IndexGeneration.ErasureWatermark"/> only with a state transition, and no
/// transition keeps the state. So a later publish or rollback of a generation this store
/// already erased re-applies the same tombstones: deleting a gone row is a no-op, and a
/// document re-created under an erased id in that generation is erased again (fail
/// closed) until a publish moves the watermark past the tombstone.
/// </para>
/// <para>
/// <b>Rows are addressed by tenant.</b> A document id is unique only within a tenant, so
/// the subject's tenant comes from <see cref="SubjectDataFootprint.TenantId"/> (or the
/// configured default). Without one the store refuses to run: guessing would erase
/// another tenant's document with the same id. Rows stamped with another tenant are never
/// touched. Unstamped legacy rows of the named document (no tenant, unreadable under a
/// retrieval context) are erased too. The tenant clause is part of the probe's store
/// filter, so other tenants' rows that share a document id cannot fill a probe page and
/// hide rows of the subject that no registry manifest lists.
/// </para>
/// <para>
/// A document in <see cref="SubjectDataFootprint.SourceDocumentIds"/> is erased whole and
/// tombstoned. A chunk in <see cref="SubjectDataFootprint.Chunks"/> that belongs to someone
/// else's document is erased alone, and its tombstone lists the chunk ids; that document
/// stays published. Discovered generations hold no index yet and are skipped: they replay
/// the whole log when they publish. A Failed generation whose physical index does not
/// exist (its preparation failed before the index was created, or it was dropped) holds
/// no rows either: it is skipped, its registry records are still tombstoned, and its line
/// on the receipt carries <see cref="GenerationErasureCount.IndexAbsent"/>. The absence is
/// recognized when <see cref="IGenerationIndexProvisioner.ExistsAsync"/> answers
/// <see langword="false"/> (every provisioner in this repository answers), and then the
/// generation is neither opened nor probed. For a provisioner that cannot tell (it answers
/// <see langword="null"/>), the generation is opened and the first probe's backend
/// not-found (gRPC <c>NotFound</c> from Qdrant, HTTP 404 from Azure AI Search) marks it
/// absent. Any other failure, including any exception from <c>Open</c>, and a missing
/// index in any other generation state, fails the erasure.
/// </para>
/// <para>
/// <b>Two probes.</b> The whole documents and the partially erased documents are probed
/// separately. Every row the whole-document probe returns is the subject's, so its full
/// pages always make progress: rows of a partial document that the subject does not own
/// cannot fill a page and stop the erasure before it reaches the whole documents. Inside
/// one partial document, a full page of rows the subject does not own still ends that
/// probe; the registry manifests delete the listed chunks it did not reach.
/// </para>
/// <para>
/// Verification (<see cref="CountRemainingAsync"/>) is at the query level, as for
/// <see cref="VectorStoreErasureStore"/>: no row of the subject is served by any
/// generation, and no erased document is still published in the registry.
/// </para>
/// <para>
/// <b>Exhaustive when the store can scroll.</b> A generation store that implements
/// <see cref="IVectorStoreScroll"/> (in memory, Qdrant, pgvector) is read with its own
/// cursor: every row the tenant-and-document filter matches is seen, so neither the
/// erasure nor the count depends on one probe page. A store without it is probed by
/// search; when a probe page comes back full and holds no row of the subject, later rows
/// of the subject could sit beyond it, so <see cref="CountRemainingAsync"/> throws
/// <see cref="ErasureVerificationInconclusiveException"/> instead of reporting zero, and
/// <see cref="GdprDeletionPipeline"/> records the store as unverified.
/// </para>
/// </remarks>
public sealed class GenerationAwareErasureStore : IReceiptAwareErasureStore
{
    /// <summary>The store name printed on the receipt by default.</summary>
    public const string DefaultName = "index-generations";

    /// <summary>The receipt id logged by <see cref="EraseAsync"/>, which is called without one.</summary>
    public const string UnscopedReceiptId = "unscoped";

    private const int RegistryWriteAttempts = 8;

    private readonly IIndexGenerationRegistry _generations;
    private readonly IGenerationIndexProvisioner _provisioner;
    private readonly IDocumentRegistry _documents;
    private readonly IErasureTombstoneLog _erasures;
    private readonly ISubjectDataInventory _inventory;
    private readonly ReadOnlyMemory<float> _probeVector;
    private readonly string? _defaultTenantId;
    private readonly int _pageSize;
    private readonly TimeProvider _time;

    /// <summary>Create the store.</summary>
    /// <param name="generations">The generation registry; every generation not Collected is erased.</param>
    /// <param name="provisioner">Opens each generation's physical index (never creates one).</param>
    /// <param name="documents">The document registry: the manifests of every revision, and the tombstones.</param>
    /// <param name="erasures">The erasure log that publish and rollback re-apply.</param>
    /// <param name="inventory">Where the subject's documents, chunks and tenant are read from.</param>
    /// <param name="probeVector">Any non-zero vector of the index dimension; only the filter decides what matches.</param>
    /// <param name="defaultTenantId">The tenant used when the footprint carries none (a single-tenant deployment).</param>
    /// <param name="pageSize">How many rows one probe search returns.</param>
    /// <param name="name">Store name printed on the receipt.</param>
    /// <param name="time">Clock for the tombstones; defaults to <see cref="TimeProvider.System"/>.</param>
    public GenerationAwareErasureStore(
        IIndexGenerationRegistry generations,
        IGenerationIndexProvisioner provisioner,
        IDocumentRegistry documents,
        IErasureTombstoneLog erasures,
        ISubjectDataInventory inventory,
        ReadOnlyMemory<float> probeVector,
        string? defaultTenantId = null,
        int pageSize = 1000,
        string name = DefaultName,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(generations);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(erasures);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (probeVector.IsEmpty)
        {
            throw new ArgumentException("The probe vector must have the index dimension.", nameof(probeVector));
        }
        _generations = generations;
        _provisioner = provisioner;
        _documents = documents;
        _erasures = erasures;
        _inventory = inventory;
        _probeVector = probeVector;
        _defaultTenantId = defaultTenantId;
        _pageSize = pageSize;
        _time = time ?? TimeProvider.System;
        Name = name;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public ErasureStage Stage => ErasureStage.Index;

    /// <inheritdoc />
    public ErasureEffect Effect => ErasureEffect.Erased;

    /// <inheritdoc />
    /// <remarks>Logs the tombstones under <see cref="UnscopedReceiptId"/>; the pipeline calls <see cref="EraseForReceiptAsync"/>.</remarks>
    public async Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default) =>
        (await EraseForReceiptAsync(subjectId, UnscopedReceiptId, cancellationToken).ConfigureAwait(false)).Sum(g => g.RowsErased);

    /// <inheritdoc />
    public async Task<IReadOnlyList<GenerationErasureCount>> EraseForReceiptAsync(
        string subjectId,
        string receiptId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        var target = await TargetAsync(subjectId, cancellationToken).ConfigureAwait(false);
        if (target.IsEmpty)
        {
            return [];
        }

        // 1. The log first: whatever happens below, a publish or rollback re-applies it.
        await AppendTombstonesAsync(target, receiptId, cancellationToken).ConfigureAwait(false);

        // 2. Every generation that can still serve or be published again.
        var counts = new List<GenerationErasureCount>();
        foreach (var generation in await ErasableGenerationsAsync(cancellationToken).ConfigureAwait(false))
        {
            var opened = await OpenOrSkipAsync(generation, cancellationToken).ConfigureAwait(false);
            var erased = opened is { } index ? await EraseRowsAsync(index, target, cancellationToken).ConfigureAwait(false) : null;
            foreach (var documentId in target.WholeDocuments)
            {
                await MarkErasedAsync(new DocumentKey(generation.Id, target.TenantId, documentId), cancellationToken).ConfigureAwait(false);
            }
            counts.Add(new GenerationErasureCount(generation.Id, generation.State, erased ?? 0) { IndexAbsent = erased is null });
        }
        return counts;
    }

    /// <inheritdoc />
    public async Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        var target = await TargetAsync(subjectId, cancellationToken).ConfigureAwait(false);
        if (target.IsEmpty)
        {
            return 0;
        }
        var remaining = 0;
        foreach (var generation in await ErasableGenerationsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await OpenOrSkipAsync(generation, cancellationToken).ConfigureAwait(false) is { } index)
            {
                var first = true;
                foreach (var documentIds in target.ProbeLegs)
                {
                    var probe = first
                        ? await FirstProbeAsync(index, target, documentIds, cancellationToken).ConfigureAwait(false)
                        : await ProbeAsync(index.Store, target, documentIds, cancellationToken).ConfigureAwait(false);
                    if (probe is not { } found)
                    {
                        break;   // the index turned out to be absent
                    }
                    first = false;
                    if (found.Keys.Count == 0 && !found.Exhaustive && found.Served >= _pageSize)
                    {
                        // A full page of rows the subject does not own: rows of the subject
                        // beyond it are not seen, so zero would be a claim nothing supports.
                        throw new ErasureVerificationInconclusiveException(Name, generation.Id, _pageSize);
                    }
                    remaining += found.Keys.Count;
                }
            }
            foreach (var documentId in target.WholeDocuments)
            {
                var record = await _documents.GetAsync(new DocumentKey(generation.Id, target.TenantId, documentId), cancellationToken).ConfigureAwait(false);
                if (record is { PublishedVersion: not null })
                {
                    remaining++;
                }
            }
        }
        return remaining;
    }

    private async Task<ErasureTarget> TargetAsync(string subjectId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        var footprint = await _inventory.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);
        var whole = footprint.SourceDocumentIds.ToHashSet(StringComparer.Ordinal);
        var partial = footprint.Chunks
            .Where(c => !whole.Contains(c.DocumentId))
            .GroupBy(c => c.DocumentId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlySet<string>)g.Select(c => c.ChunkId).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);
        if (whole.Count == 0 && partial.Count == 0)
        {
            return new ErasureTarget(string.Empty, whole, partial);
        }
        var tenant = footprint.TenantId ?? _defaultTenantId;
        if (string.IsNullOrWhiteSpace(tenant))
        {
            throw new InvalidOperationException(
                "The subject's tenant is unknown: a document id is unique only within a tenant, so the erasure cannot address the rows. " +
                "Record it in the inventory or configure a default tenant.");
        }
        return new ErasureTarget(tenant, whole, partial);
    }

    private async Task<IReadOnlyList<IndexGeneration>> ErasableGenerationsAsync(CancellationToken cancellationToken)
    {
        var list = new List<IndexGeneration>();
        await foreach (var generation in _generations.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (generation.State is not (IndexGenerationState.Collected or IndexGenerationState.Discovered))
            {
                list.Add(generation);
            }
        }
        return list;
    }

    // The generation's index, or null for a Failed generation whose index the provisioner
    // reports absent (its preparation failed before the index was created, or it was
    // dropped): it holds no rows, so there is nothing to erase or count. Open is called
    // only when the index exists or the provisioner cannot tell, and any exception it
    // throws propagates. When the provisioner cannot tell, the first probe of a Failed
    // generation may still find the index missing (FirstProbeAsync).
    private async Task<OpenedIndex?> OpenOrSkipAsync(IndexGeneration generation, CancellationToken cancellationToken)
    {
        bool? exists = null;
        if (generation.State == IndexGenerationState.Failed)
        {
            exists = await _provisioner.ExistsAsync(generation, cancellationToken).ConfigureAwait(false);
            if (exists == false)
            {
                return null;
            }
        }
        var mayBeMissing = generation.State == IndexGenerationState.Failed && exists is null;
        return new OpenedIndex(generation, _provisioner.Open(generation), mayBeMissing);
    }

    // The first probe of a generation, or null when the provisioner could not tell whether
    // the Failed generation's index exists and the backend now reports it missing. Any
    // other failure propagates.
    private async Task<ProbePage?> FirstProbeAsync(
        OpenedIndex index,
        ErasureTarget target,
        IReadOnlyCollection<string> documentIds,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ProbeAsync(index.Store, target, documentIds, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (index.MayBeMissing && IsIndexNotFound(ex))
        {
            return null;
        }
    }

    // A backend's "this index does not exist", for a provisioner that cannot answer
    // ExistsAsync: gRPC NotFound from Qdrant (a missing collection) or HTTP 404 from
    // Azure AI Search (a missing index), possibly wrapped.
    private static bool IsIndexNotFound(Exception ex) => ex switch
    {
        Grpc.Core.RpcException rpc when rpc.StatusCode == Grpc.Core.StatusCode.NotFound => true,
        Azure.RequestFailedException azure when azure.Status == 404 => true,
        _ => ex.InnerException is { } inner && IsIndexNotFound(inner),
    };

    private async Task AppendTombstonesAsync(ErasureTarget target, string receiptId, CancellationToken cancellationToken)
    {
        var logged = new HashSet<(string Document, string Chunks)>();
        await foreach (var t in _erasures.ReadSinceAsync(0, cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(t.ReceiptId, receiptId, StringComparison.Ordinal) && string.Equals(t.TenantId, target.TenantId, StringComparison.Ordinal))
            {
                logged.Add((t.DocumentId, ChunkSignature(t.ChunkIds)));
            }
        }

        var now = _time.GetUtcNow();
        foreach (var documentId in target.WholeDocuments.Order(StringComparer.Ordinal))
        {
            if (logged.Add((documentId, string.Empty)))
            {
                await _erasures.AppendAsync(new ErasureTombstone(0, receiptId, target.TenantId, documentId, [], now), cancellationToken).ConfigureAwait(false);
            }
        }
        foreach (var (documentId, chunkIds) in target.PartialDocuments.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            string[] ids = [.. chunkIds.Order(StringComparer.Ordinal)];
            if (logged.Add((documentId, ChunkSignature(ids))))
            {
                await _erasures.AppendAsync(new ErasureTombstone(0, receiptId, target.TenantId, documentId, ids, now), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string ChunkSignature(IEnumerable<string> chunkIds) => string.Join('\n', chunkIds.Order(StringComparer.Ordinal));

    // Deletes the manifest keys of every revision plus every row the probe finds, and
    // returns how many rows were present (the probe's count): deleting a gone key is a no-op.
    // Returns null when the generation is Failed and its physical index does not exist.
    private async Task<int?> EraseRowsAsync(OpenedIndex index, ErasureTarget target, CancellationToken cancellationToken)
    {
        var (generation, store, _) = index;
        var manifestKeys = new HashSet<StorageKey>();
        foreach (var documentId in target.AllDocuments)
        {
            var record = await _documents.GetAsync(new DocumentKey(generation.Id, target.TenantId, documentId), cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                continue;
            }
            target.PartialDocuments.TryGetValue(documentId, out var chunkIds);
            manifestKeys.UnionWith(record.Revisions
                .SelectMany(r => r.Chunks)
                .Where(c => chunkIds is null || chunkIds.Contains(c.ChunkId))
                .Select(c => c.StorageKey));
        }

        var erased = 0;
        var first = true;
        // The whole documents first, then the partial ones: a page of rows the subject does
        // not own (possible only in the partial leg) cannot end the whole-document probe.
        foreach (var documentIds in target.ProbeLegs)
        {
            for (var guard = 0; guard < 10_000; guard++)
            {
                var probe = first
                    ? await FirstProbeAsync(index, target, documentIds, cancellationToken).ConfigureAwait(false)
                    : await ProbeAsync(store, target, documentIds, cancellationToken).ConfigureAwait(false);
                if (probe is not { } found)
                {
                    return null;
                }
                first = false;
                var (served, page, exhaustive) = found;
                if (exhaustive)
                {
                    // The scroll saw every matching row: one delete erases them all.
                    await store.DeleteByStorageKeyAsync(page, cancellationToken).ConfigureAwait(false);
                    erased += page.Count;
                    manifestKeys.ExceptWith(page);
                    break;
                }
                if (page.Count == 0)
                {
                    // Nothing of the subject on this page: deleting cannot make progress.
                    break;
                }
                await store.DeleteByStorageKeyAsync(page, cancellationToken).ConfigureAwait(false);
                erased += page.Count;
                manifestKeys.ExceptWith(page);
                if (served < _pageSize)
                {
                    // A short page is the last one. Counted before the in-memory match: a full
                    // page of rows that do not match is not the end of the subject's rows.
                    break;
                }
            }
        }
        if (manifestKeys.Count > 0)
        {
            // Rows the probe did not serve (already gone, or beyond what a search returns).
            await store.DeleteByStorageKeyAsync(manifestKeys, cancellationToken).ConfigureAwait(false);
        }
        return erased;
    }

    // One probe over one leg (the whole documents, or the partial ones): how many rows the
    // store served, the keys of those that are the subject's, and whether that was every
    // matching row (a scroll) or one search page. The tenant is in the store filter, not
    // only in the in-memory match, so another tenant's rows with the same document id never
    // take a place on the page.
    private async Task<ProbePage> ProbeAsync(
        IVectorStore store,
        ErasureTarget target,
        IReadOnlyCollection<string> documentIds,
        CancellationToken cancellationToken)
    {
        string[] ids = [.. documentIds];
        var tenant = target.TenantId;
        var filter = MetadataFilter.Where(m => ids.Contains(m.Id) && (m.TenantId == tenant || m.TenantId == null));
        if (store is IVectorStoreScroll scroll)
        {
            var served = 0;
            var keys = new HashSet<StorageKey>();
            await foreach (var chunk in scroll.ScrollAsync(filter, cancellationToken).ConfigureAwait(false))
            {
                served++;
                if (target.Matches(chunk))
                {
                    keys.Add(chunk.StorageKey);
                }
            }
            return new ProbePage(served, [.. keys], Exhaustive: true);
        }
        var hits = await store.SearchAsync(_probeVector, _pageSize, filter, cancellationToken).ConfigureAwait(false);
        return new ProbePage(hits.Count, [.. hits
            .Select(h => h.Chunk)
            .Where(c => target.Matches(c))
            .Select(c => c.StorageKey)
            .Distinct()], Exhaustive: false);
    }

    // What one probe saw. Exhaustive: the store scrolled every matching row.
    private readonly record struct ProbePage(int Served, IReadOnlyList<StorageKey> Keys, bool Exhaustive);

    // Tombstone the document, then mark every revision Collected (its rows are gone).
    private async Task MarkErasedAsync(DocumentKey key, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= RegistryWriteAttempts; attempt++)
        {
            var record = await _documents.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (record is null || await TryMarkErasedAsync(record, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
        throw new InvalidOperationException(
            $"Could not record the erasure of '{key.TenantId}/{key.DocumentId}' in generation '{key.IndexGeneration}': the document registry kept changing.");
    }

    private async Task<bool> TryMarkErasedAsync(DocumentRecord record, CancellationToken cancellationToken)
    {
        var revision = record.Revision;
        if (!record.Tombstoned || record.PublishedVersion is not null)
        {
            var tombstoned = await _documents.TombstoneAsync(record.Key, revision, cancellationToken).ConfigureAwait(false);
            if (!tombstoned.Succeeded)
            {
                return false;
            }
            revision = tombstoned.Revision;
        }
        foreach (var version in record.Revisions.Select(r => r.Revision.Version).Distinct(StringComparer.Ordinal))
        {
            var current = await _documents.GetAsync(record.Key, cancellationToken).ConfigureAwait(false);
            var entry = current?.Revisions.FirstOrDefault(r => string.Equals(r.Revision.Version, version, StringComparison.Ordinal));
            if (current is null || entry is null || entry.State == PublicationState.Collected)
            {
                continue;
            }
            if (current.Revision != revision)
            {
                return false;
            }
            var collected = await _documents.SetStateAsync(record.Key, version, PublicationState.Collected, revision, "erased", cancellationToken)
                .ConfigureAwait(false);
            if (!collected.Succeeded)
            {
                return false;
            }
            revision = collected.Revision;
        }
        return true;
    }

    // A generation's opened index. MayBeMissing: the generation is Failed and the
    // provisioner could not tell whether its index exists.
    private sealed record OpenedIndex(IndexGeneration Generation, IVectorStore Store, bool MayBeMissing);

    private sealed record ErasureTarget(
        string TenantId,
        IReadOnlySet<string> WholeDocuments,
        IReadOnlyDictionary<string, IReadOnlySet<string>> PartialDocuments)
    {
        public bool IsEmpty => WholeDocuments.Count == 0 && PartialDocuments.Count == 0;

        public IEnumerable<string> AllDocuments => WholeDocuments.Concat(PartialDocuments.Keys);

        // The document ids of each probe, whole documents first; an empty leg is left out.
        public IEnumerable<IReadOnlyCollection<string>> ProbeLegs
        {
            get
            {
                if (WholeDocuments.Count > 0)
                {
                    yield return [.. WholeDocuments.Order(StringComparer.Ordinal)];
                }
                if (PartialDocuments.Count > 0)
                {
                    yield return [.. PartialDocuments.Keys.Order(StringComparer.Ordinal)];
                }
            }
        }

        // Rows of the subject: of the right document (and listed chunk), never stamped with
        // another tenant. An unstamped legacy row of the document is matched (fail closed).
        public bool Matches(DocumentChunk chunk)
        {
            var rowTenant = chunk.StorageKey.TenantId ?? chunk.Metadata.TenantId;
            if (rowTenant is not null && !string.Equals(rowTenant, TenantId, StringComparison.Ordinal))
            {
                return false;
            }
            if (WholeDocuments.Contains(chunk.DocumentId))
            {
                return true;
            }
            return PartialDocuments.TryGetValue(chunk.DocumentId, out var chunkIds) && chunkIds.Contains(chunk.ChunkId);
        }
    }
}

/// <summary>
/// An erasure store could not verify that the subject's rows are gone: a search probe
/// page came back full of rows the subject does not own, and the store has no cursor
/// (<see cref="IVectorStoreScroll"/>) to read past it. The store is left unverified,
/// so the erasure is reported as partial instead of complete.
/// </summary>
public sealed class ErasureVerificationInconclusiveException : InvalidOperationException
{
    /// <summary>Create the exception for <paramref name="storeName"/> and the generation it could not verify.</summary>
    /// <param name="storeName">The erasure store.</param>
    /// <param name="generationId">The generation it could not verify; <see langword="null"/> for a single-index store.</param>
    /// <param name="pageSize">The probe page size that came back full.</param>
    public ErasureVerificationInconclusiveException(string storeName, string? generationId, int pageSize)
        : base(Describe(storeName, generationId, pageSize))
    {
        StoreName = storeName;
        GenerationId = generationId;
    }

    /// <summary>Create the exception with a default message.</summary>
    public ErasureVerificationInconclusiveException()
        : this("unknown", null, 0)
    {
    }

    /// <summary>Create the exception with a message.</summary>
    public ErasureVerificationInconclusiveException(string message)
        : base(message)
    {
        StoreName = "unknown";
    }

    /// <summary>Create the exception with a message and an inner exception.</summary>
    public ErasureVerificationInconclusiveException(string message, Exception innerException)
        : base(message, innerException)
    {
        StoreName = "unknown";
    }

    /// <summary>The store that could not verify.</summary>
    public string StoreName { get; }

    /// <summary>The generation it could not verify; <see langword="null"/> for a single-index store.</summary>
    public string? GenerationId { get; }

    private static string Describe(string storeName, string? generationId, int pageSize)
    {
        var what = generationId is null ? "its index" : $"generation '{generationId}'";
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Erasure store '{storeName}' cannot verify {what}: a probe page of {pageSize} row(s) held no row of the subject and the store has no scroll cursor, so rows beyond it are unseen. Verify with the backend's scroll or count API, or raise the probe page size.");
    }
}
