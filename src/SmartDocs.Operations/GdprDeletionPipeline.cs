using SmartDocs.Operations.Compliance;

namespace SmartDocs.Operations;

/// <summary>An inbound GDPR Article 17 erasure request.</summary>
/// <param name="RequestId">Stable request id; also the resume key in the <see cref="IErasureJournal"/>.</param>
/// <param name="SubjectId">The data subject whose data is erased.</param>
/// <param name="RequestedBy">Who recorded the request (for example the DPO mailbox).</param>
/// <param name="ReceivedAt">When the request was received (starts the response deadline).</param>
/// <param name="Extension">
/// The extension notice sent to the subject, with its reason, or <see langword="null"/>.
/// </param>
public sealed record ErasureRequest(
    string RequestId,
    string SubjectId,
    string RequestedBy,
    DateTimeOffset ReceivedAt,
    ErasureExtension? Extension = null);

/// <summary>
/// GDPR Article 17 erasure over an inventory of stores. The pipeline does not take
/// a list of ids from the caller: each registered <see cref="IErasureStore"/> finds
/// the subject's records itself (through the <see cref="ISubjectDataInventory"/>),
/// erases them, and is then asked how many remain. A store counts as done only when
/// that verification returns zero, and the audit entry records, per store, what was
/// actually erased (or redacted) and verified, not what was requested.
/// </summary>
/// <remarks>
/// <para>
/// Order: <see cref="ErasureStage.Source"/> first, so a re-ingest or nightly batch
/// cannot bring the data back, then the retrieval indexes, then derived copies
/// (caches, memory, conversations), and the audit-log redaction last. A stage
/// starts only when every store of the previous stage is verified; otherwise the
/// run stops with <see cref="DeletionAuditEntry.Complete"/> set to
/// <see langword="false"/>.
/// </para>
/// <para>
/// Resumable and idempotent: each verified store result is written to the
/// <see cref="IErasureJournal"/> under the request id. Running the same request
/// again re-verifies the journaled stores (erasing again if data has come back)
/// and carries on with the rest.
/// </para>
/// <para>
/// What this does not cover: the deletion is verified at the level of what each
/// store serves. Stores that delete logically purge the bytes later (Qdrant marks
/// points deleted and its optimizer rewrites the segments afterwards; its WAL and
/// snapshots keep old points until they roll over). Backups and snapshots are out
/// of scope: re-apply the erasure log after any restore. The receipt attests to the
/// stores and keys the inventory listed, not that the erasure was exhaustive or
/// legally sufficient.
/// </para>
/// <para>
/// A store that implements <see cref="IReceiptAwareErasureStore"/> (the index
/// generations, <see cref="GenerationAwareErasureStore"/>) is called with the request
/// id, which it writes into the erasure tombstone log, and its per-generation counts
/// are recorded on the result (<see cref="ErasureStoreResult.Generations"/>) and printed
/// on the receipt.
/// </para>
/// </remarks>
public sealed class GdprDeletionPipeline
{
    private readonly IReadOnlyList<IErasureStore> _stores;
    private readonly IErasureJournal _journal;
    private readonly Action<DeletionAuditEntry> _audit;
    private readonly TimeProvider _time;

    /// <summary>Create the pipeline over a store inventory.</summary>
    /// <param name="stores">Every store that can hold the subject's data. Names must be unique.</param>
    /// <param name="audit">Receives the audit entry of every run, complete or not.</param>
    /// <param name="journal">Resume journal; defaults to an <see cref="InMemoryErasureJournal"/>.</param>
    /// <param name="timeProvider">Clock; defaults to <see cref="TimeProvider.System"/>.</param>
    public GdprDeletionPipeline(
        IEnumerable<IErasureStore> stores,
        Action<DeletionAuditEntry> audit,
        IErasureJournal? journal = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(stores);
        ArgumentNullException.ThrowIfNull(audit);
        var list = stores.ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("At least one erasure store is required.", nameof(stores));
        }
        var duplicate = list.GroupBy(s => s.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ArgumentException($"Erasure store name '{duplicate.Key}' is registered twice.", nameof(stores));
        }

