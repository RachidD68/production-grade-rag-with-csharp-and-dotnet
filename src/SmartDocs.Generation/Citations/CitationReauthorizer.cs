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
/// identity, not content. When anything was denied (<see cref="AnyDenied"/>), the
/// claim text of <em>every</em> citation is blanked as well: a claim is a sentence of
/// the answer, and the answer may draw on the denied evidence.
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

    /// <summary>
    /// True when a citation was withheld <em>or</em> the guard denied any supplied row,
    /// cited or not: an answer can draw on a source it never cites. A caller that shows
    /// the answer text must not show it when this is true.
    /// </summary>
    public bool AnyDenied => AnyWithheld || Disclosure.Denied.Count > 0;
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
/// citations point at no row and keep their status.
/// </para>
/// <para>
/// A permitted, pinned citation is then matched on <see cref="CitationEvidence.Pins"/>
/// (storage key and content hash): when no permitted row under its key carries the
/// pinned <see cref="Citation.ContentSha256"/>, the citation becomes
/// <see cref="CitationStatus.ChangedSinceAnswer"/>. That is not a denial: the claim
/// text stays and the answer is not withheld for it. An unpinned (first-edition)
/// citation keeps its status.
/// </para>
/// <para>
/// Replay fails closed on the answer text. When the guard denies any supplied row
/// (cited or not) or a citation is withheld (<see cref="CitationReplay.AnyDenied"/>),
/// every claim text is blanked, and the <see cref="RagResponse"/> overload replaces
/// <see cref="RagResponse.Answer"/> with <see cref="WithheldAnswer"/> and sets
/// <see cref="RagResponse.AnswerWithheld"/>. Stripping only the sentences that carry a
/// withheld marker would not be enough, because an answer can use a source without
/// citing it. This agrees with the response cache, which treats any denial as a miss.
/// </para>
/// </remarks>
public sealed class CitationReauthorizer
{
    /// <summary>
    /// The <see cref="RagResponse.Answer"/> of a replayed response when some of its
    /// evidence is no longer visible to the caller.
    /// </summary>
    public const string WithheldAnswer =
        "[Answer withheld: it draws on sources you are no longer permitted to see.]";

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
        var permitted = decision.Permitted
            .GroupBy(r => r.Chunk.StorageKey)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Chunk.ToEvidence()).ToList());

        var replayed = new List<Citation>(citations.Count);
        foreach (var citation in citations)
        {
            if (citation.Status == CitationStatus.InvalidMarker)
            {
                replayed.Add(citation);
            }
            else if (!permitted.TryGetValue(KeyOf(citation), out var rows))
            {
                replayed.Add(Withhold(citation));
            }
            else if (citation.Evidence is not null && !rows.Any(row => CitationEvidence.Pins(citation, row)))
            {
                // The key is the one the answer cited, but no row under it carries the
                // text the citation pinned: the row is not the evidence the answer saw.
                replayed.Add(citation with { Status = CitationStatus.ChangedSinceAnswer });
            }
            else
            {
                replayed.Add(citation);
            }
        }
        var replay = new CitationReplay(replayed, decision.Permitted, decision);
        if (!replay.AnyDenied)
        {
            return replay;
        }

        // Fail closed: every claim is a sentence of the answer, and the answer may draw on
        // the denied evidence (one sentence can also cite a permitted and a denied source).
        return replay with
        {
            Citations = [.. replayed.Select(c => c.ClaimText.Length == 0 ? c : c with { ClaimText = string.Empty })],
        };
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
    /// other citations <see cref="CitationStatus.Withheld"/>. When anything is denied, the
    /// answer text is replaced with <see cref="WithheldAnswer"/> and
    /// <see cref="RagResponse.AnswerWithheld"/> is set.
    /// </summary>
    public async ValueTask<RagResponse> ReauthorizeAsync(
        RetrievalContext context,
        RagResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        var replay = await ReauthorizeAsync(context, response.Citations, response.Sources, cancellationToken).ConfigureAwait(false);
        return replay.AnyDenied
            ? response with
            {
                Answer = WithheldAnswer,
                AnswerWithheld = true,
                Sources = replay.Sources,
                Citations = replay.Citations,
            }
            : response with { Sources = replay.Sources, Citations = replay.Citations };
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
