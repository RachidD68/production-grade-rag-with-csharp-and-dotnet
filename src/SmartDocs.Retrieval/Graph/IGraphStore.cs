namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// SmartDocs domain port for any property-graph store. Adapters: Neo4j
/// (ships in Ch 13 below), Memgraph + Cosmos DB Gremlin live as Phase-7
/// homework.
/// </summary>
public interface IGraphStore
{
    Task EnsureSchemaExistsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Create or update the entity with id <see cref="GraphEntity.Id"/>.
    /// </summary>
    /// <remarks>
    /// An adapter must either merge the property map additively (keys absent
    /// from the write are kept, as with Neo4j's <c>SET e += $props</c>) or
    /// replace it entirely. Both keep <see cref="GraphProvenance"/> sound: an
    /// additive merge keeps every <c>sd_src:*</c> key next to the facts it
    /// labels; a replace drops them together. An adapter must never keep old
    /// facts while dropping their <c>sd_*</c> keys.
    /// </remarks>
    Task UpsertEntityAsync(GraphEntity entity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Create or update the relation; same property-merge contract as
    /// <see cref="UpsertEntityAsync"/>.
    /// </summary>
    Task UpsertRelationAsync(GraphRelation relation, CancellationToken cancellationToken = default);

    /// <summary>Run an arbitrary Cypher (or equivalent) read query.</summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object>>> QueryAsync(
        string query,
        IReadOnlyDictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Find all entities within <paramref name="maxHops"/> of any node whose
    /// name fuzzy-matches one of <paramref name="entityNames"/>. Used by
    /// <see cref="GraphRetriever"/> and <see cref="LazyGraphRagRetriever"/> to assemble
    /// a contextual subgraph.
    /// </summary>
    /// <param name="entityNames">The seed names.</param>
    /// <param name="maxHops">The traversal radius (at least 1).</param>
    /// <param name="tenantId">
    /// When not <see langword="null"/>, the walk stays inside this tenant: a seed, every
    /// node on a path and every edge on it must be owned by <paramref name="tenantId"/>
    /// alone (see <see cref="GraphProvenance.TenantOf(GraphEntity)"/>), so a node the
    /// tenant can reach only through another tenant's node or edge is neither returned
    /// nor counted. <see langword="null"/> walks the whole graph.
    /// </param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    Task<IReadOnlyList<GraphEntity>> TraverseAsync(
        IEnumerable<string> entityNames,
        int maxHops,
        string? tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The unscoped walk: same as the tenant-aware overload with a
    /// <see langword="null"/> tenant. Kept so existing callers compile.
    /// </summary>
    [Obsolete("Pass the caller's tenant: TraverseAsync(entityNames, maxHops, tenantId, cancellationToken). " +
              "This overload walks every tenant's nodes and edges.")]
    Task<IReadOnlyList<GraphEntity>> TraverseAsync(
        IEnumerable<string> entityNames,
        int maxHops,
        CancellationToken cancellationToken = default) =>
        TraverseAsync(entityNames, maxHops, tenantId: null, cancellationToken);
}
