using System.Text.Json.Serialization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Persistence;

namespace SmartDocs.Ingestion.Registry;

/// <summary>
/// One journal operation of the file document registry: the operation name (for a human
/// reading the journal) and the whole record after it. Applying an op is a put, so it is
/// idempotent on its own; the journal's sequence filter makes replay exactly-once anyway.
/// </summary>
internal sealed record RegistryOp(string Op, DocumentRecord Record);

/// <summary>The snapshot state of the file document registry.</summary>
internal sealed record RegistrySnapshotState(IReadOnlyList<DocumentRecord> Records);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    IgnoreReadOnlyProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JournalLine<RegistryOp>))]
[JsonSerializable(typeof(JournalSnapshot<RegistrySnapshotState>))]
internal sealed partial class RegistryJsonContext : JsonSerializerContext;

/// <summary>
/// The records of a document registry, shared by the file writer and the lock-free reader.
/// The compare-and-swap rules live in <see cref="DocumentRegistryRules"/> (SmartDocs.Core), the
/// same code <see cref="InMemoryDocumentRegistry"/> runs. Not thread-safe: callers lock.
/// </summary>
internal sealed class DocumentRegistryState
{
    private readonly Dictionary<DocumentKey, DocumentRecord> _records = [];

    public int Count => _records.Count;

    /// <summary>Store <paramref name="record"/>, pruned (a record replayed from an older journal or snapshot is pruned on load).</summary>
    public void Put(DocumentRecord record) => _records[record.Key] = PruneCollected(record);

    /// <summary>The shared pruning rule: <see cref="DocumentRegistryRules.PruneCollected"/>.</summary>
    public static DocumentRecord PruneCollected(DocumentRecord record) => DocumentRegistryRules.PruneCollected(record);

    public RegistrySnapshotState ToSnapshot() =>
        new([.. _records.Values
            .OrderBy(r => r.Key.IndexGeneration, StringComparer.Ordinal)
            .ThenBy(r => r.Key.TenantId, StringComparer.Ordinal)
            .ThenBy(r => r.Key.DocumentId, StringComparer.Ordinal)]);

    public static DocumentRegistryState From(RegistrySnapshotState? snapshot)
    {
        var state = new DocumentRegistryState();
        foreach (var record in snapshot?.Records ?? [])
        {
            state.Put(record);
        }
        return state;
    }

    public DocumentRecord? Get(DocumentKey key) => _records.GetValueOrDefault(key);

    public Dictionary<DocumentKey, string?> PublishedVersions(IReadOnlyCollection<DocumentKey> keys)
    {
        var result = new Dictionary<DocumentKey, string?>(keys.Count);
        foreach (var key in keys)
        {
            result[key] = _records.TryGetValue(key, out var record) ? record.PublishedVersion : null;
        }
        return result;
    }

    public Dictionary<StorageKey, string?> Owners(string indexGeneration, IReadOnlyCollection<StorageKey> keys)
    {
        var wanted = keys.ToHashSet();
        var result = keys.Distinct().ToDictionary(k => k, _ => (string?)null);
        foreach (var record in _records.Values)
        {
            if (!string.Equals(record.Key.IndexGeneration, indexGeneration, StringComparison.Ordinal))
            {
                continue;
            }
            foreach (var entry in record.Revisions)
            {
                if (entry.State == PublicationState.Collected)
                {
                    continue;   // its rows are gone: ownership is unknown again
                }
                foreach (var chunk in entry.Chunks)
                {
                    if (wanted.Contains(chunk.StorageKey))
                    {
                        result[chunk.StorageKey] = record.Key.TenantId;
                    }
                }
            }
        }
        return result;
    }

    public DocumentRecord[] List(string indexGeneration, string? tenantId) =>
        [.. _records.Values
            .Where(r => string.Equals(r.Key.IndexGeneration, indexGeneration, StringComparison.Ordinal)
                && (tenantId is null || string.Equals(r.Key.TenantId, tenantId, StringComparison.Ordinal)))
            .OrderBy(r => r.Key.TenantId, StringComparer.Ordinal)
            .ThenBy(r => r.Key.DocumentId, StringComparer.Ordinal)];

    /// <summary>
    /// Apply one compare-and-swap write (<see cref="DocumentRegistryRules.Write"/>). Returns the
    /// refusal, or the new record (not yet stored: the caller journals it first, then calls <see cref="Put"/>).
    /// </summary>
    public (RegistryWriteResult Result, DocumentRecord? Next) Write(
        DocumentKey key,
        long expectedRevision,
        bool allowCreate,
        DateTimeOffset now,
        DocumentRegistryRules.Apply apply) =>
        DocumentRegistryRules.Write(key, _records.GetValueOrDefault(key), expectedRevision, allowCreate, now, apply);

    /// <summary>The shared rechunk test: <see cref="DocumentRegistryRules.IsRechunkOf"/>.</summary>
    public static bool IsRechunkOf(DocumentRecord record, DocumentRevision revision) =>
        DocumentRegistryRules.IsRechunkOf(record, revision);
}
