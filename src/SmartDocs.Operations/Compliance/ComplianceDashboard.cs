using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// One dashboard tile. Carries a display value, an optional secondary value
/// (e.g. a 7-day trend alongside today's figure), and a <see cref="LinkKey"/>
/// the UI resolves to the underlying records (audit rows, incident ids, …) so a
/// reviewer can drill in.
/// </summary>
public sealed record DashboardTile(string Title, string Value, string? Secondary, string LinkKey);

/// <summary>
/// The six-tile compliance snapshot the chapter lists. A data structure, not UI:
/// the front end renders the tiles. Each tile links to its backing records.
/// </summary>
public sealed record DashboardSnapshot(
    DateTimeOffset GeneratedAt,
    DashboardTile Faithfulness,
    DashboardTile PiiRedactionRate,
    DashboardTile TenantLeakPrevention,
    DashboardTile ActiveErasureRequests,
    DashboardTile ConsentCoverage,
    DashboardTile OpenIncidents)
{
    /// <summary>All six tiles in display order.</summary>
    public IReadOnlyList<DashboardTile> Tiles =>
    [
        Faithfulness,
        PiiRedactionRate,
        TenantLeakPrevention,
        ActiveErasureRequests,
        ConsentCoverage,
        OpenIncidents,
    ];
}

/// <summary>
/// The raw figures the dashboard renders. Gathered from the other Compliance
/// components (the sampler's rolling average, the redactor's counters, the
/// tenant guard's block count, the erasure backlog, the consent registry, the
/// incident register) and handed in so the dashboard itself stays a pure
/// projection — trivially testable.
/// </summary>
public sealed record ComplianceMetrics(
    double FaithfulnessToday,
    double Faithfulness7DayTrend,
    double PiiRedactionRate,
    int TenantLeakPreventionCount,
    int ActiveErasureRequests,
    ConsentCoverage ConsentCoverage,
    int OpenIncidents);

/// <summary>
/// Projects <see cref="ComplianceMetrics"/> into the six-tile
/// <see cref="DashboardSnapshot"/>. Pure and synchronous; the caller is
/// responsible for gathering the metrics from the live components.
/// </summary>
/// <remarks>
/// A reviewer drills from a tile into the audit rows behind it. <see cref="ReplayAsync"/>
/// shows one such row as a <em>replayed</em> answer: its citations go through
/// <see cref="CitationReauthorizer"/> under the reviewer's current entitlements, against
/// the cited rows as the store holds them now, read by the evidence identity the row
/// recorded (<see cref="AuditEntry.RetrievedEvidence"/>). A cited row erased since, or one
/// the reviewer may not see, withholds its citation and the answer text; a source in the
/// answer's context that is gone now withholds the answer text even when it was not cited.
/// Such a source is listed in <see cref="AuditReplay.AnsweredFrom"/> without its document id
/// and section path.
/// </remarks>
public sealed class ComplianceDashboard
{
    private readonly TimeProvider _timeProvider;
    private readonly CitationReauthorizer? _reauthorizer;

    /// <summary>Create the dashboard.</summary>
    /// <param name="timeProvider">Clock for <see cref="DashboardSnapshot.GeneratedAt"/>.</param>
    /// <param name="reauthorizer">Reauthorizes replayed audit rows; required by <see cref="ReplayAsync"/>.</param>
    public ComplianceDashboard(TimeProvider? timeProvider = null, CitationReauthorizer? reauthorizer = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _reauthorizer = reauthorizer;
    }

    /// <summary>
    /// Replay the audit <paramref name="row"/> for <paramref name="reviewer"/>. The cited
    /// rows are read from <paramref name="lookup"/> by chunk id and supplied only when
    /// their storage key (tenant, chunk id, version) is the one the row pinned: the
    /// chunk-id-only lookup can return another tenant's row, or a newer version, under the
    /// same id, and neither is the evidence the answer saw.
    /// </summary>
    /// <exception cref="InvalidOperationException">The dashboard was built without a <see cref="CitationReauthorizer"/>.</exception>
    public async ValueTask<AuditReplay> ReplayAsync(
        RetrievalContext reviewer,
        AuditEntry row,
        IChunkLookup lookup,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reviewer);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(lookup);
        if (_reauthorizer is null)
        {
            throw new InvalidOperationException("An audit row replay must be reauthorized: build the dashboard with a CitationReauthorizer.");
        }

        var pins = PinnedKeys(row);
        var current = new List<RetrievalResult>();
        foreach (var chunkId in pins.Select(k => k.ChunkId).Distinct(StringComparer.Ordinal))
        {
            var chunk = await lookup.GetByIdAsync(chunkId, cancellationToken).ConfigureAwait(false);
            if (chunk is not null && pins.Contains(chunk.StorageKey))
            {
                current.Add(new RetrievalResult(chunk, 1.0));
            }
        }

        var replay = await CitationReplays.ReplayAsync(_reauthorizer, reviewer, row.Citations, current, cancellationToken).ConfigureAwait(false);

        // A source the answer had in context and that is gone now (erased, or replaced by a
        // newer version) withholds the answer too, cited or not.
        var found = current.Select(r => r.Chunk.StorageKey).ToHashSet();
        var missing = (row.RetrievedEvidence ?? []).Select(e => e.StorageKey).Distinct().Count(k => !found.Contains(k));
        var withheld = replay.AnswerWithheld || missing > 0;
        IReadOnlyList<Citation> citations = withheld && !replay.AnswerWithheld
            ? [.. replay.Citations.Select(c => c.ClaimText.Length == 0 ? c : c with { ClaimText = string.Empty })]
            : replay.Citations;

