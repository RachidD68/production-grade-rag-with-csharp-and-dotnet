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
/// The records of a document registry and its compare-and-swap rules, shared by the file
/// writer and the lock-free reader. The rules are the same as
/// <see cref="InMemoryDocumentRegistry"/>'s. Not thread-safe: callers lock.
/// </summary>
internal sealed class DocumentRegistryState
{
    private const string RevisionConflict = "revision";
    private const string TombstonedReason = "The document was deleted or erased before this revision was published.";

    private readonly Dictionary<DocumentKey, DocumentRecord> _records = [];

    public int Count => _records.Count;

    /// <summary>Store <paramref name="record"/>, pruned (a record replayed from an older journal or snapshot is pruned on load).</summary>
    public void Put(DocumentRecord record) => _records[record.Key] = PruneCollected(record);

    /// <summary>
    /// Forget all but the newest <see cref="InMemoryDocumentRegistry.CollectedRevisionsKept"/>
    /// collected revisions: their rows are gone and nothing reads them, but each one would
    /// otherwise stay in every later journal line and snapshot. The order of the rest is kept.
    /// </summary>
    public static DocumentRecord PruneCollected(DocumentRecord record)
    {
        var collected = record.Revisions.Count(r => r.State == PublicationState.Collected);
        if (collected <= InMemoryDocumentRegistry.CollectedRevisionsKept)
        {
            return record;
        }
        var forgotten = record.Revisions
            .Where(r => r.State == PublicationState.Collected)
            .OrderBy(r => r.StateChangedUtc)
            .ThenBy(r => r.Revision.SourceSequence)
            .Take(collected - InMemoryDocumentRegistry.CollectedRevisionsKept)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        return record with { Revisions = [.. record.Revisions.Where(r => !forgotten.Contains(r))] };
    }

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
    /// Apply one compare-and-swap write. Returns the refusal, or the new record (not yet
    /// stored: the caller journals it first, then calls <see cref="Put"/>).
    /// </summary>
    public (RegistryWriteResult Result, DocumentRecord? Next) Write(
        DocumentKey key,
        long expectedRevision,
        bool allowCreate,
        DateTimeOffset now,
        Func<DocumentRecord, DateTimeOffset, (DocumentRecord? Next, string? Conflict)> apply)
    {
        ArgumentException.ThrowIfNullOrEmpty(key.IndexGeneration, nameof(key));
        ArgumentException.ThrowIfNullOrEmpty(key.TenantId, nameof(key));
        ArgumentException.ThrowIfNullOrEmpty(key.DocumentId, nameof(key));

        var exists = _records.TryGetValue(key, out var current);
        var actual = current?.Revision ?? 0;
        if (actual != expectedRevision)
        {
            return (new RegistryWriteResult(false, actual, RevisionConflict), null);
        }
        if (!exists && !allowCreate)
        {
            return (new RegistryWriteResult(false, actual, "not-found"), null);
        }

        var record = current ?? new DocumentRecord(key, 0, 0, null, false, [], now);
        var (next, conflict) = apply(record, now);
        if (next is null)
        {
            return (new RegistryWriteResult(false, actual, conflict), null);
        }

        next = PruneCollected(next) with { Revision = actual + 1, UpdatedUtc = now };
        return (new RegistryWriteResult(true, next.Revision), next);
    }

    public static Func<DocumentRecord, DateTimeOffset, (DocumentRecord?, string?)> Prepared(DocumentKey key, RevisionEntry prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        var revision = prepared.Revision;
        if (!string.Equals(revision.TenantId, key.TenantId, StringComparison.Ordinal)
            || !string.Equals(revision.DocumentId, key.DocumentId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Revision of '{revision.TenantId}/{revision.DocumentId}' cannot be recorded under '{key.TenantId}/{key.DocumentId}'.",
                nameof(prepared));
        }

        return (record, now) =>
        {
            if (revision.SourceSequence <= record.LastSourceSequence)
            {
                return (null, "stale-sequence");
            }
            if (record.Revisions.Any(r => r.State == PublicationState.Published
                && string.Equals(r.Revision.Version, revision.Version, StringComparison.Ordinal)))
            {
                return (null, "version-published");
            }
            var entry = prepared with { State = PublicationState.Prepared, StateChangedUtc = now };
            List<RevisionEntry> revisions = [.. record.Revisions.Where(r => !string.Equals(r.Revision.Version, revision.Version, StringComparison.Ordinal)), entry];
            return (record with { LastSourceSequence = revision.SourceSequence, Revisions = revisions }, null);
        };
    }

