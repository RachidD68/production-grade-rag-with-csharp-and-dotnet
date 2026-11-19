using System.ComponentModel;
using ModelContextProtocol.Server;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;

namespace SmartDocs.Mcp;

/// <summary>
/// The typed result of a <c>get_chunk</c> lookup. <see cref="Found"/> is
/// <see langword="false"/> both when no chunk has the requested id and when the
/// chunk exists but the caller may not see it — the two cases are deliberately
/// indistinguishable to the caller so a denied lookup cannot be used to probe which
/// ids exist.
/// </summary>
/// <param name="Found">Whether an authorized chunk was returned.</param>
/// <param name="Chunk">The chunk when <see cref="Found"/> is <see langword="true"/>; otherwise <see langword="null"/>.</param>
/// <param name="Reason">A short human-readable status (<c>ok</c>, <c>not-found-or-denied</c>).</param>
public sealed record ChunkLookupResult(bool Found, DocumentChunk? Chunk, string Reason)
{
    /// <summary>The shared not-found / denied result (identical for both cases by design).</summary>
    public static ChunkLookupResult NotFoundOrDenied { get; } =
        new(false, null, "not-found-or-denied");

    /// <summary>An authorized hit carrying the resolved chunk.</summary>
    public static ChunkLookupResult Ok(DocumentChunk chunk) => new(true, chunk, "ok");
}

/// <summary>
/// MCP tool that resolves a single chunk by its id, for the caller's tenant only.
/// </summary>
/// <remarks>
/// A chunk id is ambiguous across tenants (two tenants can own <c>doc-1#0</c>) and across
/// versions (a prepared revision sits beside the published one). The tool therefore never
/// looks a chunk up by id alone: it builds the <see cref="StorageKey"/>
/// <c>(ctx.TenantId, chunkId, published version)</c> from the request's
/// <see cref="RetrievalContext"/> and the document registry, and passes the one row it
/// names through the <see cref="IDisclosureGuard"/> at
/// <see cref="DisclosureBoundary.McpTool"/>. Anything else — an unknown id, another
/// tenant's id, an unpublished version, a row above the caller's clearance — reads back as
/// <see cref="ChunkLookupResult.NotFoundOrDenied"/>.
/// </remarks>
[McpServerToolType]
public sealed class GetChunkTool
{
    private readonly ITenantChunkLookup _lookup;
    private readonly IDocumentRegistryReader _registry;
    private readonly IRetrievalContextAccessor _context;
    private readonly IDisclosureGuard _guard;

    /// <summary>Create the tool.</summary>
    /// <param name="lookup">The tenant-qualified chunk lookup.</param>
    /// <param name="registry">Names the published version of each document.</param>
    /// <param name="context">The ambient request context (one scope per tool call).</param>
    /// <param name="guard">Authorizes the chunk at <see cref="DisclosureBoundary.McpTool"/>.</param>
    public GetChunkTool(
        ITenantChunkLookup lookup,
        IDocumentRegistryReader registry,
        IRetrievalContextAccessor context,
        IDisclosureGuard guard)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(guard);
        _lookup = lookup;
        _registry = registry;
        _context = context;
        _guard = guard;
    }

    /// <summary>Fetch the full text of a chunk by its ChunkId, for the caller's tenant and published version only.</summary>
    [McpServerTool(Name = "get_chunk", ReadOnly = true, OpenWorld = false), Description(
        "Fetch a single chunk by its ChunkId (e.g. 'hr-vacation#0'). Read-only. " +
        "Returns not-found-or-denied when the id does not exist for the caller's tenant or the caller may not see it.")]
    public async Task<ChunkLookupResult> GetChunkAsync(
        [Description("The chunk identifier, e.g. 'hr-vacation#0'.")] string chunkId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkId);
        var context = McpBoundary.RequireContext(_context);
        var chunk = await McpBoundary.ResolveChunkAsync(_lookup, _registry, _guard, context, chunkId, cancellationToken)
            .ConfigureAwait(false);
        return chunk is null ? ChunkLookupResult.NotFoundOrDenied : ChunkLookupResult.Ok(chunk);
    }
}
