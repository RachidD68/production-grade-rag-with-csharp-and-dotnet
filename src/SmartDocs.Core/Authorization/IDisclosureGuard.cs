using SmartDocs.Core.Documents;

namespace SmartDocs.Core.Authorization;

/// <summary>
/// The trust crossings where evidence is (re)authorized. In-process hops (an ONNX
/// reranker, citation building on a fresh answer) reuse the list that is already authorized.
/// </summary>
/// <remarks>Add a value only together with its call site and its test.</remarks>
public enum DisclosureBoundary
{
    /// <summary>Exit of the vector store (and of hybrid / graph retrievers).</summary>
    VectorSearch,

    /// <summary>Before candidate text leaves the process for an external reranker.</summary>
    ExternalReranker,

    /// <summary>A retrieval-cache hit.</summary>
    RetrievalCache,

    /// <summary>A response-cache hit.</summary>
    ResponseCache,

    /// <summary>A replayed answer's citations (explanation panel, audit replay, history).</summary>
    Citation,

    /// <summary>MCP tool output.</summary>
    McpTool,

    /// <summary>An agent tool call.</summary>
    AgentTool,

    /// <summary>A graph community summary.</summary>
    GraphSummary,

    /// <summary>Recall from conversation memory.</summary>
    ConversationMemory,
}

/// <summary>Why a piece of evidence was withheld.</summary>
/// <remarks>
/// A revoked grant surfaces as <see cref="GroupNotGranted"/> under the effective
/// context, with <see cref="DisclosureResult.EntitlementsChanged"/> set.
/// </remarks>
public enum DenialReason
{
    /// <summary>The row belongs to another tenant.</summary>
    WrongTenant,

    /// <summary>The row's confidentiality level is above the caller's clearance (or unknown).</summary>
    ClearanceExceeded,

    /// <summary>The row is outside the caller's office or silo scope.</summary>
    ScopeMismatch,

    /// <summary>The row needs an ACL grant the caller does not hold.</summary>
    GroupNotGranted,

    /// <summary>The row's owner is unknown (no tenant stamp, or not in the ownership index).</summary>
    UnknownOwnership,

    /// <summary>The row's document version is not the published one (prepared or superseded).</summary>
    UnpublishedVersion,

    /// <summary>The subject is unknown or disabled.</summary>
    SubjectDisabled,
}

/// <summary>One withheld piece of evidence and the reason.</summary>
public sealed record DeniedEvidence(EvidenceIdentity Evidence, DenialReason Reason);

/// <summary>The outcome of one authorization at a boundary.</summary>
/// <param name="Permitted">The candidates that may be disclosed, in their input order.</param>
/// <param name="Denied">The candidates withheld, with reasons (never their text).</param>
/// <param name="EffectiveContext">The context the decision used: the input, unless the entitlements changed.</param>
/// <param name="EntitlementsChanged">True when the entitlements changed since the context was built; callers must not write caches under the input context.</param>
public sealed record DisclosureResult(
    IReadOnlyList<RetrievalResult> Permitted,
    IReadOnlyList<DeniedEvidence> Denied,
    RetrievalContext EffectiveContext,
    bool EntitlementsChanged);

/// <summary>The one audited disclosure rule, run at every trust crossing.</summary>
public interface IDisclosureGuard
{
    /// <summary>Authorize <paramref name="candidates"/> for <paramref name="context"/> at <paramref name="boundary"/>.</summary>
    ValueTask<DisclosureResult> AuthorizeAsync(
        DisclosureBoundary boundary,
        RetrievalContext context,
        IReadOnlyList<RetrievalResult> candidates,
        CancellationToken cancellationToken = default);
}

/// <summary>Names the reason a row's metadata is denied under a context.</summary>
public static class DenialClassifier
{
    /// <summary>
    /// <see langword="null"/> when <paramref name="ctx"/> permits <paramref name="m"/>
    /// (it agrees with <see cref="RetrievalContext.Permits"/>); otherwise the first failed
    /// clause in the order ownership, tenant, clearance, scope, group.
    /// </summary>
    public static DenialReason? Classify(RetrievalContext ctx, DocumentMetadata m)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(m);

        if (m.TenantId is null)
        {
            return DenialReason.UnknownOwnership;
        }
        if (m.TenantId != ctx.TenantId)
        {
            return DenialReason.WrongTenant;
        }
        if (!ctx.Security.PermitsLevel(m.ConfidentialityLevel))
        {
            return DenialReason.ClearanceExceeded;
        }
        if (!ctx.Security.PermitsScope(m.Office, m.Silo))
        {
            return DenialReason.ScopeMismatch;
        }
        if (m.AccessGroup is { } group && !ctx.Groups.Any(g => string.Equals(g, group, StringComparison.Ordinal)))
        {
            return DenialReason.GroupNotGranted;
        }
        return null;
    }
}

/// <summary>
/// Metadata-only guard: classifies each candidate's stamps against the context. Used
/// by the offline demo and as the first stage of the full <c>DisclosureGuard</c>
/// (Security), which adds the entitlement re-read, the ownership index and the
/// published-version check.
/// </summary>
public sealed class MetadataDisclosureGuard : IDisclosureGuard
{
    /// <inheritdoc />
    public ValueTask<DisclosureResult> AuthorizeAsync(
        DisclosureBoundary boundary,
        RetrievalContext context,
        IReadOnlyList<RetrievalResult> candidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(candidates);

        var permitted = new List<RetrievalResult>(candidates.Count);
        var denied = new List<DeniedEvidence>();
        foreach (var candidate in candidates)
        {
            if (DenialClassifier.Classify(context, candidate.Chunk.Metadata) is { } reason)
            {
                denied.Add(new DeniedEvidence(candidate.ToEvidence(), reason));
            }
            else
            {
                permitted.Add(candidate);
            }
        }
        return ValueTask.FromResult(new DisclosureResult(permitted, denied, context, EntitlementsChanged: false));
    }
}
