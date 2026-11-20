using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Security.Abstractions;
using SmartDocs.Security.Retrieval;

namespace SmartDocs.Security.Authorization;

/// <summary>Options of the <see cref="DisclosureGuard"/>. Reference type, not printed.</summary>
public sealed record DisclosureGuardOptions
{
    /// <summary>
    /// Revocation SLA: a revoked grant is denied at every boundary no later than this
    /// after the entitlement source changes. <see cref="TimeSpan.Zero"/> means no cache.
    /// </summary>
    public TimeSpan EntitlementCacheTtl { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most (tenant, subject) entries the entitlement cache holds. When it is full,
    /// expired entries are dropped first; a subject that still does not fit is read from
    /// the source on every call instead of being cached.
    /// </summary>
    public int EntitlementCacheSizeLimit { get; init; } = 10_000;

    /// <summary>
    /// Deny rows the ownership index (the document registry) does not know. Only the
    /// offline demo turns it off, and then it may run without a registry.
    /// </summary>
    public bool RequireOwnershipIndex { get; init; } = true;
}

/// <summary>
/// The one audited disclosure rule, run at every trust crossing (store exit, retriever
/// exit, external reranker, cache hit, answer replay, MCP and agent tool output, memory).
/// </summary>
/// <remarks>
/// <para>For each call, in order:</para>
/// <list type="number">
/// <item>Re-read the subject's entitlements (cached per tenant and subject for at most
/// <see cref="DisclosureGuardOptions.EntitlementCacheTtl"/>, in a cache bounded by
/// <see cref="DisclosureGuardOptions.EntitlementCacheSizeLimit"/>; an unknown subject is
/// never cached, so a later grant is seen on the next call). An unknown or disabled
/// subject is denied everything with <see cref="DenialReason.SubjectDisabled"/>, before
/// any context is rebuilt. A changed policy version yields
/// <c>ctx.WithEntitlements(current)</c> as the effective context and
/// <see cref="DisclosureResult.EntitlementsChanged"/> = true.</item>
/// <item>Classify each candidate's metadata under the effective context
/// (<see cref="DenialClassifier"/>: ownership stamp, tenant, clearance, scope, group).</item>
/// <item>Ownership: ONE batched <see cref="IDocumentRegistryReader.GetOwnersAsync"/>
/// for the survivors, checked by <see cref="TenantGuard"/> against that independent
/// index, never against the row's own payload.</item>
/// <item>Published version: ONE <see cref="IDocumentRegistryReader.GetPublishedVersionsAsync"/>
/// for the page. A row whose <see cref="DocumentMetadata.DocumentVersion"/> is not the
/// published one (prepared, superseded or tombstoned) is <see cref="DenialReason.UnpublishedVersion"/>.</item>
/// <item>Count each denial on <c>smartdocs.authz.denied{boundary, reason}</c>. Chunk
/// text is never logged.</item>
/// </list>
/// <para>A <c>tenant-leak-prevented</c> incident is raised for every
/// <see cref="DenialReason.WrongTenant"/>: under a tenant pre-filter, another tenant's
/// row at a boundary means a filter was bypassed or mis-built.</para>
/// </remarks>
public sealed partial class DisclosureGuard : IDisclosureGuard
{
    /// <summary>The meter the guard's instruments are registered on.</summary>
    public const string MeterName = "SmartDocs.Authorization";

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Denials = Meter.CreateCounter<long>(
        "smartdocs.authz.denied",
        unit: "{evidence}",
        description: "Evidence withheld at a disclosure boundary, by boundary and reason.");

    private readonly IEntitlementSource _entitlements;
    private readonly IDocumentRegistryReader? _registry;
    private readonly TenantGuard _tenantGuard;
    private readonly ISecurityAlertSink _alerts;
    private readonly DisclosureGuardOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<DisclosureGuard>? _logger;
    private readonly ConcurrentDictionary<(string Tenant, string Subject), CachedEntitlements> _cache = new();
    private long _nextSweepUtcTicks;

