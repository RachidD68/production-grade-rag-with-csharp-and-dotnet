using Microsoft.Extensions.Logging;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Security.Abstractions;

namespace SmartDocs.Security.Retrieval;

/// <summary>
/// Authoritative chunk-id → tenant map. The vector store's metadata filter is
/// the first line of defense against cross-tenant leakage; this index is the
/// independent second check used by <see cref="TenantGuard"/>, so a single
/// mis-built filter cannot leak another tenant's data.
/// </summary>
public interface ITenantIndex
{
    /// <summary>
    /// Looks up the owning tenant for <paramref name="chunkId"/>. Returns false
    /// when the chunk is unknown (which the guard treats as "drop").
    /// </summary>
    bool TryGetTenant(string chunkId, out string tenant);
}

/// <summary>In-memory <see cref="ITenantIndex"/> backed by a dictionary.</summary>
public sealed class DictionaryTenantIndex : ITenantIndex
{
    private readonly IReadOnlyDictionary<string, string> _map;

    public DictionaryTenantIndex(IReadOnlyDictionary<string, string> chunkToTenant)
    {
        ArgumentNullException.ThrowIfNull(chunkToTenant);
        _map = chunkToTenant;
    }

    public bool TryGetTenant(string chunkId, out string tenant)
    {
        ArgumentNullException.ThrowIfNull(chunkId);
        if (_map.TryGetValue(chunkId, out var found))
        {
            tenant = found;
            return true;
        }
        tenant = string.Empty;
        return false;
    }
}

/// <summary>
/// The outcome of an ownership check: the results the independent index attributes to
/// the caller's tenant, and the denied ones with <see cref="DenialReason.WrongTenant"/>
/// or <see cref="DenialReason.UnknownOwnership"/>. Reference type, not printed.
/// </summary>
/// <param name="Owned">The results owned by the caller's tenant, in input order.</param>
/// <param name="Denied">The results withheld, with their reasons (never their text).</param>
public sealed record OwnershipVerification(IReadOnlyList<RetrievalResult> Owned, IReadOnlyList<DeniedEvidence> Denied);

/// <summary>
/// Post-retrieval cross-tenant leak guard. For every retrieved chunk it
/// re-checks the owning tenant against an authoritative ownership index
/// and drops any chunk that belongs to a different tenant (or is unknown),
/// raising a <c>tenant-leak-prevented</c> incident. This catches the case where
/// the store-side filter was bypassed, mis-built, or the chunk was injected.
/// </summary>
/// <remarks>
/// Two forms. The original chunk-id form reads a synchronous <see cref="ITenantIndex"/>.
/// The second-edition form, used inside <c>DisclosureGuard</c>, takes the owners that
/// one batched <c>IDocumentRegistryReader.GetOwnersAsync</c> call returned, keyed by
/// <see cref="StorageKey"/>, so a hit is never matched against its own vector-store payload.
/// </remarks>
public sealed partial class TenantGuard
{
    private readonly ITenantIndex? _chunkIndex;
    private readonly ISecurityAlertSink _alert;
    private readonly ILogger<TenantGuard>? _logger;

    public TenantGuard(
        ITenantIndex chunkIndex,
        ISecurityAlertSink alert,
        ILogger<TenantGuard>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(chunkIndex);
        ArgumentNullException.ThrowIfNull(alert);
        _chunkIndex = chunkIndex;
        _alert = alert;
        _logger = logger;
    }

    /// <summary>
    /// A guard for the registry-backed form only: the owners are passed to each
    /// <c>VerifyAsync(results, context, owners, ...)</c> call.
    /// </summary>
    public TenantGuard(ISecurityAlertSink alert, ILogger<TenantGuard>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(alert);
        _alert = alert;
        _logger = logger;
    }

