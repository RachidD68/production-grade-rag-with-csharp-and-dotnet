using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;

namespace SmartDocs.Mcp;

/// <summary>The boundary rules every MCP tool shares.</summary>
internal static class McpBoundary
{
    /// <summary>The request's context; a call without one is denied (no anonymous fallback scope).</summary>
    public static RetrievalContext RequireContext(IRetrievalContextAccessor accessor) =>
        accessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.McpTool);

    /// <summary>
    /// Resolve <paramref name="chunkId"/> for the caller and authorize it at
    /// <see cref="DisclosureBoundary.McpTool"/>: read the caller's tenant's rows, build the
    /// tenant-qualified <see cref="StorageKey"/> <c>(ctx.TenantId, chunkId, published version)</c>
    /// from the registry, and pass that one row through the guard. <see langword="null"/> when
    /// the id is unknown, unpublished or denied; the cases are indistinguishable by design.
    /// </summary>
    /// <remarks>
    /// A row stamped for another tenant can only come from a broken lookup adapter (the port is
    /// tenant-qualified). Such rows are sent to the guard as well, so they are withheld with a
    /// <c>tenant-leak-prevented</c> incident instead of being dropped silently.
    /// </remarks>
    public static async Task<DocumentChunk?> ResolveChunkAsync(
        ITenantChunkLookup lookup,
        IDocumentRegistryReader registry,
        IDisclosureGuard guard,
        RetrievalContext context,
        string chunkId,
        CancellationToken cancellationToken)
    {
        var rows = await lookup.GetVersionsAsync(context.TenantId, chunkId, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var candidates = new List<RetrievalResult>();
        if (await PublishedKeyAsync(registry, context, chunkId, rows, cancellationToken).ConfigureAwait(false) is { } key
            && rows.FirstOrDefault(r => r.StorageKey == key) is { } published)
        {
            candidates.Add(new RetrievalResult(published, 1.0));
        }
        candidates.AddRange(rows
            .Where(r => !string.Equals(r.Metadata.TenantId, context.TenantId, StringComparison.Ordinal))
            .Select(r => new RetrievalResult(r, 0.0)));
        if (candidates.Count == 0)
        {
            return null;
        }

        var result = await guard.AuthorizeAsync(DisclosureBoundary.McpTool, context, candidates, cancellationToken).ConfigureAwait(false);
        return result.Permitted
            .Select(p => p.Chunk)
            .FirstOrDefault(c => string.Equals(c.Metadata.TenantId, context.TenantId, StringComparison.Ordinal)
                && string.Equals(c.ChunkId, chunkId, StringComparison.Ordinal));
    }

    // One registry read for the documents the rows name, under the caller's tenant and pinned generation.
    private static async Task<StorageKey?> PublishedKeyAsync(
        IDocumentRegistryReader registry,
        RetrievalContext context,
        string chunkId,
        IReadOnlyList<DocumentChunk> rows,
        CancellationToken cancellationToken)
    {
        List<DocumentKey> documents = [.. rows
            .Select(r => new DocumentKey(context.IndexGeneration, context.TenantId, r.DocumentId))
            .Distinct()];
        var published = await registry.GetPublishedVersionsAsync(documents, cancellationToken).ConfigureAwait(false);
        foreach (var document in documents)
        {
            if (published.GetValueOrDefault(document) is { } version)
            {
                return new StorageKey(context.TenantId, chunkId, version);
            }
        }
        return null;
    }
}
