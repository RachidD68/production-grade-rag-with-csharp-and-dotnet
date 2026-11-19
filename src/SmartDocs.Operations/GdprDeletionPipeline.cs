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

        var entry = new DeletionAuditEntry(
            RequestId: request.RequestId,
            SubjectId: request.SubjectId,
            RequestedBy: request.RequestedBy,
            ReceivedAt: request.ReceivedAt,
            Extension: request.Extension,
            Stores: results,
            Complete: complete && results.Count == _stores.Count,
            CompletedUtc: _time.GetUtcNow());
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
public sealed record DeletionAuditEntry(
    string RequestId,
    string SubjectId,
    string RequestedBy,
    DateTimeOffset ReceivedAt,
    ErasureExtension? Extension,
    IReadOnlyList<ErasureStoreResult> Stores,
    bool Complete,
    DateTimeOffset CompletedUtc);
