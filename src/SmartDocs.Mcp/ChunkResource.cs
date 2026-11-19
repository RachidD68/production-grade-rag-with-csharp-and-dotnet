using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Registry;

namespace SmartDocs.Mcp;

/// <summary>
/// MCP resource exposing chunk text by id through the resource <em>template</em>
/// <c>smartdocs://chunk/{id}</c>. Registered via <c>WithResources&lt;ChunkResource&gt;()</c>
/// / <c>WithResourcesFromAssembly()</c>; like the tools, the SDK constructs one instance
/// per read from DI, and the host begins one <see cref="RetrievalContext"/> scope per read.
/// <para>
/// The same boundary as <see cref="GetChunkTool"/> applies <em>before</em> the text is
/// returned: the id is resolved for the caller's tenant and published version only, and the
/// row passes the <see cref="IDisclosureGuard"/> at <see cref="DisclosureBoundary.McpTool"/>.
/// A chunk the caller may not see reads back the same "not found or not authorized" body as
/// a missing id, closing the resource-leakage gap where a raw resource read could exfiltrate
/// a confidential chunk by id.
/// </para>
/// </summary>
[McpServerResourceType]
public sealed class ChunkResource
{
    private readonly ITenantChunkLookup _lookup;
    private readonly IDocumentRegistryReader _registry;
    private readonly IRetrievalContextAccessor _context;
    private readonly IDisclosureGuard _guard;

    /// <summary>Create the resource.</summary>
    /// <param name="lookup">The tenant-qualified chunk lookup.</param>
    /// <param name="registry">Names the published version of each document.</param>
    /// <param name="context">The ambient request context (one scope per read).</param>
    /// <param name="guard">Authorizes the chunk at <see cref="DisclosureBoundary.McpTool"/>.</param>
    public ChunkResource(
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

    /// <summary>Read a chunk's text by id, for the caller's tenant and published version only.</summary>
    [McpServerResource(UriTemplate = "smartdocs://chunk/{id}", Name = "chunk", MimeType = "text/plain"),
     Description("The full text of a SmartDocs chunk, addressed by its ChunkId. " +
                 "Scoped to the caller's tenant and entitlements.")]
    public async Task<TextResourceContents> ReadChunkAsync(
        [Description("The chunk identifier, e.g. 'hr-vacation#0'.")] string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var context = McpBoundary.RequireContext(_context);
        var uri = $"smartdocs://chunk/{id}";
        var chunk = await McpBoundary.ResolveChunkAsync(_lookup, _registry, _guard, context, id, cancellationToken)
            .ConfigureAwait(false);

        return new TextResourceContents
        {
            Uri = uri,
            MimeType = "text/plain",
            // Deny (and conflate with not-found) BEFORE returning the text — resource-leakage mitigation.
            Text = chunk?.Text ?? $"Chunk '{id}' was not found or is not authorized for this caller.",
        };
    }
}
