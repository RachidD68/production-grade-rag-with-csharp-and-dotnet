using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Conversations;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// An <see cref="IErasureStore"/> over a key-value style store: it reads the
/// subject's keys from the <see cref="ISubjectDataInventory"/>, deletes each key
/// that is still present, and verifies by probing every key again. Use it for any
/// store that can answer "does this key exist" and "delete this key" (source
/// blobs, a document table, a chunk lookup, a graph node, a cache entry).
/// </summary>
public sealed class KeyedErasureStore : IErasureStore
{
    private readonly ISubjectDataInventory _inventory;
    private readonly Func<SubjectDataFootprint, IEnumerable<string>> _keys;
    private readonly Func<string, CancellationToken, Task<bool>> _exists;
    private readonly Func<string, CancellationToken, Task> _delete;

    /// <summary>Create a keyed store adapter.</summary>
    /// <param name="name">Store name printed on the receipt.</param>
    /// <param name="stage">When the store is processed.</param>
    /// <param name="inventory">Where the subject's keys are read from.</param>
    /// <param name="keys">Selects this store's keys from the subject's footprint.</param>
    /// <param name="exists">Returns whether a key is still present (the verification probe).</param>
    /// <param name="delete">Deletes one key; must be a no-op for a missing key.</param>
    public KeyedErasureStore(
        string name,
        ErasureStage stage,
        ISubjectDataInventory inventory,
        Func<SubjectDataFootprint, IEnumerable<string>> keys,
        Func<string, CancellationToken, Task<bool>> exists,
        Func<string, CancellationToken, Task> delete)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(exists);
        ArgumentNullException.ThrowIfNull(delete);
        Name = name;
        Stage = stage;
        _inventory = inventory;
        _keys = keys;
        _exists = exists;
        _delete = delete;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public ErasureStage Stage { get; }

    /// <inheritdoc />
    public ErasureEffect Effect => ErasureEffect.Erased;

    /// <summary>
    /// The chunk lookup that serves <c>get_chunk</c>, the chunk resource and the
    /// citation auditor. <see cref="IChunkLookup"/> is read-only, so the caller
    /// supplies the removal for its implementation.
    /// </summary>
    public static KeyedErasureStore ForChunkLookup(
        IChunkLookup lookup,
        ISubjectDataInventory inventory,
        Func<string, CancellationToken, Task> remove,
        string name = "chunk-lookup")
    {
        ArgumentNullException.ThrowIfNull(lookup);
        return new KeyedErasureStore(
            name, ErasureStage.Index, inventory,
            f => f.Chunks.Select(c => c.ChunkId),
            async (id, ct) => await lookup.GetByIdAsync(id, ct).ConfigureAwait(false) is not null,
            remove);
    }

    /// <summary>
    /// Persisted conversation sessions (Ch 25 <see cref="IConversationStateStore"/>,
    /// Redis hot tier or its durable tier).
    /// </summary>
    public static KeyedErasureStore ForConversationState(
        IConversationStateStore conversations,
        ISubjectDataInventory inventory,
        string name = "conversation-state")
    {
        ArgumentNullException.ThrowIfNull(conversations);
        return new KeyedErasureStore(
            name, ErasureStage.Derived, inventory,
            f => f.ConversationIds,
            async (id, ct) => await conversations.GetAsync(id, ct).ConfigureAwait(false) is not null,
            (id, ct) => conversations.DeleteAsync(id, ct));
    }

    /// <summary>
    /// Graph entities extracted about the subject. <c>IGraphStore</c> exposes no
    /// delete, so the caller supplies the store-specific delete (for Neo4j a
    /// <c>MATCH (e {id: $id}) DETACH DELETE e</c>) and existence check.
    /// </summary>
    public static KeyedErasureStore ForGraph(
        ISubjectDataInventory inventory,
        Func<string, CancellationToken, Task<bool>> entityExists,
        Func<string, CancellationToken, Task> deleteEntity,
        string name = "graph-store") =>
        new(name, ErasureStage.Index, inventory, f => f.GraphEntityIds, entityExists, deleteEntity);