        // Stable sort: stores keep their registration order inside a stage.
        _stores = [.. list.OrderBy(s => s.Stage)];
        _audit = audit;
        _journal = journal ?? new InMemoryErasureJournal();
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Erase <paramref name="request"/>'s subject from every store, stage by stage,
    /// verifying each store, and return (and audit) the per-store results.
    /// </summary>
    public async Task<DeletionAuditEntry> RunAsync(ErasureRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SubjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RequestedBy);

        var results = new List<ErasureStoreResult>();
        var complete = true;

        foreach (var stage in _stores.GroupBy(s => s.Stage))
        {
            var stageVerified = true;
            foreach (var store in stage)
            {
                var result = await ProcessAsync(request, store, cancellationToken).ConfigureAwait(false);
                await _journal.RecordAsync(request.RequestId, result, cancellationToken).ConfigureAwait(false);
                results.Add(result);
                stageVerified &= result.Verified;
            }
            if (!stageVerified)
            {
                // Do not erase derived copies while a source or index still holds
                // the data; they would be rebuilt from it.
                complete = false;
                break;
            }
        }

        var processed = results.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var entry = new DeletionAuditEntry(
            RequestId: request.RequestId,
            SubjectId: request.SubjectId,
            RequestedBy: request.RequestedBy,
            ReceivedAt: request.ReceivedAt,
            Extension: request.Extension,
            Stores: results,
            Complete: complete && results.Count == _stores.Count && results.TrueForAll(r => r.Verified),
            CompletedUtc: _time.GetUtcNow())
        {
            // Registered stores the run never reached: a later stage waits for every store
            // of the stage before it to verify.
            PendingStores = [.. _stores.Where(s => !processed.Contains(s.Name)).Select(s => s.Name)],
        };
        _audit(entry);
        return entry;
    }

    private async Task<ErasureStoreResult> ProcessAsync(
        ErasureRequest request,
        IErasureStore store,
        CancellationToken cancellationToken)
    {
        var previous = await _journal.GetAsync(request.RequestId, store.Name, cancellationToken).ConfigureAwait(false);
        var alreadyErased = previous is { Verified: true } ? previous.RecordsErased ?? previous.RecordsRedacted ?? 0 : 0;
        try
        {
            if (previous is { Verified: true })
            {
                var stillRemaining = await store.CountRemainingAsync(request.SubjectId, cancellationToken).ConfigureAwait(false);
                if (stillRemaining == 0)
                {
                    return previous;
                }
            }

            int affected;
            IReadOnlyList<GenerationErasureCount>? generations = null;
            if (store is IReceiptAwareErasureStore receiptAware)
            {
                // The request id becomes the receipt id of the store's durable log entries.
                var counts = await receiptAware.EraseForReceiptAsync(request.SubjectId, request.RequestId, cancellationToken).ConfigureAwait(false);
                affected = counts.Sum(c => c.RowsErased);
                generations = Merge(previous is { Verified: true } ? previous.Generations : null, counts);
            }
            else
            {
                affected = await store.EraseAsync(request.SubjectId, cancellationToken).ConfigureAwait(false);
            }
            var remaining = await store.CountRemainingAsync(request.SubjectId, cancellationToken).ConfigureAwait(false);
            return ErasureStoreResult.For(store, alreadyErased + affected, remaining, _time.GetUtcNow()) with { Generations = generations };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Recorded, not swallowed: the store stays unverified, the run stops
            // after this stage, and the next run of the same request retries it.
            return ErasureStoreResult.For(store, alreadyErased, remaining: null, _time.GetUtcNow()) with
            {
                Error = $"{ex.GetType().Name}: {ex.Message}",
                Generations = previous is { Verified: true } ? previous.Generations : null,
            };
        }
    }

    // A resumed run adds what it erased again to the counts journaled for each generation.
    private static IReadOnlyList<GenerationErasureCount> Merge(
        IReadOnlyList<GenerationErasureCount>? previous,
        IReadOnlyList<GenerationErasureCount> current)
    {
        if (previous is null || previous.Count == 0)
        {
            return current;
        }
        var merged = previous.ToList();
        foreach (var count in current)
        {
            var index = merged.FindIndex(p => string.Equals(p.GenerationId, count.GenerationId, StringComparison.Ordinal));
            if (index < 0)
            {
                merged.Add(count);
            }
            else
            {
                merged[index] = count with { RowsErased = merged[index].RowsErased + count.RowsErased };
            }
        }
        return merged;
    }
}

