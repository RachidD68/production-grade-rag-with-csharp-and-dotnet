using SmartDocs.Core.Documents;

namespace SmartDocs.Mcp;

/// <summary>
/// Tenant-qualified by-id lookup for the MCP <c>get_chunk</c> tool and the
/// <c>smartdocs://chunk/{id}</c> resource. A chunk id alone is ambiguous: two tenants
/// can both own <c>doc-1#0</c>, and two versions of one chunk coexist between publish
/// and collect. The tools therefore ask for the rows of ONE tenant and pick the
/// published version themselves (<see cref="StorageKey"/>).
/// </summary>
public interface ITenantChunkLookup
{
    /// <summary>
    /// Every stored row of <paramref name="chunkId"/> that belongs to
    /// <paramref name="tenantId"/> (one per stored version; empty when none). Identity
    /// only: the caller still authorizes what it discloses.
    /// </summary>
    Task<IReadOnlyList<DocumentChunk>> GetVersionsAsync(string tenantId, string chunkId, CancellationToken cancellationToken = default);
}
