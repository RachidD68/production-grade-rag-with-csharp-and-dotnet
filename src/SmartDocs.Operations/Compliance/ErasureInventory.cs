using System.Collections.Concurrent;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// The order in which <see cref="GdprDeletionPipeline"/> processes stores. Lower
/// stages run first, and a stage only starts once every store of the previous
/// stage is erased <em>and verified</em>.
/// </summary>
public enum ErasureStage
{
    /// <summary>
    /// Source documents and their records. Erased first so that a re-ingest or a
    /// nightly batch cannot bring the derived copies back.
    /// </summary>
    Source = 0,

    /// <summary>Retrieval indexes built from the sources: vector store, sparse index, chunk lookup, graph.</summary>
    Index = 1,

    /// <summary>Derived copies: caches, summaries, agent memory, conversation state, consent ledger.</summary>
    Derived = 2,

    /// <summary>
    /// Audit records, redacted in place rather than deleted, so the minimal record
    /// the controller must keep survives without the subject's content.
    /// </summary>
    AuditRedaction = 3,
}

/// <summary>What an <see cref="IErasureStore"/> does to the subject's records.</summary>
public enum ErasureEffect
{
    /// <summary>The records are deleted from the store.</summary>
    Erased = 0,

    /// <summary>The records stay, with the subject's personal data replaced in place.</summary>
    Redacted = 1,
}

/// <summary>
/// One store that can hold data about a subject. The pipeline calls
/// <see cref="EraseAsync"/> and then <see cref="CountRemainingAsync"/>, and only
/// records the store as done when the remaining count is zero. Both calls must be
/// idempotent: running them again after a crash erases nothing new and reports
/// the same remaining count.
/// </summary>
public interface IErasureStore
{
    /// <summary>Stable store name, printed on the receipt and used as the journal key.</summary>
    string Name { get; }

    /// <summary>When the store is processed relative to the others.</summary>
    ErasureStage Stage { get; }

    /// <summary>Whether the store deletes or redacts the subject's records.</summary>
    ErasureEffect Effect { get; }

