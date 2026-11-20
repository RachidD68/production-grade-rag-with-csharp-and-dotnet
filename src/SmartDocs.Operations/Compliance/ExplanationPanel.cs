using System.Globalization;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// EU AI Act risk tier for a given interaction. Gates how much explanation the
/// UI must surface: limited-risk shows lightweight chips; high-risk must show the
/// full reasoning panel with a human-review escape hatch.
/// </summary>
public enum RiskClassification
{
    Minimal,
    Limited,
    High,
}

/// <summary>One compact "chip" shown next to a limited-risk answer.</summary>
public sealed record ExplanationChip(string Label, string Value);

/// <summary>
/// The rendered explanation surface for an answer. For limited risk only
/// <see cref="Chips"/> is populated; for high risk the full panel adds the cited
/// chunks with their evidence pins, the reasoning chain, the model name/version, and a
/// request-human-review action. This is a data structure, not UI — the front end renders it.
/// </summary>
/// <param name="Risk">The risk tier this panel was built for.</param>
/// <param name="ShowFullPanel"><see langword="true"/> for the high-risk full panel.</param>
/// <param name="Chips">Compact key/value chips (always present).</param>
/// <param name="CitedChunks">Cited chunks (high-risk only; empty otherwise).</param>
/// <param name="ReasoningChain">Ordered reasoning steps (high-risk only, and empty when the answer is withheld).</param>
/// <param name="ModelName">Model name (high-risk only; null otherwise).</param>
/// <param name="ModelVersion">Model version (high-risk only; null otherwise).</param>
/// <param name="RequestHumanReviewAction">Action key the UI binds the review button to (high-risk only; null otherwise).</param>
/// <remarks>
/// The UI shows <see cref="Answer"/>, never the answer text it was handed: on a replay
/// whose evidence the viewer may no longer see, it is <see cref="CitationReauthorizer.WithheldAnswer"/>.
/// </remarks>
public sealed record ExplanationView(
    RiskClassification Risk,
    bool ShowFullPanel,
    IReadOnlyList<ExplanationChip> Chips,
    IReadOnlyList<Citation> CitedChunks,
    IReadOnlyList<string> ReasoningChain,
    string? ModelName,
    string? ModelVersion,
    string? RequestHumanReviewAction)
{
    /// <summary>
    /// The answer text to show: the answer itself, or
    /// <see cref="CitationReauthorizer.WithheldAnswer"/> when <see cref="AnswerWithheld"/>.
    /// </summary>
    public string Answer { get; init; } = string.Empty;

    /// <summary>
    /// True when a replay found evidence the viewer may no longer see (a revoked grant,
    /// an erased row): the answer, the reasoning chain and every claim text are withheld
    /// (fail closed).
    /// </summary>
    public bool AnswerWithheld { get; init; }

    /// <summary>How many citations a replay withheld (<see cref="CitationStatus.Withheld"/>).</summary>
    public int WithheldCount { get; init; }

    /// <summary>
    /// How many citations a replay found changed since the answer
    /// (<see cref="CitationStatus.ChangedSinceAnswer"/>: the row under the cited key no
    /// longer carries the pinned text hash).
    /// </summary>
    public int ChangedCount { get; init; }

    /// <summary>
    /// The evidence pin (<see cref="Citation.Evidence"/>) of each pinned cited chunk, in
    /// citation order (high-risk only; empty otherwise). A withheld citation keeps its pin:
    /// ids and hashes are identity, not content.
    /// </summary>
    public IReadOnlyList<EvidenceIdentity> Evidence { get; init; } = [];
}

/// <summary>The inputs a panel is built from.</summary>
public sealed record ExplanationContext(
    string Answer,
    double Confidence,
    IReadOnlyList<Citation> Citations,
    IReadOnlyList<string> ReasoningChain,
    string ModelName,
    string ModelVersion);