/// <summary>
/// One row in the GDPR erasure audit log: the request and, per store processed,
/// what was erased or redacted and whether the store verified empty afterwards.
/// </summary>
/// <param name="RequestId">The erasure request id.</param>
/// <param name="SubjectId">The data subject.</param>
/// <param name="RequestedBy">Who recorded the request.</param>
/// <param name="ReceivedAt">When the request was received.</param>
/// <param name="Extension">The extension notice (time and reason), if any.</param>
/// <param name="Stores">Per-store results, in processing order.</param>
/// <param name="Complete">
/// <see langword="true"/> when every registered store was processed and verified.
/// </param>
/// <param name="CompletedUtc">When this run finished.</param>
/// <remarks>
/// <see cref="Status"/> is <see cref="ErasureCompletion.Complete"/> only when every
/// registered store confirmed that none of the subject's records remain; any other run
/// is <see cref="ErasureCompletion.Partial"/> and names the stores that did not:
/// <see cref="FailingStores"/> (processed, then not verified: records remain, the store
/// failed, or its verification was inconclusive) and <see cref="PendingStores"/> (never
/// reached, because an earlier stage did not verify). A receipt is only issued for a
/// complete run.
/// </remarks>
public sealed record DeletionAuditEntry(
    string RequestId,
    string SubjectId,
    string RequestedBy,
    DateTimeOffset ReceivedAt,
    ErasureExtension? Extension,
    IReadOnlyList<ErasureStoreResult> Stores,
    bool Complete,
    DateTimeOffset CompletedUtc)
{
    /// <summary>Registered stores this run did not process; empty when it reached every store.</summary>
    public IReadOnlyList<string> PendingStores { get; init; } = [];

    /// <summary>Stores this run processed that did not verify empty, in processing order.</summary>
    public IReadOnlyList<string> FailingStores => [.. Stores.Where(s => !s.Verified).Select(s => s.Name)];

    /// <summary>Complete only when every registered store verified; otherwise partial.</summary>
    public ErasureCompletion Status =>
        Complete && FailingStores.Count == 0 && PendingStores.Count == 0 ? ErasureCompletion.Complete : ErasureCompletion.Partial;

    /// <summary>
    /// One line for the audit log: <c>complete (n stores verified)</c>, or <c>partial</c> with
    /// each failing store and why (records remaining, or the error) and the pending stores.
    /// </summary>
    public string Describe()
    {
        var ic = System.Globalization.CultureInfo.InvariantCulture;
        if (Status == ErasureCompletion.Complete)
        {
            return string.Create(ic, $"complete ({Stores.Count} store(s) verified)");
        }
        var failing = Stores.Where(s => !s.Verified).Select(s => s.Error is { } error
            ? $"{s.Name} ({error})"
            : string.Create(ic, $"{s.Name} ({s.Remaining} record(s) remain)"));
        var parts = new List<string> { "partial" };
        if (FailingStores.Count > 0)
        {
            parts.Add("failing: " + string.Join("; ", failing));
        }
        if (PendingStores.Count > 0)
        {
            parts.Add("pending: " + string.Join(", ", PendingStores));
        }
        return string.Join(" | ", parts);
    }
}

/// <summary>The outcome of an erasure run, as the audit log records it.</summary>
public enum ErasureCompletion
{
    /// <summary>Every registered store confirmed that none of the subject's records remain.</summary>
    Complete = 0,

    /// <summary>At least one registered store did not confirm: it failed, was inconclusive, still holds records, or was not reached.</summary>
    Partial = 1,
}
