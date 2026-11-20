using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SmartDocs.Ingestion.Events;

/// <summary>
/// A <see cref="BackgroundService"/> that drains an <see cref="IChangeFeed"/> and,
/// for each <see cref="DocumentChanged"/> event, re-ingests the document and
/// invalidates the caches that depend on it (Ch 22). Two guards run per event:
///
/// <list type="bullet">
///   <item><description><strong>Tenant-scoped</strong> — when a tenant filter is configured,
///   events for other tenants are ignored, so one tenant's churn never re-ingests
///   another's documents.</description></item>
///   <item><description><strong>Sequence-guarded ordering and duplicate suppression</strong> —
///   the guard is the document registry's <see cref="SmartDocs.Core.Registry.DocumentRecord.LastSourceSequence"/>
///   per (generation, tenant, document), checked by
///   <see cref="IDocumentReingestService.ReingestAsync(DocumentChanged, CancellationToken)"/>.
///   An event whose <see cref="DocumentChanged.Version"/> is at or below it is a stale,
///   out-of-order or duplicate delivery and is skipped. The registry records the sequence
///   with a compare-and-swap, so the check is atomic and never moves backwards, two tenants'
///   <c>doc-1</c> keep independent sequences, and with a durable registry the guard survives
///   a restart.</description></item>
/// </list>
///
/// <para>
/// On success the event is acked so the broker stops redelivering it. On failure it is
/// logged and left unacked, and the background loop moves on to the next event — one bad
/// document never stops the host. A failure before the revision was recorded leaves the
/// sequence unrecorded, and a failure after it (before the publish) is resumed by the
/// redelivery, so either way a retry of the same event runs again. Whether a failed event
/// comes back depends on the feed: a broker with peek-lock or visibility timeouts
/// redelivers it (and dead-letters it after its own max-delivery count); the in-process
/// <see cref="ChannelChangeFeed"/> does not redeliver, so the next change event for the
/// document is what repairs it. The re-ingest and cache-invalidation entry points are
/// injected (the in-process <see cref="DocumentReingestService"/> and a
/// cache-invalidation callback that receives the event's tenant and document, so a change
/// for one tenant never evicts another tenant's entries) so the consumer runs offline in tests.
/// </para>
/// </summary>
public sealed partial class IngestEventConsumer : BackgroundService
{
    private readonly IChangeFeed _feed;
    private readonly IDocumentReingestService _reingest;
    private readonly Func<string?, string, CancellationToken, Task> _invalidateCache;
    private readonly string? _tenantId;
    private readonly ILogger<IngestEventConsumer> _logger;

