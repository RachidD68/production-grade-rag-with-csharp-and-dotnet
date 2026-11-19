using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Generation.Citations;

/// <summary>
/// The outcome of replaying citations through <see cref="CitationReauthorizer"/>.
/// </summary>
/// <param name="Citations">
/// The citations in their input order. A citation the caller may no longer see is
/// <see cref="CitationStatus.Withheld"/>, with its claim text and title blanked; its
/// evidence pin (ids, hash, offsets, version, generation) is kept, because it is
/// identity, not content.
/// </param>
/// <param name="Sources">The evidence the caller may still see, in its input order.</param>
/// <param name="Disclosure">The guard's decision at <see cref="DisclosureBoundary.Citation"/>.</param>
public sealed record CitationReplay(
    IReadOnlyList<Citation> Citations,
    IReadOnlyList<RetrievalResult> Sources,
    DisclosureResult Disclosure)
{
    /// <summary>How many citations were withheld.</summary>
    public int WithheldCount => Citations.Count(c => c.Status == CitationStatus.Withheld);

    /// <summary>True when at least one citation was withheld.</summary>
    public bool AnyWithheld => WithheldCount > 0;
}

/// <summary>
/// Reference: reauthorizes a <em>replayed</em> answer (explanation panel, audit replay,
/// conversation history) at the <see cref="DisclosureBoundary.Citation"/> boundary.
/// A fresh answer cites only the sources it was given, so it needs no guard call;
/// a replayed one is shown later, possibly after a revocation, so every cited row is
/// passed through the <see cref="IDisclosureGuard"/> again under the caller's current
/// entitlements.
/// </summary>
/// <remarks>
/// <para>
/// A citation is permitted only when a row with its <see cref="StorageKey"/> (tenant,
/// chunk id, document version) is in the evidence and the guard permits that row.
/// A citation whose row is not supplied is withheld without reaching the guard: what
/// cannot be checked is not shown. <see cref="CitationStatus.InvalidMarker"/>
/// citations point at no row and are returned unchanged.
/// </para>
/// <para>
/// The answer text itself is not rewritten. A caller that must not show text derived
/// from withheld evidence checks <see cref="CitationReplay.AnyWithheld"/>.
/// </para>
/// </remarks>
public sealed class CitationReauthorizer
{
    private readonly IDisclosureGuard _guard;
    private readonly IRetrievalContextAccessor? _accessor;

    /// <summary>Create a reauthorizer over <paramref name="guard"/>.</summary>
    /// <param name="guard">The disclosure guard.</param>
    /// <param name="accessor">The ambient context, for the overloads that take no <see cref="RetrievalContext"/>.</param>
    public CitationReauthorizer(IDisclosureGuard guard, IRetrievalContextAccessor? accessor = null)
    {
        ArgumentNullException.ThrowIfNull(guard);
        _guard = guard;
        _accessor = accessor;
    }

    /// <summary>
    /// Reauthorize <paramref name="citations"/> against <paramref name="evidence"/> (the
    /// rows they cite: the replayed answer's sources, or the rows as the store holds them now).
    /// </summary>
    public async ValueTask<CitationReplay> ReauthorizeAsync(
        RetrievalContext context,
        IReadOnlyList<Citation> citations,
        IReadOnlyList<RetrievalResult> evidence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(citations);
        ArgumentNullException.ThrowIfNull(evidence);

        var decision = await _guard.AuthorizeAsync(DisclosureBoundary.Citation, context, evidence, cancellationToken)
            .ConfigureAwait(false);
        var permitted = new HashSet<StorageKey>(decision.Permitted.Select(r => r.Chunk.StorageKey));

        var replayed = new List<Citation>(citations.Count);
        foreach (var citation in citations)
        {
            replayed.Add(citation.Status == CitationStatus.InvalidMarker || permitted.Contains(KeyOf(citation))
                ? citation
                : Withhold(citation));
        }
        return new CitationReplay(replayed, decision.Permitted, decision);
    }

    /// <summary>Reauthorize <paramref name="citations"/> under the ambient context.</summary>
    /// <exception cref="RetrievalContextRequiredException">No ambient context.</exception>
    public ValueTask<CitationReplay> ReauthorizeAsync(
        IReadOnlyList<Citation> citations,
        IReadOnlyList<RetrievalResult> evidence,
        CancellationToken cancellationToken = default) =>
        ReauthorizeAsync(RequireContext(), citations, evidence, cancellationToken);

    /// <summary>
    /// Reauthorize a replayed <paramref name="response"/>: its citations against its own
    /// sources. The result keeps only the sources the caller may still see and marks the
    /// other citations <see cref="CitationStatus.Withheld"/>.
    /// </summary>
    public async ValueTask<RagResponse> ReauthorizeAsync(
        RetrievalContext context,
        RagResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        var replay = await ReauthorizeAsync(context, response.Citations, response.Sources, cancellationToken).ConfigureAwait(false);
        return response with { Sources = replay.Sources, Citations = replay.Citations };
    }

    /// <summary>Reauthorize a replayed <paramref name="response"/> under the ambient context.</summary>
    /// <exception cref="RetrievalContextRequiredException">No ambient context.</exception>
    public ValueTask<RagResponse> ReauthorizeAsync(RagResponse response, CancellationToken cancellationToken = default) =>
        ReauthorizeAsync(RequireContext(), response, cancellationToken);

    private RetrievalContext RequireContext() =>
        _accessor?.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.Citation);

    private static StorageKey KeyOf(Citation citation) =>
        new(citation.TenantId, citation.ChunkId, citation.DocumentVersion);

    private static Citation Withhold(Citation citation) =>
        citation with { Status = CitationStatus.Withheld, ClaimText = string.Empty, Title = string.Empty };
}