    /// <summary>Create the guard.</summary>
    /// <param name="entitlements">Where the subject's current entitlements are read.</param>
    /// <param name="registry">The ownership index and published versions; null only when <see cref="DisclosureGuardOptions.RequireOwnershipIndex"/> is false.</param>
    /// <param name="tenantGuard">The independent ownership stage.</param>
    /// <param name="alerts">Where <c>tenant-leak-prevented</c> incidents go.</param>
    /// <param name="options">TTL and ownership requirement.</param>
    /// <param name="time">Clock for the entitlement cache.</param>
    /// <param name="logger">Optional logger (counts only, never text).</param>
    public DisclosureGuard(
        IEntitlementSource entitlements,
        IDocumentRegistryReader? registry,
        TenantGuard tenantGuard,
        ISecurityAlertSink alerts,
        DisclosureGuardOptions? options = null,
        TimeProvider? time = null,
        ILogger<DisclosureGuard>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(entitlements);
        ArgumentNullException.ThrowIfNull(tenantGuard);
        ArgumentNullException.ThrowIfNull(alerts);
        _options = options ?? new DisclosureGuardOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.EntitlementCacheTtl, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.EntitlementCacheSizeLimit, nameof(options));
        if (registry is null && _options.RequireOwnershipIndex)
        {
            throw new ArgumentException(
                "A DisclosureGuard without a document registry must set RequireOwnershipIndex = false (offline demo only).",
                nameof(registry));
        }
        _entitlements = entitlements;
        _registry = registry;
        _tenantGuard = tenantGuard;
        _alerts = alerts;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>The revocation SLA this guard enforces: its entitlement cache TTL.</summary>
    public TimeSpan RevocationSla => _options.EntitlementCacheTtl;