    public static Func<DocumentRecord, DateTimeOffset, (DocumentRecord?, string?)> Rechunked(DocumentKey key, RevisionEntry prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        var revision = prepared.Revision;
        if (!string.Equals(revision.TenantId, key.TenantId, StringComparison.Ordinal)
            || !string.Equals(revision.DocumentId, key.DocumentId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Revision of '{revision.TenantId}/{revision.DocumentId}' cannot be recorded under '{key.TenantId}/{key.DocumentId}'.",
                nameof(prepared));
        }

        return (record, now) =>
        {
            if (!IsRechunkOf(record, revision))
            {
                return (null, "stale-sequence");
            }
            var publishedAgain = string.Equals(record.PublishedVersion, revision.Version, StringComparison.Ordinal);
            List<RevisionEntry> revisions = [.. record.Revisions
                .Where(r => publishedAgain || !SameVersion(r, revision))
                .Select(r => IsPendingAt(r, revision.SourceSequence) && !SameVersion(r, revision)
                    ? r with { State = PublicationState.Rejected, StateChangedUtc = now, RejectionReason = RejectionReasons.SupersededByRechunk }
                    : r)];
            if (!publishedAgain)
            {
                revisions.Add(prepared with { State = PublicationState.Prepared, StateChangedUtc = now });
            }
            return (record with { Revisions = revisions }, null);
        };
    }

    /// <summary>
    /// True when <paramref name="revision"/> is another version of the newest source event
    /// whose revision is still pending (prepared or validated) and was never published.
    /// </summary>
    public static bool IsRechunkOf(DocumentRecord record, DocumentRevision revision) =>
        revision.SourceSequence == record.LastSourceSequence
        && record.Revisions.Any(r => IsPendingAt(r, revision.SourceSequence) && !SameVersion(r, revision))
        && !record.Revisions.Any(r => r.Revision.SourceSequence == revision.SourceSequence
            && r.State is PublicationState.Published or PublicationState.Superseded);

    private static bool IsPendingAt(RevisionEntry entry, long sequence) =>
        entry.Revision.SourceSequence == sequence && entry.State is PublicationState.Prepared or PublicationState.Validated;

    private static bool SameVersion(RevisionEntry entry, DocumentRevision revision) =>
        string.Equals(entry.Revision.Version, revision.Version, StringComparison.Ordinal);

    public static Func<DocumentRecord, DateTimeOffset, (DocumentRecord?, string?)> Acknowledged(long sourceSequence) =>
        (record, _) => sourceSequence <= record.LastSourceSequence
            ? (null, "stale-sequence")
            : (record with { LastSourceSequence = sourceSequence }, null);

    public static Func<DocumentRecord, DateTimeOffset, (DocumentRecord?, string?)> StateSet(string version, PublicationState state, string? reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        return (record, now) =>
        {
            var index = IndexOf(record, version);
            if (index < 0)
            {
                return (null, "unknown-version");
            }
            var entry = record.Revisions[index];
            if (!IsAllowed(entry.State, state))
            {
                return (null, "invalid-transition");
            }
            var updated = entry with { State = state, StateChangedUtc = now, RejectionReason = reason ?? entry.RejectionReason };
            List<RevisionEntry> copy = [.. record.Revisions];
            copy[index] = updated;
            return (record with { Revisions = copy }, null);
        };
    }

    public static Func<DocumentRecord, DateTimeOffset, (DocumentRecord?, string?)> Published(string version)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        return (record, now) =>
        {
            var index = IndexOf(record, version);
            if (index < 0)
            {
                return (null, "unknown-version");
            }
            if (record.Revisions[index].State != PublicationState.Validated)
            {
                return (null, "not-validated");
            }
            var revisions = record.Revisions
                .Select((r, i) => i == index
                    ? r with { State = PublicationState.Published, StateChangedUtc = now }
                    : r.State == PublicationState.Published ? r with { State = PublicationState.Superseded, StateChangedUtc = now } : r)
                .ToList();
            return (record with { PublishedVersion = version, Tombstoned = false, Revisions = revisions }, null);
        };
    }

    public static (DocumentRecord?, string?) Tombstoned(DocumentRecord record, DateTimeOffset now)
    {
        var revisions = record.Revisions
            .Select(r => r.State switch
                {
                    PublicationState.Published => r with { State = PublicationState.Superseded, StateChangedUtc = now },
                    // A revision still pending at the delete can never publish: the delete (or
                    // erasure) overtook it, and its rows may already be erased.
                    PublicationState.Prepared or PublicationState.Validated =>
                        r with { State = PublicationState.Rejected, StateChangedUtc = now, RejectionReason = TombstonedReason },
                    _ => r,
                })
            .ToList();
        return (record with { PublishedVersion = null, Tombstoned = true, Revisions = revisions }, null);
    }

    private static int IndexOf(DocumentRecord record, string version)
    {
        for (var i = 0; i < record.Revisions.Count; i++)
        {
            if (string.Equals(record.Revisions[i].Revision.Version, version, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool IsAllowed(PublicationState from, PublicationState to) => (from, to) switch
    {
        (PublicationState.Prepared, PublicationState.Validated) => true,
        (PublicationState.Prepared, PublicationState.Rejected) => true,
        (PublicationState.Validated, PublicationState.Rejected) => true,
        (PublicationState.Prepared or PublicationState.Validated or PublicationState.Rejected or PublicationState.Superseded,
            PublicationState.Collected) => true,
        _ => false,
    };
}
