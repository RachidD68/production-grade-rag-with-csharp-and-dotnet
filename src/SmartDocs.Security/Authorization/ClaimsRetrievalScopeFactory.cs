using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;

namespace SmartDocs.Security.Authorization;

/// <summary>Claim names <see cref="ClaimsRetrievalScopeFactory"/> and <see cref="ClaimsEntitlementSource"/> read. Reference type, not printed.</summary>
public sealed record ClaimsRetrievalContextOptions
{
    /// <summary>The tenant claim (Entra ID: <c>tid</c>).</summary>
    public string TenantClaim { get; init; } = "tid";

    /// <summary>The subject claim; when it is absent, <c>sub</c> is read.</summary>
    public string SubjectClaim { get; init; } = ClaimTypes.NameIdentifier;

    /// <summary>The clearance claim (read by <see cref="ClaimsEntitlementSource"/> only).</summary>
    public string ClearanceClaim { get; init; } = "clearance";

    /// <summary>The office claim (read by <see cref="ClaimsEntitlementSource"/> only).</summary>
    public string OfficeClaim { get; init; } = "office";

    /// <summary>The silo claim (read by <see cref="ClaimsEntitlementSource"/> only).</summary>
    public string SiloClaim { get; init; } = "silo";

    /// <summary>The group claim, one claim per grant (read by <see cref="ClaimsEntitlementSource"/> only).</summary>
    public string GroupClaim { get; init; } = "groups";

    internal string? TenantOf(ClaimsPrincipal principal) => NonEmpty(principal.FindFirst(TenantClaim)?.Value);

    internal string? SubjectOf(ClaimsPrincipal principal) =>
        NonEmpty(principal.FindFirst(SubjectClaim)?.Value) ?? NonEmpty(principal.FindFirst("sub")?.Value);

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// The request scope factory of authenticated hosts (API, MCP over HTTP). The principal
/// names the tenant and the subject; the <see cref="IEntitlementSource"/>, not the
/// token, decides what the subject may see; the active generation is read once and pinned.
/// </summary>
/// <remarks>
/// <see cref="BeginAsync"/> is deliberately not an <c>async</c> method: it installs the
/// ambient holder synchronously, in the caller's execution context, through
/// <see cref="AmbientRetrievalContextAccessor.BeginAsync(string, Func{CancellationToken, ValueTask{RetrievalContext}}, CancellationToken)"/>.
/// Reference type, not printed.
/// </remarks>
/// <param name="entitlements">The composition's entitlement source.</param>
/// <param name="pointer">The active-generation pointer.</param>
/// <param name="options">The claim names.</param>
[SuppressMessage("Naming", "CA1720:Identifiers should not contain type names",
    Justification = "\"pointer\" is the active-generation pointer of the generation design, not a raw pointer.")]
public sealed class ClaimsRetrievalScopeFactory(
    IEntitlementSource entitlements,
    IActiveGenerationPointer pointer,
    ClaimsRetrievalContextOptions options) : IRetrievalScopeFactory
{
    private readonly IEntitlementSource _entitlements = entitlements ?? throw new ArgumentNullException(nameof(entitlements));
    private readonly IActiveGenerationPointer _pointer = pointer ?? throw new ArgumentNullException(nameof(pointer));
    private readonly ClaimsRetrievalContextOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <inheritdoc />
    /// <exception cref="RetrievalContextRequiredException">
    /// The principal is anonymous, has no tenant or subject claim, or is unknown to or
    /// disabled in the entitlement source.
    /// </exception>
    public ValueTask<RetrievalScope> BeginAsync(ClaimsPrincipal? principal, string requestId, CancellationToken cancellationToken = default)
    {
        if (principal?.Identity?.IsAuthenticated != true
            || _options.TenantOf(principal) is not { } tenantId
            || _options.SubjectOf(principal) is not { } subjectId)
        {
            throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        }

        return AmbientRetrievalContextAccessor.BeginAsync(
            requestId, ct => ResolveAsync(tenantId, subjectId, requestId, ct), cancellationToken);
    }

    private async ValueTask<RetrievalContext> ResolveAsync(string tenantId, string subjectId, string requestId, CancellationToken cancellationToken)
    {
        var current = await _entitlements.GetAsync(tenantId, subjectId, cancellationToken).ConfigureAwait(false);
        if (current is null || current.Disabled)
        {
            throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        }
        var active = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The active-generation pointer ({_pointer.Kind}) is unset; publish a generation first.");

        return new RetrievalContext
        {
            TenantId = tenantId,
            SubjectId = subjectId,
            Security = current.Security,
            Groups = current.Groups,
            AclPolicyVersion = current.PolicyVersion,
            IndexGeneration = active.GenerationId,
            PhysicalIndexName = active.PhysicalIndexName,
            RequestId = requestId,
        };
    }
}
