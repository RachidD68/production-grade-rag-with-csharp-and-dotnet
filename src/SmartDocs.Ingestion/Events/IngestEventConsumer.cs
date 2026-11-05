using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SmartDocs.Ingestion.Events;

/// <summary>
/// A <see cref="BackgroundService"/> that drains an <see cref="IChangeFeed"/> and,
/// for each <see cref="DocumentChanged"/> event, re-ingests the document and
/// invalidates the caches that depend on it (Ch 22). Three guards run per event
/// before any work:
///
/// <list type="bullet">
///   <item><description><strong>Tenant-scoped</strong> — when a tenant filter is configured,
///   events for other tenants are ignored, so one tenant's churn never re-ingests
///   another's documents.</description></item>
///   <item><description><strong>Version-guarded ordering</strong> — an event whose
///   <see cref="DocumentChanged.Version"/> is at or below the highest version already
///   processed for that document is a stale / out-of-order delivery and is skipped.
///   The recorded version only ever moves forward.</description></item>
///   <item><description><strong>Duplicate suppression</strong> — a redelivery of an
///   already-processed (document, version) pair is a no-op (the version guard treats
///   "equal" as "already done").</description></item>
/// </list>
///
/// <para>
/// The conditions these guards hold under: the version store is in process memory,
/// so after a restart every document starts from "nothing processed" and the first
/// delivery of any version runs again (harmless, because a re-ingest re-reads the
/// <em>current</em> source rather than an event payload). Two deliveries racing through
/// <see cref="ProcessAsync"/> at the same time can both pass the guard; the
/// <see cref="DocumentReingestService"/> serializes them per document, so the last run
/// reads the newest source. Across several consumer processes nothing is serialized:
/// partition the feed by document id so one document is always handled by one consumer.
/// </para>
///
/// <para>
/// On success the event is acked so the broker stops redelivering it. On failure it is
/// logged and left unacked, the version guard is not advanced, and the background loop
/// moves on to the next event — one bad document never stops the host. Whether a failed
/// event comes back depends on the feed: a broker with peek-lock or visibility timeouts
/// redelivers it (and dead-letters it after its own max-delivery count); the in-process
/// <see cref="ChannelChangeFeed"/> does not redeliver, so the next change event for the
/// document is what repairs it. The re-ingest and cache-invalidation entry points are
/// injected (the in-process <see cref="DocumentReingestService"/> and a
/// cache-invalidation callback) so the consumer runs offline in tests.
/// </para>
/// </summary>
public sealed partial class IngestEventConsumer : BackgroundService
{
    private readonly IChangeFeed _feed;
    private readonly IDocumentReingestService _reingest;
    private readonly Func<string, CancellationToken, Task> _invalidateCache;
    private readonly string? _tenantId;
    private readonly ILogger<IngestEventConsumer> _logger;

    // documentId -> highest version processed. The ordering + duplicate guard. In
    // process memory only: lost on restart (see the class remarks).
    private readonly ConcurrentDictionary<string, long> _lastVersion = new(StringComparer.Ordinal);

    /// <summary>
    /// Create the consumer.
    /// </summary>
    /// <param name="feed">The change feed to drain.</param>
    /// <param name="reingest">The re-ingest entry point (publish the new version, then delete leftovers).</param>
    /// <param name="invalidateCache">
    /// The cache-invalidation entry point — typically bound to
    /// <c>CacheInvalidator.InvalidateForDocumentAsync</c> so the document's response /
    /// retrieval cache entries are evicted.
    /// </param>
    /// <param name="logger">Diagnostics logger.</param>
    /// <param name="tenantId">
    /// When set, only events for this tenant are handled (tenant-scoped subscription).
    /// <see langword="null"/> processes every tenant's events.
    /// </param>
    public IngestEventConsumer(
        IChangeFeed feed,
        IDocumentReingestService reingest,
        Func<string, CancellationToken, Task> invalidateCache,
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
                // The event stays unacked and the guard was not advanced. Keep draining
                // so one failure does not stop the host.
            }
#pragma warning restore CA1031
        }
    }

    /// <summary>
    /// Process a single event with the tenant / version / idempotency guards. Exposed
    /// so a host (or a test) can drive the consumer one event at a time without the
    /// background loop. Returns <see langword="true"/> if the event was handled
    /// (re-ingest + invalidate ran), <see langword="false"/> if it was skipped (wrong
    /// tenant, stale, or duplicate).
    /// </summary>
    /// <remarks>
    /// A failure is logged and rethrown to the caller, with the event left unacked and
    /// the version guard unchanged, so a retry of the same event runs again. The
    /// background loop catches it and continues with the next event.
    /// </remarks>
    public async Task<bool> ProcessAsync(DocumentChanged changed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changed);

        // Tenant scope: ignore events for other tenants.
        if (_tenantId is not null && !string.Equals(changed.TenantId, _tenantId, StringComparison.Ordinal))
        {
            return false;
        }

        // Version guard (ordering + idempotency): skip an event at or below the last
        // version we processed for this document. A duplicate (equal version) and an
        // out-of-order older event both fall here.
        var last = _lastVersion.GetValueOrDefault(changed.DocumentId, long.MinValue);
        if (changed.Version <= last)
        {
            Log.SkippedStale(_logger, changed.DocumentId, changed.Version, last);
            return false;
        }

        try
        {
            await _reingest.ReingestAsync(changed.DocumentId, cancellationToken).ConfigureAwait(false);
            await _invalidateCache(changed.DocumentId, cancellationToken).ConfigureAwait(false);

            // Record the version only after both side effects succeed, so a failed
            // attempt is retried rather than swallowed by the guard. Take the max: a
            // slower, older event finishing after a newer one must not move it back.
            _lastVersion.AddOrUpdate(
                changed.DocumentId, changed.Version, (_, current) => Math.Max(current, changed.Version));
            await _feed.AckAsync(changed, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Leave the event unacked; do not advance the guard. A cancellation that is
            // not ours (an HTTP timeout surfaces as TaskCanceledException) is a failure
            // of this event, not a shutdown, so it is logged here too.
            Log.ReingestFailed(_logger, changed.DocumentId, changed.Version, ex);
            throw;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
            Message = "Skipping stale/duplicate change for {DocumentId}: version {Version} <= processed {Last}.")]
        public static partial void SkippedStale(ILogger logger, string documentId, long version, long last);

        [LoggerMessage(EventId = 2, Level = LogLevel.Error,
            Message = "Re-ingest failed for {DocumentId} at version {Version}; the event is left unacked. Redelivery depends on the change feed.")]
        public static partial void ReingestFailed(ILogger logger, string documentId, long version, Exception exception);
    }
}
