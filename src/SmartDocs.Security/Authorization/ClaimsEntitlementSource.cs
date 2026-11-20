using System.Collections.Immutable;
using System.Security.Claims;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Security.Authorization;

/// <summary>
/// Entitlements read straight from the current principal's token claims (clearance,
/// office, silo, groups). There is no server-side revocation: the revocation SLA is the
/// token lifetime plus the <c>DisclosureGuard</c> entitlement cache TTL, because the guard
/// caches entitlements by tenant and subject, not by token, so a new token with fewer claims
/// takes effect only once the cached entry expires. Reference type, not printed.
/// </summary>
/// <remarks>
/// The source only ever answers for the principal it is handed: a request for another
/// tenant or subject returns <see langword="null"/> (deny). A missing clearance claim
/// grants the lowest level, <see cref="SecurityLevel.Public"/>.
/// </remarks>
/// <param name="currentPrincipal">
/// Returns the current request's principal (for example
/// <c>() =&gt; httpContextAccessor.HttpContext?.User</c>).
/// </param>
/// <param name="options">The claim names; the defaults when null.</param>
public sealed class ClaimsEntitlementSource(Func<ClaimsPrincipal?> currentPrincipal, ClaimsRetrievalContextOptions? options = null)
    : IEntitlementSource
{
    private readonly Func<ClaimsPrincipal?> _currentPrincipal = currentPrincipal ?? throw new ArgumentNullException(nameof(currentPrincipal));
    private readonly ClaimsRetrievalContextOptions _options = options ?? new ClaimsRetrievalContextOptions();

    /// <inheritdoc />
    public ValueTask<Entitlements?> GetAsync(string tenantId, string subjectId, CancellationToken cancellationToken = default)
    {
        var principal = _currentPrincipal();
        if (principal?.Identity?.IsAuthenticated != true
            || !string.Equals(_options.TenantOf(principal), tenantId, StringComparison.Ordinal)
            || !string.Equals(_options.SubjectOf(principal), subjectId, StringComparison.Ordinal))
        {
            return ValueTask.FromResult<Entitlements?>(null);
        }

        var clearance = principal.FindFirst(_options.ClearanceClaim)?.Value;
        var security = new SecurityContext(
            string.IsNullOrWhiteSpace(clearance) ? nameof(SecurityLevel.Public) : clearance,
            principal.FindFirst(_options.OfficeClaim)?.Value,
            principal.FindFirst(_options.SiloClaim)?.Value);
        var groups = principal.FindAll(_options.GroupClaim)
            .Select(c => c.Value)
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .ToImmutableHashSet(StringComparer.Ordinal);
        return ValueTask.FromResult<Entitlements?>(new Entitlements(security, groups));
    }
}
