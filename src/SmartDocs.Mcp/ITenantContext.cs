using SmartDocs.Core.Authorization;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.Mcp;

/// <summary>
/// The per-request caller scope an MCP tool enforces at the server boundary: a
/// <em>clearance / office / silo</em> scope derived from the authenticated
/// principal, never from the query text or the calling LLM.
/// <para>
/// Despite the type name (kept for API compatibility), this is <strong>not</strong>
/// tenant isolation: <see cref="SecurityContext"/> carries no tenant identity and
/// neither does the chunk metadata. Tools turn <see cref="Security"/> into a
/// <c>MetadataFilter</c> with <see cref="SecurityContext.ToFilter"/>.
/// <c>SearchTool</c> pushes that filter into the vector store as a pre-filter
/// before any reranker sees a candidate, then re-checks it on the results; the
/// by-id tools (<c>get_chunk</c>, the chunk resource) check it on the single
/// chunk they return.
/// </para>
/// </summary>
public interface ITenantContext
{
    /// <summary>
    /// The caller's authorization scope, reusing Chapter 11's
    /// <see cref="SecurityContext"/> (a confidentiality ceiling plus optional
    /// office / silo scoping). Its <see cref="SecurityContext.ToFilter"/>
    /// produces the <c>MetadataFilter</c> the tools apply: as a store pre-filter
    /// for search, and as a check on the returned chunk for by-id reads.
    /// </summary>
    SecurityContext Security { get; }
}

/// <summary>
/// A fixed, full-access tenant context for local development and the offline
/// stdio sample — there is no authenticated principal on stdio, so the dev
/// default grants the highest clearance and no office / silo scope. Production
/// hosts replace this with a claims-derived implementation built from the
/// authenticated <c>ClaimsPrincipal</c>.
/// </summary>
public sealed class FixedTenantContext : ITenantContext
{
    /// <summary>Create a tenant context that always reports <paramref name="security"/>.</summary>
    /// <param name="security">
    /// The fixed scope. Defaults to <c>Confidential</c> clearance with no office
    /// or silo restriction — i.e. full read access — when not supplied.
    /// </param>
    public FixedTenantContext(SecurityContext? security = null)
    {
        Security = security ?? new SecurityContext("Confidential");
    }

    /// <inheritdoc />
    public SecurityContext Security { get; }
}