/// <summary>
/// Classifies an interaction into a <see cref="RiskClassification"/> tier. The
/// panel is gated on this injected classifier so the same answer renders as
/// lightweight chips in a limited-risk context and as the full panel in a
/// high-risk one.
/// </summary>
public interface IRiskClassifier
{
    RiskClassification Classify(ExplanationContext context);
}

/// <summary>Risk classifier that always returns a fixed tier (config-driven default).</summary>
public sealed class FixedRiskClassifier : IRiskClassifier
{
    private readonly RiskClassification _risk;

    public FixedRiskClassifier(RiskClassification risk) => _risk = risk;

    public RiskClassification Classify(ExplanationContext context) => _risk;
}

/// <summary>
/// Builds the explanation surface for an answer, gated on an injected
/// <see cref="IRiskClassifier"/>. Limited/minimal risk yields chips only; high
/// risk yields the full panel (cited chunks with their evidence pins + reasoning
/// chain + model name/version + a request-human-review action). Returns a data
/// structure for the UI to render.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Render"/> is for a <em>fresh</em> answer: it cites only the sources the
/// request was given, already authorized, so no guard call is needed.
/// </para>
/// <para>
/// <see cref="RenderReplayAsync"/> is for a <em>replayed</em> answer (an explanation
/// opened later, from history or the audit log). The citations go through
/// <see cref="CitationReauthorizer"/> under the viewer's current entitlements, against
/// the rows as the store holds them now. A citation the viewer may no longer see, or
/// whose row is gone (erased), is <see cref="CitationStatus.Withheld"/>, and any denial
/// withholds the answer, the reasoning chain and every claim text. A permitted citation
/// whose row no longer carries the pinned text hash is
/// <see cref="CitationStatus.ChangedSinceAnswer"/> (<see cref="CitationEvidence.Check"/>):
/// the reauthorizer matches rows by storage key only, so the panel compares the hash itself.
/// </para>
/// </remarks>
public sealed class ExplanationPanel
{
    /// <summary>The action key the high-risk panel binds its review button to.</summary>
    public const string RequestHumanReviewActionKey = "request-human-review";

    private readonly IRiskClassifier _classifier;
    private readonly CitationReauthorizer? _reauthorizer;

    /// <summary>A panel for fresh answers only.</summary>
    public ExplanationPanel(IRiskClassifier classifier)
    {
        ArgumentNullException.ThrowIfNull(classifier);
        _classifier = classifier;
    }

    /// <summary>A panel that can also replay answers through <paramref name="reauthorizer"/>.</summary>
    public ExplanationPanel(IRiskClassifier classifier, CitationReauthorizer reauthorizer)
        : this(classifier)
    {
        ArgumentNullException.ThrowIfNull(reauthorizer);
        _reauthorizer = reauthorizer;
    }

    /// <summary>Render the explanation view for a fresh <paramref name="context"/>, classifying its risk tier.</summary>
    public ExplanationView Render(ExplanationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Build(context, context.Citations, answerWithheld: false);
    }

    /// <summary>
    /// Render a replayed answer for <paramref name="viewer"/>: its citations are
    /// reauthorized against <paramref name="evidence"/> (the cited rows as the store holds
    /// them now; an erased row is simply absent).
    /// </summary>
    /// <exception cref="InvalidOperationException">The panel was built without a <see cref="CitationReauthorizer"/>.</exception>
    public async ValueTask<ExplanationView> RenderReplayAsync(
        RetrievalContext viewer,
        ExplanationContext context,
        IReadOnlyList<RetrievalResult> evidence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(evidence);
        if (_reauthorizer is null)
        {
            throw new InvalidOperationException("A replayed answer must be reauthorized: build the panel with a CitationReauthorizer.");
        }
        var replay = await CitationReplays.ReplayAsync(_reauthorizer, viewer, context.Citations, evidence, cancellationToken).ConfigureAwait(false);
        return Build(context, replay.Citations, replay.AnswerWithheld);
    }