    /// <summary>
    /// Erase (or redact) every record of <paramref name="subjectId"/> the store
    /// holds and return how many records were actually present and removed. A
    /// second call returns 0.
    /// </summary>
    Task<int> EraseAsync(string subjectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Count the records of <paramref name="subjectId"/> the store still serves.
    /// Zero after a successful <see cref="EraseAsync"/>.
    /// </summary>
    Task<int> CountRemainingAsync(string subjectId, CancellationToken cancellationToken = default);
}

/// <summary>A chunk that carries a subject's data, with the document it belongs to.</summary>
/// <param name="ChunkId">The chunk id in the retrieval indexes.</param>
/// <param name="DocumentId">The parent document id (used to probe the vector store).</param>
public sealed record SubjectChunk(string ChunkId, string DocumentId);

/// <summary>
/// Where one subject's data lives, as recorded at ingestion and at runtime. The
/// erasure stores read their keys from this footprint instead of trusting a list
/// of ids passed in with the request.
/// </summary>
/// <param name="SubjectId">The data subject.</param>
/// <param name="SourceDocumentIds">Documents that belong to the subject and are erased whole.</param>
/// <param name="Chunks">Every chunk carrying the subject's data, including the chunks of those documents.</param>
/// <param name="GraphEntityIds">Graph entities extracted about the subject.</param>
/// <param name="ConversationIds">Persisted conversation sessions of the subject.</param>
public sealed record SubjectDataFootprint(
    string SubjectId,
    IReadOnlyList<string> SourceDocumentIds,
    IReadOnlyList<SubjectChunk> Chunks,
    IReadOnlyList<string> GraphEntityIds,
    IReadOnlyList<string> ConversationIds)
{
    /// <summary>
    /// The tenant (controller) whose data subject this is, when the inventory records it.
    /// Stores that address rows by tenant (<see cref="GenerationAwareErasureStore"/>) need it:
    /// a document id is unique only within a tenant.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>An empty footprint for a subject the inventory does not know.</summary>
    public static SubjectDataFootprint Empty(string subjectId) => new(subjectId, [], [], [], []);
}

/// <summary>
/// The inventory of where each subject's data lives. In production this is a
/// durable table written by the ingestion pipeline (document owner, chunk ids,
/// extracted entities) and by the API (conversation ids); it plays the role of the
/// lineage record the erasure path needs. The receipt attests to the stores and
/// keys this inventory listed, so its completeness bounds what the receipt means.
/// </summary>
/// <remarks>
/// The inventory keeps the identifiers after erasure so the verification can be
/// re-run (and so a restored backup can be re-erased). The identifiers are
/// pseudonymous references, not content; prune them once the request's retention
/// period ends.
/// </remarks>
public interface ISubjectDataInventory
{
    /// <summary>The footprint of <paramref name="subjectId"/>, or an empty one when unknown.</summary>
    Task<SubjectDataFootprint> GetAsync(string subjectId, CancellationToken cancellationToken = default);
}

/// <summary>In-memory <see cref="ISubjectDataInventory"/> for samples and tests.</summary>
public sealed class InMemorySubjectDataInventory : ISubjectDataInventory
{
    private sealed class Entry
    {
        public HashSet<string> Documents { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, SubjectChunk> Chunks { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Entities { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Conversations { get; } = new(StringComparer.Ordinal);
        public string? Tenant { get; set; }
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private Entry For(string subjectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        return _entries.GetOrAdd(subjectId, _ => new Entry());
    }

    /// <summary>
    /// Record the tenant the subject belongs to (one tenant per subject). The footprint
    /// carries it as <see cref="SubjectDataFootprint.TenantId"/>.
    /// </summary>
    public void SetTenant(string subjectId, string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var e = For(subjectId);
        lock (e) { e.Tenant = tenantId; }
    }

    /// <summary>Record a document that belongs to the subject.</summary>
    public void AddSourceDocument(string subjectId, string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        var e = For(subjectId);
        lock (e) { e.Documents.Add(documentId); }
    }

    /// <summary>Record a chunk that carries the subject's data.</summary>
    public void AddChunk(string subjectId, string chunkId, string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkId);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        var e = For(subjectId);
        lock (e) { e.Chunks[chunkId] = new SubjectChunk(chunkId, documentId); }
    }

    /// <summary>Record a graph entity extracted about the subject.</summary>
    public void AddGraphEntity(string subjectId, string entityId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        var e = For(subjectId);
        lock (e) { e.Entities.Add(entityId); }
    }

    /// <summary>Record a conversation session of the subject.</summary>
    public void AddConversation(string subjectId, string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        var e = For(subjectId);
        lock (e) { e.Conversations.Add(conversationId); }
    }

    /// <inheritdoc />
    public Task<SubjectDataFootprint> GetAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        if (!_entries.TryGetValue(subjectId, out var e))
        {
            return Task.FromResult(SubjectDataFootprint.Empty(subjectId));
        }
        lock (e)
        {
            return Task.FromResult(new SubjectDataFootprint(
                subjectId,
                [.. e.Documents.Order(StringComparer.Ordinal)],
                [.. e.Chunks.Values.OrderBy(c => c.ChunkId, StringComparer.Ordinal)],
                [.. e.Entities.Order(StringComparer.Ordinal)],
                [.. e.Conversations.Order(StringComparer.Ordinal)])
            {
                TenantId = e.Tenant,
            });
        }
    }
}

/// <summary>
/// Remembers, per erasure request, which stores were erased and verified, so a
/// pipeline run that crashed or was cancelled resumes where it stopped instead of
/// starting over. Production backs this with a durable table keyed by request id.
/// </summary>
public interface IErasureJournal
{
    /// <summary>The recorded result for <paramref name="storeName"/> in <paramref name="requestId"/>, if any.</summary>
    Task<ErasureStoreResult?> GetAsync(string requestId, string storeName, CancellationToken cancellationToken = default);

    /// <summary>Record (or overwrite) the result of one store for one request.</summary>
    Task RecordAsync(string requestId, ErasureStoreResult result, CancellationToken cancellationToken = default);
}

/// <summary>In-memory <see cref="IErasureJournal"/> (the default; lost on restart).</summary>
public sealed class InMemoryErasureJournal : IErasureJournal
{
    private readonly ConcurrentDictionary<(string RequestId, string Store), ErasureStoreResult> _results = new();

    /// <inheritdoc />
    public Task<ErasureStoreResult?> GetAsync(string requestId, string storeName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        _results.TryGetValue((requestId, storeName), out var result);
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public Task RecordAsync(string requestId, ErasureStoreResult result, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(result);
        _results[(requestId, result.Name)] = result;
        return Task.CompletedTask;
    }
}