    /// <inheritdoc />
    public async Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        var erased = 0;
        foreach (var key in await KeysAsync(subjectId, cancellationToken).ConfigureAwait(false))
        {
            if (await _exists(key, cancellationToken).ConfigureAwait(false))
            {
                await _delete(key, cancellationToken).ConfigureAwait(false);
                erased++;
            }
        }
        return erased;
    }

    /// <inheritdoc />
    public async Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        var remaining = 0;
        foreach (var key in await KeysAsync(subjectId, cancellationToken).ConfigureAwait(false))
        {
            if (await _exists(key, cancellationToken).ConfigureAwait(false))
            {
                remaining++;
            }
        }
        return remaining;
    }

    private async Task<IReadOnlyList<string>> KeysAsync(string subjectId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        var footprint = await _inventory.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);
        return [.. _keys(footprint).Distinct(StringComparer.Ordinal)];
    }
}

/// <summary>
/// <see cref="IErasureStore"/> over an <see cref="IVectorStore"/>. It finds the
/// subject's points with a metadata pre-filtered search on the document ids in the
/// footprint, so it also catches chunks of the subject's documents that a later
/// re-ingest wrote under new chunk ids, deletes them, and verifies with the same
/// search.
/// </summary>
/// <remarks>
/// <para>
/// Matches are deleted by <see cref="StorageKey"/> through
/// <see cref="IVectorStore.DeleteByStorageKeyAsync"/>, so a tenant- or
/// version-stamped row is erased too, and every stored version counts once. Rows in
/// other index generations are out of this store's reach; erasure across
/// generations is a registry operation.
/// </para>
/// <para>
/// A point is matched when its document is one of the subject's source documents,
/// or when its chunk id is listed in the footprint (a chunk about the subject in
/// someone else's document).
/// </para>
/// <para>
/// <b>Tenants.</b> A document id is unique only within a tenant, so every match is
/// also restricted to <see cref="SubjectDataFootprint.TenantId"/>: only rows of that
/// tenant, plus unstamped legacy rows (no <c>TenantId</c>) of the named documents,
/// match, so on a shared multi-tenant store erasing one tenant's subject leaves another
/// tenant's document that reuses the id. When the footprint carries no tenant, only unstamped rows
/// (no <c>TenantId</c>) match, and the store fails closed: if any tenant-stamped row
/// of the named documents exists, <see cref="EraseAsync"/> and
/// <see cref="CountRemainingAsync"/> throw <see cref="InvalidOperationException"/>
/// instead of erasing nothing and verifying zero while the rows are still served.
/// Record the tenant (<see cref="InMemorySubjectDataInventory.SetTenant"/>) for every
/// subject of a multi-tenant deployment. This store sees one index generation only; for a
/// generation-aware deployment use <see cref="GenerationAwareErasureStore"/>.
/// </para>
/// <para>
/// Verification is at the query level: the store no longer returns the points.
/// Qdrant applies a point delete logically and removes the data physically later,
/// when its optimizer rewrites the segment, and the write-ahead log and any
/// snapshot keep the old points until they age out. Backups and snapshots are out
/// of scope of the receipt; re-apply the erasure log after any restore.
/// </para>
/// <para>
/// A store that implements <see cref="IVectorStoreScroll"/> is read with its cursor, so
/// the erasure and the count see every matching row. Over a store without one, a probe
/// page that comes back full with no row of the subject makes
/// <see cref="CountRemainingAsync"/> throw <see cref="ErasureVerificationInconclusiveException"/>:
/// the store is reported unverified rather than verified on what one page shows.
/// </para>
/// </remarks>
public sealed class VectorStoreErasureStore : IErasureStore
{
    private readonly IVectorStore _vector;
    private readonly ISubjectDataInventory _inventory;
    private readonly ReadOnlyMemory<float> _probeVector;
    private readonly int _pageSize;