    private ExplanationView Build(ExplanationContext context, IReadOnlyList<Citation> citations, bool answerWithheld)
    {
        var risk = _classifier.Classify(context);
        var withheld = citations.Count(c => c.Status == CitationStatus.Withheld);
        var changed = citations.Count(c => c.Status == CitationStatus.ChangedSinceAnswer);
        var inv = CultureInfo.InvariantCulture;

        var chips = new List<ExplanationChip>
        {
            new("Confidence", context.Confidence.ToString("0.##", inv)),
            new("Sources", citations.Count.ToString(inv)),
            new("Model", context.ModelName),
        };
        if (withheld > 0)
        {
            chips.Add(new ExplanationChip("Withheld", withheld.ToString(inv)));
        }
        if (changed > 0)
        {
            chips.Add(new ExplanationChip("Changed since answer", changed.ToString(inv)));
        }
        var answer = answerWithheld ? CitationReauthorizer.WithheldAnswer : context.Answer;

        if (risk != RiskClassification.High)
        {
            return new ExplanationView(
                Risk: risk,
                ShowFullPanel: false,
                Chips: chips,
                CitedChunks: [],
                ReasoningChain: [],
                ModelName: null,
                ModelVersion: null,
                RequestHumanReviewAction: null)
            {
                Answer = answer,
                AnswerWithheld = answerWithheld,
                WithheldCount = withheld,
                ChangedCount = changed,
            };
        }

        return new ExplanationView(
            Risk: risk,
            ShowFullPanel: true,
            Chips: chips,
            CitedChunks: citations,
            // The reasoning chain can quote the withheld evidence: it goes with the answer.
            ReasoningChain: answerWithheld ? [] : context.ReasoningChain,
            ModelName: context.ModelName,
            ModelVersion: context.ModelVersion,
            RequestHumanReviewAction: RequestHumanReviewActionKey)
        {
            Answer = answer,
            AnswerWithheld = answerWithheld,
            WithheldCount = withheld,
            ChangedCount = changed,
            Evidence = [.. citations.Select(c => c.Evidence).OfType<EvidenceIdentity>()],
        };
    }
}

/// <summary>The replay steps the explanation panel and the compliance dashboard share.</summary>
internal static class CitationReplays
{
    /// <summary>The replayed citations, whether the answer is withheld, and the keys of the supplied rows the viewer may still see.</summary>
    public sealed record Result(IReadOnlyList<Citation> Citations, bool AnswerWithheld, IReadOnlySet<StorageKey> Visible);

    /// <summary>
    /// Reauthorize <paramref name="citations"/> against <paramref name="evidence"/>, then
    /// re-check each permitted, pinned citation against the row under its key: a row whose
    /// text hash differs from the pin is <see cref="CitationStatus.ChangedSinceAnswer"/>.
    /// </summary>
    public static async ValueTask<Result> ReplayAsync(
        CitationReauthorizer reauthorizer,
        RetrievalContext viewer,
        IReadOnlyList<Citation> citations,
        IReadOnlyList<RetrievalResult> evidence,
        CancellationToken cancellationToken)
    {
        var replay = await reauthorizer.ReauthorizeAsync(viewer, citations, evidence, cancellationToken).ConfigureAwait(false);
        var permitted = new Dictionary<StorageKey, DocumentChunk>();
        foreach (var source in replay.Sources)
        {
            permitted.TryAdd(source.Chunk.StorageKey, source.Chunk);
        }
        List<Citation> rechecked = [.. replay.Citations.Select(c =>
            c.Status is CitationStatus.Withheld or CitationStatus.InvalidMarker || c.ContentSha256 is null
                ? c
                : CheckAgainst(c, permitted.GetValueOrDefault(new StorageKey(c.TenantId, c.ChunkId, c.DocumentVersion))))];
        return new Result(rechecked, replay.AnyDenied, permitted.Keys.ToHashSet());
    }

    private static Citation CheckAgainst(Citation citation, DocumentChunk? current) =>
        CitationEvidence.Check(citation, current) == CitationStatus.ChangedSinceAnswer
            ? citation with { Status = CitationStatus.ChangedSinceAnswer }
            : citation;
}
