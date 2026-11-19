using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using SmartDocs.Core.Hashing;

namespace SmartDocs.Core.Authorization;

/// <summary>
/// What one subject of one tenant may see right now: a clearance scope and a set of
/// ACL grants. Read from an <see cref="IEntitlementSource"/>, never from the query.
/// </summary>
/// <param name="Security">Clearance ceiling plus optional office / silo scope.</param>
/// <param name="Groups">ACL grants, compared ordinally.</param>
/// <param name="Disabled">True when the subject is disabled: every disclosure is denied.</param>
public sealed record Entitlements(SecurityContext Security, IReadOnlySet<string> Groups, bool Disabled = false)
{
    /// <summary>The clearance scope.</summary>
    public SecurityContext Security { get; init; } = Security ?? throw new ArgumentNullException(nameof(Security));

    /// <summary>The ACL grants.</summary>
    public IReadOnlySet<string> Groups { get; init; } = Groups ?? throw new ArgumentNullException(nameof(Groups));

    /// <summary>
    /// <c>"acl:"</c> plus the first 16 hex characters of
    /// <c>KeyDigest.Of(clearance, office, silo, sorted groups, disabled)</c>. A digest,
    /// not a counter: two subjects with identical entitlements share it (and so share
    /// cache partitions), and a grant that is revoked and restored returns to the
    /// earlier version. Computed on every access.
    /// </summary>
    public string PolicyVersion =>
        "acl:" + KeyDigest.Of(
        [
            Security.ClearanceLevel,
            Security.Office ?? string.Empty,
            Security.Silo ?? string.Empty,
            Disabled ? "disabled" : "enabled",
            .. SortedGroups(Groups),
        ])[..16];

    /// <summary>The groups in ordinal order, prefixed with their count (an injective encoding).</summary>
    internal static string[] SortedGroups(IReadOnlySet<string> groups) =>
        [groups.Count.ToString(CultureInfo.InvariantCulture), .. groups.Order(StringComparer.Ordinal)];
}

/// <summary>Where a subject's current entitlements come from.</summary>
public interface IEntitlementSource
{
    /// <summary>
    /// The current entitlements of (<paramref name="tenantId"/>, <paramref name="subjectId"/>);
    /// <see langword="null"/> for an unknown subject, which is denied.
    /// </summary>
    ValueTask<Entitlements?> GetAsync(string tenantId, string subjectId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reference, in-memory <see cref="IEntitlementSource"/> for tests, labs and the
/// offline demo. Every change replaces the entry, so the policy version changes by construction.
/// </summary>
public sealed class InMemoryEntitlementSource : IEntitlementSource
{
    private readonly ConcurrentDictionary<(string Tenant, string Subject), Entitlements> _entries = new();

    /// <inheritdoc />
    public ValueTask<Entitlements?> GetAsync(string tenantId, string subjectId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_entries.GetValueOrDefault((tenantId, subjectId)));

    /// <summary>Set (or replace) the entitlements of a subject.</summary>
    public void Set(string tenantId, string subjectId, Entitlements entitlements)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(subjectId);
        ArgumentNullException.ThrowIfNull(entitlements);
        _entries[(tenantId, subjectId)] = entitlements;
    }

    /// <summary>Remove one grant from a subject; a no-op for an unknown subject.</summary>
    public void Revoke(string tenantId, string subjectId, string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        Update(tenantId, subjectId, e => e with
        {
            Groups = e.Groups.Where(g => !string.Equals(g, group, StringComparison.Ordinal)).ToImmutableHashSet(StringComparer.Ordinal),
        });
    }

    /// <summary>Disable a subject; a no-op for an unknown subject.</summary>
    public void Disable(string tenantId, string subjectId) =>
        Update(tenantId, subjectId, e => e with { Disabled = true });

    private void Update(string tenantId, string subjectId, Func<Entitlements, Entitlements> change)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(subjectId);
        var key = (tenantId, subjectId);
        while (_entries.TryGetValue(key, out var current))
        {
            if (_entries.TryUpdate(key, change(current), current))
            {
                return;
            }
        }
    }
}
