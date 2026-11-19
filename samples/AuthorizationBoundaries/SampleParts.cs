using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking;
using SmartDocs.Reranking.Authorization;
using SmartDocs.Security.Abstractions;

namespace RagInDotNet.Samples.AuthorizationBoundaries;

/// <summary>
/// Wraps the real guard and records every call: the boundary, the caller, what was
/// permitted and why each candidate was denied. It decides nothing itself.
/// </summary>
internal sealed class RecordingDisclosureGuard(IDisclosureGuard inner, Action<BoundaryCrossing> onCrossing) : IDisclosureGuard
{
    private readonly IDisclosureGuard _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly Action<BoundaryCrossing> _onCrossing = onCrossing ?? throw new ArgumentNullException(nameof(onCrossing));

    public async ValueTask<DisclosureResult> AuthorizeAsync(
        DisclosureBoundary boundary,
        RetrievalContext context,
        IReadOnlyList<RetrievalResult> candidates,
        CancellationToken cancellationToken = default)
    {
        var result = await _inner.AuthorizeAsync(boundary, context, candidates, cancellationToken).ConfigureAwait(false);
        _onCrossing(new BoundaryCrossing(
            boundary,
            context.TenantId,
            context.SubjectId,
            [.. result.Permitted.Select(r => r.Chunk.StorageKey.ToString())],
            [.. result.Denied.Select(d => (d.Evidence.StorageKey.ToString(), d.Reason))],
            result.EntitlementsChanged));
        return result;
    }
}

/// <summary>
/// A labelled stand-in for a hosted reranker (Cohere, an LLM judge): it marks itself
/// <see cref="IExternalReranker"/> because candidate text would leave the process, and
/// it records what it was sent. It keeps the input order.
/// </summary>
internal sealed class HostedRerankerStandIn : IExternalReranker
{
    public IReadOnlyList<RetrievalResult> Received { get; private set; } = [];

    public string Implementation => "hosted-reranker-stand-in";

    public Task<IReadOnlyList<RetrievalResult>> RerankAsync(
        string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        Received = [.. candidates];
        return Task.FromResult<IReadOnlyList<RetrievalResult>>([.. candidates.Take(topK)]);
    }
}

/// <summary>Keeps every security incident the guard raises (a tenant leak prevented, for one).</summary>
internal sealed class RecordingAlertSink : ISecurityAlertSink
{
    private readonly List<SecurityIncident> _incidents = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<SecurityIncident> Incidents
    {
        get
        {
            lock (_lock)
            {
                return [.. _incidents];
            }
        }
    }

    public Task RaiseAsync(SecurityIncident incident, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(incident);
        lock (_lock)
        {
            _incidents.Add(incident);
        }
        return Task.CompletedTask;
    }
}

/// <summary>A clock the sample moves by hand, so the entitlement cache TTL passes at once.</summary>
internal sealed class SampleClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _lock = new();
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        lock (_lock)
        {
            _now += by;
        }
    }
}
