namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Reads a whole graph back, entity by entity and relation by relation. Eager
/// GraphRAG (<see cref="GraphRagPipeline"/>) summarizes communities from it, so
/// both GraphRAG modes work from the one graph that
/// <see cref="DocumentToGraphPipeline"/> wrote to the <see cref="IGraphStore"/>.
/// </summary>
/// <remarks>
/// A separate interface, so that every existing <see cref="IGraphStore"/> double
/// keeps compiling. <see cref="InMemoryGraphStore"/> and
/// <see cref="Neo4jGraphStore"/> implement both.
/// <para>
/// Consistency: a read is not guaranteed to be a snapshot. <see cref="InMemoryGraphStore"/>
/// streams a copy taken under its lock, but <see cref="Neo4jGraphStore"/> pages with
/// <c>SKIP</c>/<c>LIMIT</c>, one read transaction per page, so a write that runs during
/// the read can make a row be skipped or returned twice. Read while ingestion is
/// quiescent (as <see cref="GraphRagPipeline"/> does after its own ingest), or rebuild
/// the summaries after the next ingest.
/// </para>
/// </remarks>
public interface IGraphReader
{
    /// <summary>
    /// Stream every entity, or, when <paramref name="tenantId"/> is set, only the
    /// entities whose provenance belongs to that tenant alone
    /// (<see cref="GraphProvenance.TenantOf(GraphEntity)"/>).
    /// </summary>
    /// <param name="tenantId">The tenant to keep; <see langword="null"/> reads the whole graph.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    IAsyncEnumerable<GraphEntity> ReadEntitiesAsync(string? tenantId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stream every relation, or, when <paramref name="tenantId"/> is set, only the
    /// relations whose provenance belongs to that tenant alone
    /// (<see cref="GraphProvenance.TenantOf(GraphRelation)"/>).
    /// </summary>
    /// <param name="tenantId">The tenant to keep; <see langword="null"/> reads the whole graph.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    IAsyncEnumerable<GraphRelation> ReadRelationsAsync(string? tenantId = null, CancellationToken cancellationToken = default);
}