    /// <summary>
    /// Returns only the results whose chunk is owned by
    /// <paramref name="expectedTenant"/>; raises an incident for each dropped chunk.
    /// </summary>
    public async Task<IReadOnlyList<RetrievalResult>> VerifyAsync(
        IReadOnlyList<RetrievalResult> results,
        string expectedTenant,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentException.ThrowIfNullOrEmpty(expectedTenant);
        if (_chunkIndex is null)
        {
            throw new InvalidOperationException(
                "This TenantGuard has no ITenantIndex; pass the registry owners to the RetrievalContext overload.");
        }

        var survivors = new List<RetrievalResult>(results.Count);
        foreach (var result in results)
        {
            var chunkId = result.Chunk.ChunkId;
            var known = _chunkIndex.TryGetTenant(chunkId, out var tenant);
            if (known && string.Equals(tenant, expectedTenant, StringComparison.Ordinal))
            {
                survivors.Add(result);
                continue;
            }

            var owner = known ? tenant : "<unknown>";
            await RaiseLeakAsync(chunkId, owner, expectedTenant, cancellationToken).ConfigureAwait(false);
        }

        return survivors;
    }

    /// <summary>
    /// Checks each result's <see cref="DocumentChunk.StorageKey"/> against
    /// <paramref name="owners"/>, the independent ownership index (registry manifests).
    /// An owner other than <see cref="RetrievalContext.TenantId"/> is
    /// <see cref="DenialReason.WrongTenant"/> and raises a <c>tenant-leak-prevented</c>
    /// incident. A missing or null owner is <see cref="DenialReason.UnknownOwnership"/>
    /// when <paramref name="requireOwnership"/> is true, and passes otherwise.
    /// </summary>
    /// <param name="results">The candidates, already past the metadata stage.</param>
    /// <param name="context">The caller's (effective) context.</param>
    /// <param name="owners">Owner tenant per storage key, from one batched registry call.</param>
    /// <param name="requireOwnership">Deny rows the index does not know.</param>
    /// <param name="cancellationToken">Cancels the incident fan-out.</param>
    public async Task<OwnershipVerification> VerifyAsync(
        IReadOnlyList<RetrievalResult> results,
        RetrievalContext context,
        IReadOnlyDictionary<StorageKey, string?> owners,
        bool requireOwnership = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(owners);

        var owned = new List<RetrievalResult>(results.Count);
        var denied = new List<DeniedEvidence>();
        foreach (var result in results)
        {
            var key = result.Chunk.StorageKey;
            var owner = owners.GetValueOrDefault(key);
            if (owner is null)
            {
                if (requireOwnership)
                {
                    denied.Add(new DeniedEvidence(result.ToEvidence(), DenialReason.UnknownOwnership));
                }
                else
                {
                    owned.Add(result);
                }
                continue;
            }
            if (string.Equals(owner, context.TenantId, StringComparison.Ordinal))
            {
                owned.Add(result);
                continue;
            }

            denied.Add(new DeniedEvidence(result.ToEvidence(), DenialReason.WrongTenant));
            await RaiseLeakAsync(key.ToString(), owner, context.TenantId, cancellationToken).ConfigureAwait(false);
        }

        return new OwnershipVerification(owned, denied);
    }

    /// <summary>
    /// Raise a <c>tenant-leak-prevented</c> incident for a row withheld from
    /// <paramref name="expectedTenant"/>. The detail names the row, never its text.
    /// </summary>
    private async Task RaiseLeakAsync(string rowId, string owner, string expectedTenant, CancellationToken cancellationToken)
    {
        if (_logger is not null)
        {
            Log.DroppedChunk(_logger, rowId, owner, expectedTenant);
        }

        await _alert.RaiseAsync(
            new SecurityIncident(
                Kind: "tenant-leak-prevented",
                Detail: $"Chunk '{rowId}' owned by '{owner}' was retrieved for tenant '{expectedTenant}' and dropped.",
                DetectedAtUtc: DateTimeOffset.UtcNow),
            cancellationToken).ConfigureAwait(false);
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
            Message = "Dropped chunk {ChunkId} owned by {Owner}; expected tenant {Expected}.")]
        public static partial void DroppedChunk(ILogger logger, string chunkId, string owner, string expected);
    }
}
