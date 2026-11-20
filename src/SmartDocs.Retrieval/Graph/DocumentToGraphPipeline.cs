using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Document → graph ingestion pipeline. For each chunk it extracts entities and
/// relations via <see cref="EntityExtractor"/> (one LLM call per chunk), then
/// collapses entities of one tenant whose names match case-insensitively onto one
/// canonical id, namespaced by the chunk's tenant
/// (<see cref="GraphProvenance.EntityId"/>: <c>{tenantId}/{entityId}</c>), rewrites
/// every relation endpoint to that canonical id, stamps
/// <see cref="GraphProvenance"/> (classification, scope, tenant and source chunk ids)
/// onto entities and relations, and upserts the result to the graph store.
/// </summary>
/// <remarks>
/// <para>
/// The pipeline works in two passes: it extracts every chunk first, then writes
/// all entities before any relation. Writing an edge only after both endpoints
/// exist matters because the Neo4j adapter MATCHes both ids — an edge written
/// before its endpoint (or with a non-canonical id) is silently dropped.
/// </para>
/// <para>
/// Tenancy: entities and relations never span tenants. The canonical id of an entity
/// read from a chunk of tenant <c>T</c> is <c>T/{id}</c>, the dedup by name runs per
/// tenant, and a relation endpoint resolves inside the source chunk's tenant only, so
/// two tenants that both mention <c>acme</c> write the two nodes <c>tenant-a/acme</c>
/// and <c>tenant-b/acme</c>. A chunk with no tenant (pre-tenancy) keeps the bare
/// extracted id. Community summaries built from a tenant-scoped read are keyed
/// <c>{tenantId}/community-{n}</c> (see <see cref="GraphRagPipeline"/>).
/// </para>
/// <para>
/// Incremental ingest is safe for classification: every write carries one
/// <c>sd_src:{tenantId}/{chunkId}</c> key per source chunk (<c>sd_src:{chunkId}</c>
/// for a chunk with no tenant; see <see cref="GraphProvenance"/>).
/// When a later run ingests a Public chunk about an entity first written from a
/// Restricted chunk, the store's additive merge (<c>SET e += $props</c>) keeps
/// the Restricted facts and the Restricted per-source key, so the derived label
/// stays Restricted. Labels only ever tighten; dropping a source needs a rebuild.
/// A graph written before per-source keys existed (no <c>sd_src:*</c> key on a
/// node) has no record of where its old facts came from: rebuild it from its
/// source chunks rather than ingesting into it incrementally.
/// </para>
/// <para>
/// Limits, on purpose: the dedup is lowercase-exact on the name and is scoped
/// to one tenant within a single <see cref="IngestAsync"/> call. "Ada", "Ada Lovelace" and
/// "A. Lovelace" stay three nodes, and an entity ingested again in a later run
/// is merged by the store on its id only.
/// </para>
/// </remarks>
public sealed class DocumentToGraphPipeline
{
    private readonly EntityExtractor _extractor;
    private readonly IGraphStore _store;

