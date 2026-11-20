using System.Collections.Immutable;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Hashing;

namespace SmartDocs.Core.Authorization;

/// <summary>
/// The authenticated caller's retrieval scope for ONE request, built by trusted host
/// code from the principal and the entitlement source, never from the query or an LLM.
/// </summary>
/// <remarks>
/// The record holds no cached derived state: <see cref="ToFilter"/> and
/// <see cref="PartitionKey"/> are recomputed on every call, so a <c>with</c> copy can
/// never carry the filter or the cache partition of the context it was copied from.
/// The request is pinned to one index generation and its physical index at start.
/// </remarks>
public sealed record RetrievalContext
{
    private readonly string _tenantId = string.Empty;
    private readonly IReadOnlySet<string> _groups = ImmutableHashSet<string>.Empty;

    /// <summary>The tenant (<c>tid</c> claim): non-empty, with no <c>/</c> or <c>@</c>.</summary>
    public required string TenantId
    {
        get => _tenantId;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value, nameof(TenantId));
            if (value.AsSpan().IndexOfAny('/', '@') >= 0)
            {
                throw new ArgumentException($"Tenant id '{value}' must not contain '/' or '@'.", nameof(TenantId));
            }
            _tenantId = value;
        }
    }

    /// <summary>
    /// The authenticated principal (OIDC <c>sub</c> / <c>NameIdentifier</c>). Not the GDPR
    /// data subject: audit records map it to <c>AuditEntry.UserId</c>.
    /// </summary>
    public required string SubjectId { get; init; }

    /// <summary>Clearance ceiling plus optional office / silo scope.</summary>
    public required SecurityContext Security { get; init; }

    /// <summary>ACL grants, compared ordinally.</summary>
    public IReadOnlySet<string> Groups
    {
        get => _groups;
        init => _groups = value ?? throw new ArgumentNullException(nameof(Groups));
    }

    /// <summary>The <see cref="Entitlements.PolicyVersion"/> the context was built from.</summary>
    public required string AclPolicyVersion { get; init; }

    /// <summary>The generation pinned at request start (<c>ActiveGeneration.GenerationId</c>).</summary>
    public required string IndexGeneration { get; init; }

    /// <summary>The physical index pinned at request start (<c>ActiveGeneration.PhysicalIndexName</c>).</summary>
    public required string PhysicalIndexName { get; init; }

    /// <summary>The request id (trace identifier, Activity trace id or MCP request id).</summary>
    public required string RequestId { get; init; }

    /// <summary>
    /// <c>tenant ∧ clearance ∧ office ∧ silo ∧ (AccessGroup == null ∨ Groups ∋ AccessGroup)</c>,
    /// built on every call. There is no generation clause: the generation is selected by
    /// the physical index the request is pinned to.
    /// </summary>
    public MetadataFilter ToFilter()
    {
        var tenant = TenantId;
        var filter = MetadataFilter.Where(m => m.TenantId == tenant).And(Security.ToFilter());

        string[] groups = [.. Groups.Order(StringComparer.Ordinal)];
        return groups.Length == 0
            ? filter.And(MetadataFilter.Where(m => m.AccessGroup == null))
            : filter.And(MetadataFilter.Where(m => m.AccessGroup == null || groups.Contains(m.AccessGroup)));
    }

    /// <summary><c>ToFilter().Matches(metadata)</c>.</summary>
    public bool Permits(DocumentMetadata metadata) => ToFilter().Matches(metadata);

    /// <summary>
    /// The cache partition: <c>KeyDigest.Of(tenant, clearance, office, silo,
    /// AclPolicyVersion, IndexGeneration, sorted groups)</c>, computed on every access.
    /// The groups come last, prefixed with their count, so the encoding stays injective.
    /// <see cref="RequestId"/>, <see cref="SubjectId"/> and <see cref="PhysicalIndexName"/>
    /// are excluded, so two users with identical entitlements share entries.
    /// </summary>
    public string PartitionKey => KeyDigest.Of(
    [
        TenantId,
        Security.ClearanceLevel,
        Security.Office ?? string.Empty,
        Security.Silo ?? string.Empty,
        AclPolicyVersion,
        IndexGeneration,
        .. Entitlements.SortedGroups(Groups),
    ]);

    /// <summary>
    /// A copy with <paramref name="current"/>'s scope, grants and policy version; the
    /// tenant, subject, pinned generation, physical index and request are kept.
    /// </summary>
    /// <remarks>
    /// <see cref="Entitlements.Disabled"/> is ignored here: a context has no "disabled"
    /// state. Callers must check <c>current.Disabled</c> first and deny
    /// (<see cref="DenialReason.SubjectDisabled"/>) before calling this method, as
    /// <c>DisclosureGuard</c> does.
    /// </remarks>
    public RetrievalContext WithEntitlements(Entitlements current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return this with
        {
            Security = current.Security,
            Groups = current.Groups,
            AclPolicyVersion = current.PolicyVersion,
        };
    }
}