    /// <summary>Create the adapter.</summary>
    /// <param name="vector">The vector store.</param>
    /// <param name="inventory">Where the subject's documents and chunks are read from.</param>
    /// <param name="probeVector">
    /// Any non-zero vector of the collection's dimension. Only the filter decides
    /// what matches; the vector just satisfies the search call.
    /// </param>
    /// <param name="pageSize">
    /// How many points one probe search returns. Keep it above the chunk count of
    /// the largest document the subject's chunks sit in: the probe filters by
    /// document, so other people's chunks of a shared document share the page.
    /// </param>
    /// <param name="name">Store name printed on the receipt; defaults to <c>vector-store</c>.</param>
    public VectorStoreErasureStore(
        IVectorStore vector,
        ISubjectDataInventory inventory,
        ReadOnlyMemory<float> probeVector,
        int pageSize = 1000,
        string name = "vector-store")
    {
        ArgumentNullException.ThrowIfNull(vector);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (probeVector.IsEmpty)
        {
            throw new ArgumentException("The probe vector must have the collection's dimension.", nameof(probeVector));
        }
        _vector = vector;
        _inventory = inventory;
        _probeVector = probeVector;
        _pageSize = pageSize;
        Name = name;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public ErasureStage Stage => ErasureStage.Index;

    /// <inheritdoc />
    public ErasureEffect Effect => ErasureEffect.Erased;

    /// <inheritdoc />
    public async Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        var footprint = await FootprintAsync(subjectId, cancellationToken).ConfigureAwait(false);
        var erased = 0;

        // Page through the matches: delete one page, search again, until a search
        // returns nothing new. The guard stops a store that ignores deletes. A store that
        // scrolls returns every match at once, so one pass erases them all.
        for (var guard = 0; guard < 10_000; guard++)
        {
            var (_, page, exhaustive) = await MatchesAsync(footprint, cancellationToken).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }
            await _vector.DeleteByStorageKeyAsync(page, cancellationToken).ConfigureAwait(false);
            erased += page.Count;
            if (exhaustive || page.Count < _pageSize)
            {
                break;
            }
        }
        return erased;
    }

    /// <inheritdoc />
    /// <exception cref="ErasureVerificationInconclusiveException">
    /// The store cannot scroll and a probe page came back full of rows the subject does
    /// not own, so rows of the subject beyond it are not seen.
    /// </exception>
    public async Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        var footprint = await FootprintAsync(subjectId, cancellationToken).ConfigureAwait(false);
        var (served, keys, exhaustive) = await MatchesAsync(footprint, cancellationToken).ConfigureAwait(false);
        if (keys.Count == 0 && !exhaustive && served >= _pageSize)
        {
            throw new ErasureVerificationInconclusiveException(Name, generationId: null, _pageSize);
        }
        return keys.Count;
    }

    private async Task<SubjectDataFootprint> FootprintAsync(string subjectId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        return await _inventory.GetAsync(subjectId, cancellationToken).ConfigureAwait(false);
    }

    // The subject's rows the store serves: how many rows the probe read, the subject's keys
    // among them, and whether the probe saw every matching row (a scroll) or one page.
    private async Task<(int Served, IReadOnlyList<StorageKey> Keys, bool Exhaustive)> MatchesAsync(
        SubjectDataFootprint footprint, CancellationToken cancellationToken)
    {
        var ownedDocs = footprint.SourceDocumentIds.ToHashSet(StringComparer.Ordinal);
        var listedChunks = footprint.Chunks.Select(c => c.ChunkId).ToHashSet(StringComparer.Ordinal);
        string[] docIds = [.. ownedDocs.Concat(footprint.Chunks.Select(c => c.DocumentId)).Distinct(StringComparer.Ordinal)];
        if (docIds.Length == 0)
        {
            return (0, [], true);
        }

        // A document id is unique only within a tenant: the tenant clause keeps another
        // tenant's document with the same id out of the match. Unstamped legacy rows
        // (TenantId == null compiles to is_empty) of the named documents match too, so
        // a first-edition row of the subject's document is never left behind while the
        // receipt verifies zero. A footprint with no tenant matches only unstamped rows.
        var tenant = footprint.TenantId;
        if (tenant is null)
        {
            await ThrowIfStampedRowsAsync(docIds, cancellationToken).ConfigureAwait(false);
        }
        var filter = tenant is null
            ? MetadataFilter.Where(m => docIds.Contains(m.Id) && m.TenantId == null)
            : MetadataFilter.Where(m => docIds.Contains(m.Id) && (m.TenantId == tenant || m.TenantId == null));
        bool IsSubjects(DocumentChunk c) =>
            (c.Metadata.TenantId is null || string.Equals(c.Metadata.TenantId, tenant, StringComparison.Ordinal))
            && (ownedDocs.Contains(c.DocumentId) || listedChunks.Contains(c.ChunkId));
        if (_vector is IVectorStoreScroll scroll)
        {
            var served = 0;
            var keys = new HashSet<StorageKey>();
            await foreach (var chunk in scroll.ScrollAsync(filter, cancellationToken).ConfigureAwait(false))
            {
                served++;
                if (IsSubjects(chunk))
                {
                    keys.Add(chunk.StorageKey);
                }
            }
            return (served, [.. keys], true);
        }
        var hits = await _vector.SearchAsync(_probeVector, _pageSize, filter, cancellationToken).ConfigureAwait(false);
        return (hits.Count, [.. hits
            .Select(h => h.Chunk)
            .Where(IsSubjects)
            .Select(c => c.StorageKey)
            .Distinct()], false);
    }

    // A footprint without a tenant can address only unstamped rows. A stamped row of a
    // named document may be the subject's (an inventory that never recorded the tenant)
    // or another tenant's document that reuses the id: the store cannot tell, so it
    // refuses rather than report a verified erasure of rows it never looked at.
    private async Task ThrowIfStampedRowsAsync(string[] docIds, CancellationToken cancellationToken)
    {
        var stamped = MetadataFilter.Where(m => docIds.Contains(m.Id) && m.TenantId != null);
        var hits = await _vector.SearchAsync(_probeVector, 1, stamped, cancellationToken).ConfigureAwait(false);
        if (hits.Count > 0)
        {
            throw new InvalidOperationException(
                "The subject's tenant is unknown and the store holds tenant-stamped rows of the subject's documents: " +
                "a document id is unique only within a tenant, so the erasure cannot address them. Record the tenant in the inventory.");
        }
    }
}