    /// <summary>Create the pipeline over an extractor and a destination graph store.</summary>
    public DocumentToGraphPipeline(EntityExtractor extractor, IGraphStore store)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        ArgumentNullException.ThrowIfNull(store);
        _extractor = extractor;
        _store = store;
    }

    /// <summary>
    /// Extract, deduplicate and upsert the entities and relations found in
    /// <paramref name="chunks"/>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A chunk's tenant id is empty or contains <c>/</c> or <c>|</c>, so its entity ids could not
    /// be namespaced unambiguously. The chunk is refused before it is sent to the extractor,
    /// and nothing from the call is written (writes start only after every chunk is extracted).
    /// </exception>
    public async Task IngestAsync(IEnumerable<DocumentChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        await _store.EnsureSchemaExistsAsync(cancellationToken).ConfigureAwait(false);

        // Per tenant: name (case-insensitive) -> canonical id; every extractor id ever seen -> canonical id.
        var nameToId = new Dictionary<(string? Tenant, string Name), string>(TenantScopedKey.IgnoreCase);
        var aliasToId = new Dictionary<(string? Tenant, string Id), string>(TenantScopedKey.Ordinal);
        var entities = new Dictionary<string, EntityAccumulator>(StringComparer.Ordinal);
        var pending = new List<(GraphRelation Relation, Dictionary<string, string> LocalIds, DocumentChunk Source)>();

        // Pass 1: extract and resolve.
        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tenant = chunk.Metadata.TenantId;
            GraphProvenance.EnsureNamespaceSafeTenant(tenant, nameof(chunks));
            var extraction = await _extractor.ExtractAsync(chunk.Text, cancellationToken).ConfigureAwait(false);
            var localIds = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var entity in extraction.Entities)
            {
                if (string.IsNullOrEmpty(entity.Name))
                {
                    continue;
                }
                if (!nameToId.TryGetValue((tenant, entity.Name), out var canonicalId))
                {
                    canonicalId = GraphProvenance.EntityId(tenant, string.IsNullOrEmpty(entity.Id) ? entity.Name : entity.Id);
                    nameToId[(tenant, entity.Name)] = canonicalId;
                }
                if (!string.IsNullOrEmpty(entity.Id))
                {
                    localIds[entity.Id] = canonicalId;
                    aliasToId.TryAdd((tenant, entity.Id), canonicalId);
                }

                if (!entities.TryGetValue(canonicalId, out var acc))
                {
                    acc = new EntityAccumulator(entity with { Id = canonicalId });
                    entities[canonicalId] = acc;
                }
                acc.Merge(entity.Properties, chunk);
            }

            foreach (var rel in extraction.Relations)
            {
                pending.Add((rel, localIds, chunk));
            }
        }

        // Pass 2: entities first, so every relation endpoint exists when it is written.
        foreach (var acc in entities.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _store.UpsertEntityAsync(acc.Build(), cancellationToken).ConfigureAwait(false);
        }

        // Relations, endpoints rewritten to canonical ids and deduplicated.
        var relations = new Dictionary<(string From, string To, string Type), (GraphRelation Relation, List<DocumentChunk> Sources)>();
        foreach (var (rel, localIds, source) in pending)
        {
            var tenant = source.Metadata.TenantId;
            var from = Resolve(rel.FromId, tenant, localIds, aliasToId);
            var to = Resolve(rel.ToId, tenant, localIds, aliasToId);
            if (from is null || to is null)
            {
                continue;
            }
            var key = (from, to, rel.Type);
            if (!relations.TryGetValue(key, out var entry))
            {
                entry = (rel with { FromId = from, ToId = to }, []);
                relations[key] = entry;
            }
            entry.Sources.Add(source);
        }
        foreach (var (rel, sources) in relations.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stamped = rel with { Properties = GraphProvenance.Stamp(rel.Properties, sources) };
            await _store.UpsertRelationAsync(stamped, cancellationToken).ConfigureAwait(false);
        }
    }

    // Chunk-local id first (the extractor's own slug in this chunk), then any id
    // seen elsewhere in the run for the same tenant, then the id in the tenant's
    // namespace (it may already exist in the store from an earlier run). An endpoint
    // never resolves into another tenant's namespace. Empty endpoints are dropped.
    private static string? Resolve(
        string id,
        string? tenant,
        Dictionary<string, string> localIds,
        Dictionary<(string? Tenant, string Id), string> aliasToId)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        return localIds.TryGetValue(id, out var local) ? local
            : aliasToId.TryGetValue((tenant, id), out var global) ? global
            : GraphProvenance.EntityId(tenant, id);
    }

    /// <summary>Compares a (tenant, key) pair: the tenant ordinally, the key as configured.</summary>
    private sealed class TenantScopedKey(StringComparer keyComparer) : IEqualityComparer<(string? Tenant, string Key)>
    {
        public static readonly TenantScopedKey Ordinal = new(StringComparer.Ordinal);
        public static readonly TenantScopedKey IgnoreCase = new(StringComparer.OrdinalIgnoreCase);

        public bool Equals((string? Tenant, string Key) x, (string? Tenant, string Key) y) =>
            string.Equals(x.Tenant, y.Tenant, StringComparison.Ordinal) && keyComparer.Equals(x.Key, y.Key);

        public int GetHashCode((string? Tenant, string Key) obj) =>
            HashCode.Combine(obj.Tenant is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.Tenant), keyComparer.GetHashCode(obj.Key));
    }

    /// <summary>Merges every sighting of one canonical entity across chunks.</summary>
    private sealed class EntityAccumulator(GraphEntity first)
    {
        private readonly Dictionary<string, string> _properties = new(StringComparer.Ordinal);
        private readonly List<DocumentChunk> _sources = [];

        // First sighting wins per property key; later sightings only add keys.
        public void Merge(IReadOnlyDictionary<string, string> properties, DocumentChunk source)
        {
            foreach (var (key, value) in GraphProvenance.OrEmpty(properties))
            {
                _properties.TryAdd(key, value);
            }
            _sources.Add(source);
        }

        public GraphEntity Build() =>
            first with { Properties = GraphProvenance.Stamp(_properties, _sources) };
    }
}
