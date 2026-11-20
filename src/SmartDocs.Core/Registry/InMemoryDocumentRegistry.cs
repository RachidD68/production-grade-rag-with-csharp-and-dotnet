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
        CancellationToken cancellationToken = default) =>
        Write(key, expectedRevision, allowCreate: true, DocumentRegistryRules.Prepared(key, prepared));

    /// <inheritdoc />
    public Task<RegistryWriteResult> RecordRechunkedAsync(
        DocumentKey key,
        RevisionEntry prepared,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write(key, expectedRevision, allowCreate: false, DocumentRegistryRules.Rechunked(key, prepared));

    /// <inheritdoc />
    public Task<RegistryWriteResult> AcknowledgeSequenceAsync(
        DocumentKey key,
        long sourceSequence,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write(key, expectedRevision, allowCreate: true, DocumentRegistryRules.Acknowledged(sourceSequence));

    /// <inheritdoc />
    public Task<RegistryWriteResult> SetStateAsync(
        DocumentKey key,
        string version,
        PublicationState state,
        long expectedRevision,
        string? reason = null,
        CancellationToken cancellationToken = default) =>
        Write(key, expectedRevision, allowCreate: false, DocumentRegistryRules.StateSet(version, state, reason));

    /// <inheritdoc />
    public Task<RegistryWriteResult> PublishAsync(
        DocumentKey key,
        string version,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write(key, expectedRevision, allowCreate: false, DocumentRegistryRules.Published(version));

    /// <inheritdoc />
    public Task<RegistryWriteResult> TombstoneAsync(
        DocumentKey key,
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        Write(key, expectedRevision, allowCreate: false, DocumentRegistryRules.Tombstoned);

    private Task<RegistryWriteResult> Write(
        DocumentKey key,
        long expectedRevision,
        bool allowCreate,
        DocumentRegistryRules.Apply apply)
    {
        lock (_lock)
        {
            var (result, next) = DocumentRegistryRules.Write(
                key, _records.GetValueOrDefault(key), expectedRevision, allowCreate, _time.GetUtcNow(), apply);
            if (next is not null)
            {
                _records[key] = next;
            }
            return Task.FromResult(result);
        }
    }
}