    /// <inheritdoc />
    public async ValueTask<DisclosureResult> AuthorizeAsync(
        DisclosureBoundary boundary,
        RetrievalContext context,
        IReadOnlyList<RetrievalResult> candidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(candidates);

        // 1. Entitlements. Disabled is checked BEFORE WithEntitlements, which ignores it.
        var current = await GetEntitlementsAsync(context.TenantId, context.SubjectId, cancellationToken).ConfigureAwait(false);
        if (current is null || current.Disabled)
        {
            List<DeniedEvidence> all = [.. candidates.Select(c => new DeniedEvidence(c.ToEvidence(), DenialReason.SubjectDisabled))];
            return Finish(boundary, context, [], all, context, entitlementsChanged: true);
        }
        var changed = !string.Equals(current.PolicyVersion, context.AclPolicyVersion, StringComparison.Ordinal);
        var effective = changed ? context.WithEntitlements(current) : context;

        // 2. Metadata classification under the effective context.
        var denied = new List<DeniedEvidence>();
        var survivors = new List<RetrievalResult>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (DenialClassifier.Classify(effective, candidate.Chunk.Metadata) is { } reason)
            {
                denied.Add(new DeniedEvidence(candidate.ToEvidence(), reason));
                if (reason == DenialReason.WrongTenant)
                {
                    await RaiseLeakAsync(candidate.Chunk, effective.TenantId, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                survivors.Add(candidate);
            }
        }

        if (_registry is not null && survivors.Count > 0)
        {
            // 3. Ownership: one batched call, checked against the independent index.
            List<StorageKey> keys = [.. survivors.Select(s => s.Chunk.StorageKey).Distinct()];
            var owners = await _registry.GetOwnersAsync(effective.IndexGeneration, keys, cancellationToken).ConfigureAwait(false);
            var ownership = await _tenantGuard
                .VerifyAsync(survivors, effective, owners, _options.RequireOwnershipIndex, cancellationToken)
                .ConfigureAwait(false);
            denied.AddRange(ownership.Denied);

            // 4. Published version: one call for the page.
            survivors = await KeepPublishedAsync(ownership.Owned, effective, denied, cancellationToken).ConfigureAwait(false);
        }

        return Finish(boundary, context, survivors, denied, effective, changed);
    }

    private async Task<List<RetrievalResult>> KeepPublishedAsync(
        IReadOnlyList<RetrievalResult> owned,
        RetrievalContext effective,
        List<DeniedEvidence> denied,
        CancellationToken cancellationToken)
    {
        if (owned.Count == 0)
        {
            return [];
        }
        List<DocumentKey> documentKeys = [.. owned.Select(r => KeyOf(effective, r)).Distinct()];
        var published = await _registry!.GetPublishedVersionsAsync(documentKeys, cancellationToken).ConfigureAwait(false);

        var kept = new List<RetrievalResult>(owned.Count);
        foreach (var result in owned)
        {
            var version = published.GetValueOrDefault(KeyOf(effective, result));
            if (version is not null && string.Equals(version, result.Chunk.Metadata.DocumentVersion, StringComparison.Ordinal))
            {
                kept.Add(result);
            }
            else
            {
                denied.Add(new DeniedEvidence(result.ToEvidence(), DenialReason.UnpublishedVersion));
            }
        }
        return kept;
    }

    private static DocumentKey KeyOf(RetrievalContext effective, RetrievalResult result) =>
        new(effective.IndexGeneration, effective.TenantId, result.Chunk.DocumentId);

    private DisclosureResult Finish(
        DisclosureBoundary boundary,
        RetrievalContext context,
        List<RetrievalResult> permitted,
        List<DeniedEvidence> denied,
        RetrievalContext effective,
        bool entitlementsChanged)
    {
        foreach (var denial in denied)
        {
            Denials.Add(1,
                new KeyValuePair<string, object?>("boundary", boundary.ToString()),
                new KeyValuePair<string, object?>("reason", denial.Reason.ToString()));
        }
        if (denied.Count > 0 && _logger is not null)
        {
            Log.Withheld(_logger, denied.Count, boundary, context.RequestId, entitlementsChanged);
        }
        return new DisclosureResult(permitted, denied, effective, entitlementsChanged);
    }

    private async ValueTask<Entitlements?> GetEntitlementsAsync(string tenantId, string subjectId, CancellationToken cancellationToken)
    {
        var ttl = _options.EntitlementCacheTtl;
        if (ttl == TimeSpan.Zero)
        {
            return await _entitlements.GetAsync(tenantId, subjectId, cancellationToken).ConfigureAwait(false);
        }

        var now = _time.GetUtcNow();
        var key = (tenantId, subjectId);
        if (_cache.TryGetValue(key, out var cached) && now - cached.ReadAtUtc < ttl)
        {
            return cached.Entitlements;
        }
        var fresh = await _entitlements.GetAsync(tenantId, subjectId, cancellationToken).ConfigureAwait(false);
        if (fresh is null)
        {
            // Never cache a denial: a subject granted a moment later is seen on the next call.
            _cache.TryRemove(key, out _);
            return null;
        }
        if (_cache.ContainsKey(key) || HasRoom(now, ttl))
        {
            _cache[key] = new CachedEntitlements(fresh, now);
        }
        return fresh;
    }

    // Bounded cache: when full, drop the expired entries; a subject that still does not fit
    // is simply not cached (read from the source on every call), never an eviction storm.
    // The sweep is amortized: it records when the oldest surviving entry expires, and until
    // then a full cache answers "no room" without scanning (nothing can have expired yet).
    private bool HasRoom(DateTimeOffset now, TimeSpan ttl)
    {
        var limit = _options.EntitlementCacheSizeLimit;
        if (_cache.Count < limit)
        {
            return true;
        }
        if (now.UtcTicks < Interlocked.Read(ref _nextSweepUtcTicks))
        {
            return false;
        }
        var oldest = DateTimeOffset.MaxValue;
        foreach (var entry in _cache)
        {
            if (now - entry.Value.ReadAtUtc >= ttl)
            {
                _cache.TryRemove(entry);
            }
            else if (entry.Value.ReadAtUtc < oldest)
            {
                oldest = entry.Value.ReadAtUtc;
            }
        }
        var nextSweep = oldest == DateTimeOffset.MaxValue ? 0L
            : ttl >= DateTimeOffset.MaxValue - oldest ? long.MaxValue
            : (oldest + ttl).UtcTicks;
        Interlocked.Exchange(ref _nextSweepUtcTicks, nextSweep);
        return _cache.Count < limit;
    }

    private Task RaiseLeakAsync(DocumentChunk chunk, string expectedTenant, CancellationToken cancellationToken) =>
        _alerts.RaiseAsync(
            new SecurityIncident(
                Kind: "tenant-leak-prevented",
                Detail: $"Chunk '{chunk.StorageKey}' stamped for tenant '{chunk.Metadata.TenantId}' reached a boundary for tenant '{expectedTenant}' and was withheld.",
                DetectedAtUtc: _time.GetUtcNow()),
            cancellationToken);

    private sealed record CachedEntitlements(Entitlements Entitlements, DateTimeOffset ReadAtUtc);

    private static partial class Log
    {
        [LoggerMessage(EventId = 20, Level = LogLevel.Information,
            Message = "Withheld {Count} evidence item(s) at {Boundary} for request {RequestId} (entitlements changed: {Changed}).")]
        public static partial void Withheld(ILogger logger, int count, DisclosureBoundary boundary, string requestId, bool changed);
    }
}