        return new AuditReplay(
            QueryId: row.QueryId,
            Response: withheld ? CitationReauthorizer.WithheldAnswer : row.Response,
            AnswerWithheld: withheld,
            Citations: citations,
            AnsweredFrom: [.. (row.RetrievedEvidence ?? []).Select(e => replay.Visible.Contains(e.StorageKey) ? e : Conceal(e))],
            IndexGeneration: row.IndexGeneration,
            AclChangedSinceAnswer: row.AclPolicyVersion is { } then && !string.Equals(then, reviewer.AclPolicyVersion, StringComparison.Ordinal),
            WithheldCount: citations.Count(c => c.Status == CitationStatus.Withheld),
            ChangedCount: citations.Count(c => c.Status == CitationStatus.ChangedSinceAnswer))
        {
            MissingEvidenceCount = missing,
        };
    }

    // A source the reviewer may not see now (denied, or gone so it cannot be checked)
    // keeps its pin (key, hash, offsets, generation) but not where it sits: the document
    // id and the section path are metadata of the source, not identity.
    private static EvidenceIdentity Conceal(EvidenceIdentity evidence) =>
        evidence with
        {
            DocumentId = string.Empty,
            Locator = evidence.Locator with { SectionPath = null },
        };

    // The keys the answer saw: the recorded evidence identities, plus the keys the
    // citations pinned (a row written before RetrievedEvidence existed has only those).
    private static HashSet<StorageKey> PinnedKeys(AuditEntry row)
    {
        var keys = new HashSet<StorageKey>((row.RetrievedEvidence ?? []).Select(e => e.StorageKey));
        foreach (var citation in row.Citations.Where(c => c.Status != CitationStatus.InvalidMarker))
        {
            keys.Add(new StorageKey(citation.TenantId, citation.ChunkId, citation.DocumentVersion));
        }
        return keys;
    }

    public DashboardSnapshot Build(ComplianceMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        return new DashboardSnapshot(
            GeneratedAt: _timeProvider.GetUtcNow(),
            Faithfulness: new DashboardTile(
                "Faithfulness (today)",
                metrics.FaithfulnessToday.ToString("0.###", inv),
                $"7-day {metrics.Faithfulness7DayTrend.ToString("0.###", inv)}",
                "faithfulness/samples"),
            PiiRedactionRate: new DashboardTile(
                "PII redaction rate",
                metrics.PiiRedactionRate.ToString("0.##%", inv),
                null,
                "redaction/events"),
            TenantLeakPrevention: new DashboardTile(
                "Tenant leaks prevented",
                metrics.TenantLeakPreventionCount.ToString(inv),
                null,
                "tenant-guard/blocks"),
            ActiveErasureRequests: new DashboardTile(
                "Active erasure requests",
                metrics.ActiveErasureRequests.ToString(inv),
                null,
                "gdpr/requests"),
            ConsentCoverage: new DashboardTile(
                "Consent coverage",
                metrics.ConsentCoverage.Fraction.ToString("0.##%", inv),
                $"{metrics.ConsentCoverage.Covered}/{metrics.ConsentCoverage.Total} ({metrics.ConsentCoverage.Scope})",
                "consent/coverage"),
            OpenIncidents: new DashboardTile(
                "Open incidents",
                metrics.OpenIncidents.ToString(inv),
                null,
                "incidents/open"));
    }
}

/// <summary>
/// One audit row replayed for a reviewer by <see cref="ComplianceDashboard.ReplayAsync"/>.
/// </summary>
/// <param name="QueryId">The row's query id.</param>
/// <param name="Response">The answer text, or <see cref="CitationReauthorizer.WithheldAnswer"/> when <paramref name="AnswerWithheld"/>.</param>
/// <param name="AnswerWithheld">True when a cited row is withheld, a supplied row is denied, or a source of the answer's context is gone (fail closed).</param>
/// <param name="Citations">The replayed citations (withheld, changed since the answer, or as recorded).</param>
/// <param name="AnsweredFrom">
/// The evidence identity the row recorded for each source in context. A source the reviewer
/// may see now (found under its pinned key and permitted by the guard) is shown as recorded;
/// any other one (denied, erased or replaced) keeps its pin (storage key, text hash, offsets,
/// generation) with its document id blanked and no section path. The chunk id stays as part
/// of the pin; a chunk id built from the document id still names it.
/// </param>
/// <param name="IndexGeneration">The generation the answer was pinned to.</param>
/// <param name="AclChangedSinceAnswer">True when the reviewer's entitlements digest differs from the one the answer was produced under.</param>
/// <param name="WithheldCount">How many citations were withheld.</param>
/// <param name="ChangedCount">How many citations changed since the answer.</param>
public sealed record AuditReplay(
    string? QueryId,
    string Response,
    bool AnswerWithheld,
    IReadOnlyList<Citation> Citations,
    IReadOnlyList<EvidenceIdentity> AnsweredFrom,
    string? IndexGeneration,
    bool AclChangedSinceAnswer,
    int WithheldCount,
    int ChangedCount)
{
    /// <summary>
    /// How many sources the answer had in context (<see cref="AnsweredFrom"/>) are no
    /// longer found under their pinned key (erased, or replaced by a newer version). Any
    /// such source withholds the answer: it may have drawn on it without citing it.
    /// </summary>
    public int MissingEvidenceCount { get; init; }
}
