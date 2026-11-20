using System.Runtime.CompilerServices;
using SmartDocs.Core.Documents;

namespace SmartDocs.Core.Registry;

/// <summary>
/// Reference, in-memory <see cref="IDocumentRegistry"/> for tests, samples and the
/// offline composition (<see cref="RegistryDurability.Volatile"/>: a restart forgets
/// everything). The compare-and-swap semantics are the same as the durable file registry's.
/// </summary>
/// <remarks>
/// Document-state moves allowed through <see cref="SetStateAsync"/>: Prepared to
/// Validated or Rejected; Validated to Rejected; Prepared, Validated, Rejected or
/// Superseded to Collected. Publishing goes through <see cref="PublishAsync"/> (from
/// Validated only), and Superseded is reached only through a publish or a tombstone. A
/// record keeps only the newest <see cref="CollectedRevisionsKept"/> collected revisions.
/// </remarks>
public sealed class InMemoryDocumentRegistry : IDocumentRegistry
{
    /// <summary>
    /// How many <see cref="PublicationState.Collected"/> revisions a record keeps (the newest
    /// ones, by state time); older ones are forgotten so a record, its journal line and the
    /// snapshot stay bounded. The durable file registry applies the same limit.
    /// </summary>
    public const int CollectedRevisionsKept = 8;

    private const string RevisionConflict = "revision";
    private const string TombstonedReason = "The document was deleted or erased before this revision was published.";

    private readonly Dictionary<DocumentKey, DocumentRecord> _records = [];
    private readonly Lock _lock = new();
    private readonly TimeProvider _time;

    /// <summary>Create an empty registry.</summary>
    /// <param name="time">Clock for the state-change stamps; the system clock by default.</param>
    public InMemoryDocumentRegistry(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <inheritdoc />
    public RegistryDurability Durability => RegistryDurability.Volatile;

    /// <inheritdoc />
    public Task<DocumentRecord?> GetAsync(DocumentKey key, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_records.GetValueOrDefault(key));
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<DocumentKey, string?>> GetPublishedVersionsAsync(
        IReadOnlyCollection<DocumentKey> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var result = new Dictionary<DocumentKey, string?>(keys.Count);
        lock (_lock)
        {
            foreach (var key in keys)
            {
                result[key] = _records.TryGetValue(key, out var record) ? record.PublishedVersion : null;
            }
        }
        return Task.FromResult<IReadOnlyDictionary<DocumentKey, string?>>(result);
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<StorageKey, string?>> GetOwnersAsync(
        string indexGeneration,
        IReadOnlyCollection<StorageKey> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(indexGeneration);
        ArgumentNullException.ThrowIfNull(keys);
        var wanted = keys.ToHashSet();
        var result = keys.Distinct().ToDictionary(k => k, _ => (string?)null);
        lock (_lock)
        {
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
        }
        return Task.FromResult<IReadOnlyDictionary<StorageKey, string?>>(result);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DocumentRecord> ListAsync(
        string indexGeneration,
        string? tenantId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(indexGeneration);
        DocumentRecord[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _records.Values
                .Where(r => string.Equals(r.Key.IndexGeneration, indexGeneration, StringComparison.Ordinal)
                    && (tenantId is null || string.Equals(r.Key.TenantId, tenantId, StringComparison.Ordinal)))
                .OrderBy(r => r.Key.TenantId, StringComparer.Ordinal)
                .ThenBy(r => r.Key.DocumentId, StringComparer.Ordinal)];
        }
        foreach (var record in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<RegistryWriteResult> RecordPreparedAsync(
        DocumentKey key,
        RevisionEntry prepared,
        long expectedRevision,
        CancellationToken cancellationToken = default)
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

        return Write(key, expectedRevision, allowCreate: true, (record, now) =>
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
        });
    }

    /// <inheritdoc />
    public Task<RegistryWriteResult> RecordRechunkedAsync(
        DocumentKey key,
        RevisionEntry prepared,
        long expectedRevision,
        CancellationToken cancellationToken = default)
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

        var sequence = revision.SourceSequence;
        bool IsPending(RevisionEntry r) =>
            r.Revision.SourceSequence == sequence && r.State is PublicationState.Prepared or PublicationState.Validated;
        bool OtherVersion(RevisionEntry r) => !string.Equals(r.Revision.Version, revision.Version, StringComparison.Ordinal);

        return Write(key, expectedRevision, allowCreate: false, (record, now) =>
        {
            if (sequence != record.LastSourceSequence
                || !record.Revisions.Any(r => IsPending(r) && OtherVersion(r))
                || record.Revisions.Any(r => r.Revision.SourceSequence == sequence
                    && r.State is PublicationState.Published or PublicationState.Superseded))
            {
                return (null, "stale-sequence");
            }
            var publishedAgain = string.Equals(record.PublishedVersion, revision.Version, StringComparison.Ordinal);
            List<RevisionEntry> revisions = [.. record.Revisions
                .Where(r => publishedAgain || OtherVersion(r))
                .Select(r => IsPending(r) && OtherVersion(r)
                    ? r with { State = PublicationState.Rejected, StateChangedUtc = now, RejectionReason = RejectionReasons.SupersededByRechunk }
                    : r)];
            if (!publishedAgain)
            {
                revisions.Add(prepared with { State = PublicationState.Prepared, StateChangedUtc = now });
            }
            return (record with { Revisions = revisions }, null);
        });
    }

    /// <inheritdoc />
    public Task<RegistryWriteResult> AcknowledgeSequenceAsync(
        DocumentKey key,
        long sourceSequence,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write(key, expectedRevision, allowCreate: true, (record, _) =>
            sourceSequence <= record.LastSourceSequence
                ? (null, "stale-sequence")
                : (record with { LastSourceSequence = sourceSequence }, null));

    /// <inheritdoc />
    public Task<RegistryWriteResult> SetStateAsync(
        DocumentKey key,
        string version,
        PublicationState state,
        long expectedRevision,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        return Write(key, expectedRevision, allowCreate: false, (record, now) =>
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
            return (record with { Revisions = Replace(record.Revisions, index, updated) }, null);
        });
    }

    /// <inheritdoc />
    public Task<RegistryWriteResult> PublishAsync(
        DocumentKey key,
        string version,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        return Write(key, expectedRevision, allowCreate: false, (record, now) =>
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
        });
    }

