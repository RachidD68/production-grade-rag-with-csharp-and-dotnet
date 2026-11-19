using System.Collections.Concurrent;
using System.ComponentModel;
using ModelContextProtocol.Server;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Mcp;

/// <summary>
/// A queued ingest request awaiting processing by the (out-of-band) ingestion
/// pipeline. The stub queue records these so a caller can poll a tracking id;
/// wiring the real pipeline is left to the host.
/// </summary>
/// <param name="TrackingId">Opaque id the caller polls for status.</param>
/// <param name="TenantId">The owning tenant, taken from the caller's context (never from the arguments).</param>
/// <param name="Silo">The logical silo the content is queued for.</param>
/// <param name="Status">Queue status (always <c>queued</c> in the stub).</param>
public sealed record IngestTicket(string TrackingId, string TenantId, string Silo, string Status);

/// <summary>
/// Seam for the write side of the corpus. Kept deliberately small: the
/// <c>ingest</c> tool depends on this rather than a concrete pipeline so the
/// host can swap the stub for a real ingestion service without touching the
/// tool. Implementations must be safe to call from per-request tool instances.
/// </summary>
public interface IIngestSink
{
    /// <summary>Queue content for ingestion into <paramref name="tenantId"/>'s corpus and return its tracking ticket.</summary>
    /// <param name="tenantId">The owning tenant; the ingestion pipeline stamps it on every chunk.</param>
    /// <param name="content">The content to ingest.</param>
    /// <param name="silo">The logical silo.</param>
    /// <param name="cancellationToken">Cancels the enqueue.</param>
    Task<IngestTicket> EnqueueAsync(string tenantId, string content, string silo, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IIngestSink"/> — an in-memory stub that records tickets
/// and returns a tracking id without doing any real work. Register as a
/// singleton so queued tickets survive across the per-request tool instances.
/// </summary>
public sealed class InMemoryIngestSink : IIngestSink
{
    private readonly ConcurrentQueue<IngestTicket> _queue = new();

    /// <summary>The tickets queued so far, exposed for tests and diagnostics.</summary>
    public IReadOnlyCollection<IngestTicket> Queued => _queue.ToArray();

    /// <inheritdoc />
    public Task<IngestTicket> EnqueueAsync(string tenantId, string content, string silo, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(silo);
        cancellationToken.ThrowIfCancellationRequested();

        var trackingId = Guid.NewGuid().ToString("N")[..12];
        var ticket = new IngestTicket(trackingId, tenantId, silo, "queued");
        _queue.Enqueue(ticket);
        return Task.FromResult(ticket);
    }
}

/// <summary>
/// MCP <em>write</em> tool. Unlike every other tool in this server, <c>ingest</c>
/// mutates the corpus, so it widens the security surface: a write tool lets a
/// client add content that later searches will surface, which is a privilege
/// no read tool grants. It is flagged accordingly (<c>ReadOnly = false</c>,
/// <c>Destructive = false</c>, <c>OpenWorld = true</c>) and its description says
/// so explicitly, so a host can gate, audit, or omit it independently of the
/// read tools. The queue here is a stub (<see cref="InMemoryIngestSink"/>) — it
/// records a tracking id and returns; the real ingestion pipeline is wired by
/// the host.
/// </summary>
/// <remarks>
/// The owning tenant is stamped from the request's <see cref="RetrievalContext"/>,
/// never from the arguments: the tool has no tenant parameter, so a client cannot
/// write into another tenant's corpus. A call without a context is denied.
/// </remarks>
[McpServerToolType]
public sealed class IngestTool
{
    private readonly IIngestSink _queue;
    private readonly IRetrievalContextAccessor _context;

    /// <summary>Create the tool over the (stub) ingest queue and the request context.</summary>
    /// <param name="queue">The ingest queue.</param>
    /// <param name="context">The ambient request context; its tenant owns the content.</param>
    public IngestTool(IIngestSink queue, IRetrievalContextAccessor context)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(context);
        _queue = queue;
        _context = context;
    }

    /// <summary>Queue free-text content for ingestion into a silo of the caller's tenant. WRITE operation — see the type remarks.</summary>
    [McpServerTool(Name = "ingest", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description(
        "WRITE TOOL — mutates the corpus and widens the security surface. Queues free-text " +
        "content for ingestion into a silo of the caller's tenant and returns a tracking id. " +
        "Unlike the read-only search tools, enabling this lets a client add content that later " +
        "searches will surface; gate, audit, or omit it accordingly.")]
    public async Task<IngestTicket> IngestAsync(
        [Description("Free-text content to ingest.")] string content,
        [Description("Logical silo (e.g. hr-policies, technical-docs).")] string silo,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(silo);
        var context = McpBoundary.RequireContext(_context);
        return await _queue.EnqueueAsync(context.TenantId, content, silo, cancellationToken).ConfigureAwait(false);
    }
}