/// <summary>
/// Redacts the subject's rows in the audit log instead of deleting them: a row is
/// the subject's when its data subject (<c>AuditEntry.SubjectId</c>) or its
/// principal (<c>AuditEntry.UserId</c>) is the subject. The query, response and
/// claim text are replaced, citation titles and evidence section paths are blanked,
/// both ids and the text hashes are cleared, while the timestamp, retrieved chunk
/// ids, the evidence identity (ids, versions, chunk-text hashes and offsets, left
/// unredacted), citation targets and faithfulness score
/// stay as the minimal record of system behaviour. Whether a given audit row must
/// be kept, redacted or deleted is a legal decision (retention duties, GDPR
/// Article 17(3) exceptions); this is the engineering default.
/// </summary>
public sealed class AuditLogRedactionStore : IErasureStore
{
    private readonly InMemoryAuditRecordStore _audit;

    /// <summary>Create the adapter over the audit-record store.</summary>
    public AuditLogRedactionStore(InMemoryAuditRecordStore audit, string name = "audit-log")
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _audit = audit;
        Name = name;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public ErasureStage Stage => ErasureStage.AuditRedaction;

    /// <inheritdoc />
    public ErasureEffect Effect => ErasureEffect.Redacted;

    /// <inheritdoc />
    public Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_audit.RedactSubject(subjectId));

    /// <inheritdoc />
    public Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_audit.CountForSubject(subjectId));
}

/// <summary>
/// Removes the subject's grants from the <see cref="ConsentRegistry"/>. Register it
/// only when the controller does not need to keep proof of past consent; when it
/// does, leave the ledger out of the inventory and say so in the response to the
/// subject.
/// </summary>
public sealed class ConsentLedgerErasureStore : IErasureStore
{
    private readonly ConsentRegistry _consents;

    /// <summary>Create the adapter over the consent registry.</summary>
    public ConsentLedgerErasureStore(ConsentRegistry consents, string name = "consent-ledger")
    {
        ArgumentNullException.ThrowIfNull(consents);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _consents = consents;
        Name = name;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public ErasureStage Stage => ErasureStage.Derived;

    /// <inheritdoc />
    public ErasureEffect Effect => ErasureEffect.Erased;

    /// <inheritdoc />
    public Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default) =>
        _consents.ForgetAsync(subjectId, cancellationToken);

    /// <inheritdoc />
    public async Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default) =>
        (await _consents.GetCurrentAsync(subjectId, cancellationToken).ConfigureAwait(false)).Count;
}