    /// <inheritdoc />
    public Task<RegistryWriteResult> TombstoneAsync(
        DocumentKey key,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write(key, expectedRevision, allowCreate: false, (record, now) =>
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
        });

    private Task<RegistryWriteResult> Write(
        DocumentKey key,
        long expectedRevision,
        bool allowCreate,
        Func<DocumentRecord, DateTimeOffset, (DocumentRecord? Next, string? Conflict)> apply)
    {
        ArgumentException.ThrowIfNullOrEmpty(key.IndexGeneration, nameof(key));
        ArgumentException.ThrowIfNullOrEmpty(key.TenantId, nameof(key));
        ArgumentException.ThrowIfNullOrEmpty(key.DocumentId, nameof(key));
        lock (_lock)
        {
            var exists = _records.TryGetValue(key, out var current);
            var actual = current?.Revision ?? 0;
            if (actual != expectedRevision)
            {
                return Task.FromResult(new RegistryWriteResult(false, actual, RevisionConflict));
            }
            if (!exists && !allowCreate)
            {
                return Task.FromResult(new RegistryWriteResult(false, actual, "not-found"));
            }

            var now = _time.GetUtcNow();
            var record = current ?? new DocumentRecord(key, 0, 0, null, false, [], now);
            var (next, conflict) = apply(record, now);
            if (next is null)
            {
                return Task.FromResult(new RegistryWriteResult(false, actual, conflict));
            }

            next = PruneCollected(next) with { Revision = actual + 1, UpdatedUtc = now };
            _records[key] = next;
            return Task.FromResult(new RegistryWriteResult(true, next.Revision));
        }
    }

    // Keep the newest CollectedRevisionsKept collected revisions; the order of the rest is kept.
    private static DocumentRecord PruneCollected(DocumentRecord record)
    {
        var collected = record.Revisions.Count(r => r.State == PublicationState.Collected);
        if (collected <= CollectedRevisionsKept)
        {
            return record;
        }
        var forgotten = record.Revisions
            .Where(r => r.State == PublicationState.Collected)
            .OrderBy(r => r.StateChangedUtc)
            .ThenBy(r => r.Revision.SourceSequence)
            .Take(collected - CollectedRevisionsKept)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        return record with { Revisions = [.. record.Revisions.Where(r => !forgotten.Contains(r))] };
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

    private static List<RevisionEntry> Replace(IReadOnlyList<RevisionEntry> revisions, int index, RevisionEntry entry)
    {
        List<RevisionEntry> copy = [.. revisions];
        copy[index] = entry;
        return copy;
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
