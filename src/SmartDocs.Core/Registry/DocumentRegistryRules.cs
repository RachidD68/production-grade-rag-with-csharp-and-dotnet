using SmartDocs.Core.Documents;

namespace SmartDocs.Core.Registry;

/// <summary>
/// The compare-and-swap rules of a document registry, in one place: the
/// <see cref="InMemoryDocumentRegistry"/> and the durable file registry (SmartDocs.Ingestion)
/// both apply them, so the two cannot drift. Pure functions over <see cref="DocumentRecord"/>;
/// callers own the storage and the lock.
/// </summary>
internal static class DocumentRegistryRules
{
    /// <summary>One write: the record before it and the clock, to the record after it or a conflict.</summary>
    public delegate (DocumentRecord? Next, string? Conflict) Apply(DocumentRecord record, DateTimeOffset now);

    private const string RevisionConflict = "revision";
    private const string TombstonedReason = "The document was deleted or erased before this revision was published.";

    /// <summary>
    /// Apply one compare-and-swap write to <paramref name="current"/> (null when the key has no
    /// record). Returns the refusal, or the new record, pruned and with its revision bumped; the
    /// caller stores it (after journaling it, for a durable registry).
    /// </summary>
    public static (RegistryWriteResult Result, DocumentRecord? Next) Write(
        DocumentKey key,
        DocumentRecord? current,
        long expectedRevision,
        bool allowCreate,
        DateTimeOffset now,
        Apply apply)
    {
        ArgumentException.ThrowIfNullOrEmpty(key.IndexGeneration, nameof(key));
        ArgumentException.ThrowIfNullOrEmpty(key.TenantId, nameof(key));
        ArgumentException.ThrowIfNullOrEmpty(key.DocumentId, nameof(key));

        var actual = current?.Revision ?? 0;
        if (actual != expectedRevision)
        {
            return (new RegistryWriteResult(false, actual, RevisionConflict), null);
        }
        if (current is null && !allowCreate)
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

    /// <summary>
    /// Forget all but the newest <see cref="InMemoryDocumentRegistry.CollectedRevisionsKept"/>
    /// collected revisions (by state time, then sequence): their rows are gone and nothing reads
    /// them, but each one would otherwise stay in every later journal line and snapshot. The
    /// order of the rest is kept.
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

    /// <summary>The <see cref="IDocumentRegistry.RecordPreparedAsync"/> write.</summary>
    /// <exception cref="ArgumentException">The revision belongs to another tenant or document.</exception>
    public static Apply Prepared(DocumentKey key, RevisionEntry prepared)
    {
        var revision = RevisionOf(key, prepared);
        return (record, now) =>
        {
            if (revision.SourceSequence <= record.LastSourceSequence)
            {
                return (null, "stale-sequence");
            }
            if (record.Revisions.Any(r => r.State == PublicationState.Published && SameVersion(r, revision)))
            {
                return (null, "version-published");
            }
            var entry = prepared with { State = PublicationState.Prepared, StateChangedUtc = now };
            List<RevisionEntry> revisions = [.. record.Revisions.Where(r => !SameVersion(r, revision)), entry];
            return (record with { LastSourceSequence = revision.SourceSequence, Revisions = revisions }, null);
        };
    }

    /// <summary>The <see cref="IDocumentRegistry.RecordRechunkedAsync"/> write (the rechunk transition).</summary>
    /// <exception cref="ArgumentException">The revision belongs to another tenant or document.</exception>
    public static Apply Rechunked(DocumentKey key, RevisionEntry prepared)
    {
        var revision = RevisionOf(key, prepared);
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

    /// <summary>The <see cref="IDocumentRegistry.AcknowledgeSequenceAsync"/> write.</summary>
    public static Apply Acknowledged(long sourceSequence) =>
        (record, _) => sourceSequence <= record.LastSourceSequence
            ? (null, "stale-sequence")
            : (record with { LastSourceSequence = sourceSequence }, null);

    /// <summary>The <see cref="IDocumentRegistry.SetStateAsync"/> write.</summary>
    public static Apply StateSet(string version, PublicationState state, string? reason)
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
            List<RevisionEntry> copy = [.. record.Revisions];
            copy[index] = entry with { State = state, StateChangedUtc = now, RejectionReason = reason ?? entry.RejectionReason };
            return (record with { Revisions = copy }, null);
        };
    }

    /// <summary>The <see cref="IDocumentRegistry.PublishAsync"/> write.</summary>
    public static Apply Published(string version)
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

    /// <summary>The <see cref="IDocumentRegistry.TombstoneAsync"/> write.</summary>
    public static (DocumentRecord? Next, string? Conflict) Tombstoned(DocumentRecord record, DateTimeOffset now)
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

    private static DocumentRevision RevisionOf(DocumentKey key, RevisionEntry prepared)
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
        return revision;
    }

    private static bool IsPendingAt(RevisionEntry entry, long sequence) =>
        entry.Revision.SourceSequence == sequence && entry.State is PublicationState.Prepared or PublicationState.Validated;

    private static bool SameVersion(RevisionEntry entry, DocumentRevision revision) =>
        string.Equals(entry.Revision.Version, revision.Version, StringComparison.Ordinal);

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

    // Prepared to Validated or Rejected; Validated to Rejected; Prepared, Validated, Rejected or
    // Superseded to Collected. Published and Superseded are reached only through a publish or a tombstone.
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