    /// <summary>
    /// Create the consumer.
    /// </summary>
    /// <param name="feed">The change feed to drain.</param>
    /// <param name="reingest">
    /// The re-ingest entry point (prepare, validate, publish, collect). It owns the sequence
    /// guard: it returns <see langword="false"/> for a stale or duplicate event.
    /// </param>
    /// <param name="invalidateCache">
    /// The cache-invalidation entry point, called with the event's tenant and document id:
    /// typically <c>(tenant, document, ct) =&gt; invalidator.InvalidateForDocumentAsync(tenant, document, ct)</c>,
    /// the tenant-aware <c>CacheInvalidator</c> overload, so only that tenant's response /
    /// retrieval cache entries are evicted. (Pass a lambda: the method group is overloaded.)
    /// </param>
    /// <param name="logger">Diagnostics logger.</param>
    /// <param name="tenantId">
    /// When set, only events for this tenant are handled (tenant-scoped subscription).
    /// <see langword="null"/> processes every tenant's events.
    /// </param>
    public IngestEventConsumer(
        IChangeFeed feed,
        IDocumentReingestService reingest,
        Func<string?, string, CancellationToken, Task> invalidateCache,
        ILogger<IngestEventConsumer> logger,
        string? tenantId = null)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(reingest);
        ArgumentNullException.ThrowIfNull(invalidateCache);
        ArgumentNullException.ThrowIfNull(logger);
        _feed = feed;
        _reingest = reingest;
        _invalidateCache = invalidateCache;
        _logger = logger;
        _tenantId = tenantId;
    }

    /// <summary>
    /// Create the consumer with a document-only invalidation callback. A document id names
    /// no tenant, so the callback evicts that document's entries in every tenant: safe, but
    /// wasteful. Use the overload whose callback also receives the tenant.
    /// </summary>
    /// <param name="feed">The change feed to drain.</param>
    /// <param name="reingest">The re-ingest entry point; it owns the sequence guard.</param>
    /// <param name="invalidateCache">Called with the changed document id only.</param>
    /// <param name="logger">Diagnostics logger.</param>
    /// <param name="tenantId">When set, only events for this tenant are handled.</param>
    [Obsolete("Over-evicts across tenants. Pass a Func<string?, string, CancellationToken, Task> that receives (tenant, document) and calls the tenant-aware CacheInvalidator overload.")]
    public IngestEventConsumer(
        IChangeFeed feed,
        IDocumentReingestService reingest,
        Func<string, CancellationToken, Task> invalidateCache,
        ILogger<IngestEventConsumer> logger,
        string? tenantId = null)
        : this(feed, reingest, DocumentOnly(invalidateCache), logger, tenantId)
    {
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var changed in _feed.SubscribeAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await ProcessAsync(changed, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host shutdown: stop consuming; the in-flight event stays unacked.
                return;
            }
#pragma warning disable CA1031 // One failed event must not end the loop; ProcessAsync already logged it.
            catch (Exception)
            {
                // The event stays unacked. Keep draining
                // so one failure does not stop the host.
            }
#pragma warning restore CA1031
        }
    }

    /// <summary>
    /// Process a single event with the tenant and sequence guards. Exposed so a host (or a
    /// test) can drive the consumer one event at a time without the background loop. Returns
    /// <see langword="true"/> if the event was handled (re-ingest + invalidate ran),
    /// <see langword="false"/> if it was skipped (wrong tenant, stale, or duplicate).
    /// </summary>
    /// <remarks>
    /// A failure is logged and rethrown to the caller, with the event left unacked, so a retry
    /// of the same event runs again. The background loop catches it and continues with the
    /// next event.
    /// </remarks>
    public async Task<bool> ProcessAsync(DocumentChanged changed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changed);

        // Tenant scope: ignore events for other tenants.
        if (_tenantId is not null && !string.Equals(changed.TenantId, _tenantId, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            // The sequence guard (ordering + idempotency) lives in the registry, per
            // (generation, tenant, document): the re-ingest refuses a stale or duplicate event.
            if (!await _reingest.ReingestAsync(changed, cancellationToken).ConfigureAwait(false))
            {
                Log.SkippedStale(_logger, changed.TenantId, changed.DocumentId, changed.Version);
                return false;
            }
            await _invalidateCache(changed.TenantId, changed.DocumentId, cancellationToken).ConfigureAwait(false);
            await _feed.AckAsync(changed, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Leave the event unacked. A cancellation that is not ours (an HTTP timeout
            // surfaces as TaskCanceledException) is a failure of this event, not a shutdown,
            // so it is logged here too.
            Log.ReingestFailed(_logger, changed.DocumentId, changed.Version, ex);
            throw;
        }
    }

    private static Func<string?, string, CancellationToken, Task> DocumentOnly(Func<string, CancellationToken, Task> invalidateCache)
    {
        ArgumentNullException.ThrowIfNull(invalidateCache);
        return (_, documentId, ct) => invalidateCache(documentId, ct);
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
            Message = "Skipping stale/duplicate change for {TenantId}/{DocumentId}: sequence {Version} is not above the registry's.")]
        public static partial void SkippedStale(ILogger logger, string tenantId, string documentId, long version);

        [LoggerMessage(EventId = 2, Level = LogLevel.Error,
            Message = "Re-ingest failed for {DocumentId} at version {Version}; the event is left unacked. Redelivery depends on the change feed.")]
        public static partial void ReingestFailed(ILogger logger, string documentId, long version, Exception exception);
    }
}
