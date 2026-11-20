using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// In-process <see cref="IGraphStore"/> and <see cref="IGraphReader"/> with the
/// write semantics of the Neo4j adapter, for samples, tests and offline runs.
/// </summary>
/// <remarks>
/// <para>
/// Writes follow <see cref="Neo4jGraphStore"/>: an entity is merged by id with
/// Cypher's <c>SET e += $props</c> (new keys added, existing keys overwritten,
/// absent keys kept; name and type take the latest write), and a relation is kept
/// only when both endpoint ids already exist (the adapter MATCHes both). A relation
/// is merged on <c>(from, to, sanitized type)</c> the same way and stored with the
/// sanitized type, as Neo4j stores and returns it (only <c>[A-Za-z0-9_]</c> is kept,
/// and a type with none of them becomes <c>Unknown</c>), so two types that differ only
/// in stripped characters are one relation in both stores. Entity ids are compared
/// ordinally (case-sensitive), as Neo4j compares the <c>id</c> property. So
/// <see cref="GraphProvenance"/> stays monotonic here exactly as it does in Neo4j.
/// </para>
/// <para>
/// <see cref="TraverseAsync"/> seeds on every entity whose name contains a seed name
/// (case-insensitive; Neo4j uses its full-text index), then walks relations in both
/// directions up to <c>maxHops</c>. Given a tenant, it skips every seed, node and
/// relation that tenant does not own alone (<see cref="GraphProvenance.TenantOf(GraphEntity)"/>)
/// at each hop, so the walk never passes through another tenant's facts. <see cref="QueryAsync"/> is not supported: there
/// is no Cypher engine here.
/// </para>
/// <para>
/// Thread-safe: every member takes one lock. Reads stream a snapshot taken under it.
/// </para>
/// </remarks>
public sealed class InMemoryGraphStore : IGraphStore, IGraphReader
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, GraphEntity> _entities = new(StringComparer.Ordinal);
    private readonly Dictionary<(string From, string To, string Type), GraphRelation> _relations = [];
    private int _droppedRelations;

    /// <summary>A snapshot of the entities, in first-write order.</summary>
    public IReadOnlyList<GraphEntity> Entities
    {
        get
        {
            lock (_gate)
            {
                return [.. _entities.Values];
            }
        }
    }

    /// <summary>A snapshot of the relations, in first-write order.</summary>
    public IReadOnlyList<GraphRelation> Relations
    {
        get
        {
            lock (_gate)
            {
                return [.. _relations.Values];
            }
        }
    }

    /// <summary>Relations not stored because an endpoint did not exist yet.</summary>
    public int DroppedRelations
    {
        get
        {
            lock (_gate)
            {
                return _droppedRelations;
            }
        }
    }

    /// <summary>Look up one entity by id.</summary>
    public bool TryGetEntity(string id, [MaybeNullWhen(false)] out GraphEntity entity)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (_gate)
        {
            return _entities.TryGetValue(id, out entity);
        }
    }

    /// <inheritdoc />
    public Task EnsureSchemaExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task UpsertEntityAsync(GraphEntity entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrEmpty(entity.Id);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _entities[entity.Id] = _entities.TryGetValue(entity.Id, out var stored)
                ? entity with { Properties = SetPlus(stored.Properties, entity.Properties) }
                : entity with { Properties = SetPlus(null, entity.Properties) };
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpsertRelationAsync(GraphRelation relation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relation);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (relation.FromId is null || relation.ToId is null ||
                !_entities.ContainsKey(relation.FromId) || !_entities.ContainsKey(relation.ToId))
            {
                _droppedRelations++;
                return Task.CompletedTask;
            }
            var type = Neo4jGraphStore.Sanitize(relation.Type ?? string.Empty);
            var key = (relation.FromId, relation.ToId, type);
            _relations[key] = _relations.TryGetValue(key, out var stored)
                ? relation with { Type = type, Properties = SetPlus(stored.Properties, relation.Properties) }
                : relation with { Type = type, Properties = SetPlus(null, relation.Properties) };
        }
        return Task.CompletedTask;
    }

    /// <summary>Not supported: the in-memory store has no query language.</summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    public Task<IReadOnlyList<IReadOnlyDictionary<string, object>>> QueryAsync(
        string query,
        IReadOnlyDictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("InMemoryGraphStore has no query language; use TraverseAsync or IGraphReader.");

    /// <inheritdoc />
    public Task<IReadOnlyList<GraphEntity>> TraverseAsync(
        IEnumerable<string> entityNames,
        int maxHops,
        string? tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entityNames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHops);
        cancellationToken.ThrowIfCancellationRequested();
        var seeds = entityNames.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (seeds.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<GraphEntity>>([]);
        }

        lock (_gate)
        {
            // Only the tenant's own edges between the tenant's own nodes are walkable.
            var neighbours = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var ((from, to, _), relation) in _relations)
            {
                if (tenantId is not null &&
                    (!Owns(tenantId, GraphProvenance.TenantOf(relation)) ||
                     !Owns(tenantId, GraphProvenance.TenantOf(_entities[from])) ||
                     !Owns(tenantId, GraphProvenance.TenantOf(_entities[to]))))
                {
                    continue;
                }
                Neighbours(neighbours, from).Add(to);
                Neighbours(neighbours, to).Add(from);
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<GraphEntity>();
            var frontier = new List<string>();
            foreach (var entity in _entities.Values)
            {
                if (seeds.Exists(n => entity.Name?.Contains(n, StringComparison.OrdinalIgnoreCase) == true) &&
                    (tenantId is null || Owns(tenantId, GraphProvenance.TenantOf(entity))) &&
                    visited.Add(entity.Id))
                {
                    result.Add(entity);
                    frontier.Add(entity.Id);
                }
            }

            for (var hop = 0; hop < maxHops && frontier.Count > 0; hop++)
            {
                var next = new List<string>();
                foreach (var id in frontier)
                {
                    if (!neighbours.TryGetValue(id, out var adjacent))
                    {
                        continue;
                    }
                    foreach (var other in adjacent)
                    {
                        if (visited.Add(other))
                        {
                            result.Add(_entities[other]);
                            next.Add(other);
                        }
                    }
                }
                frontier = next;
            }
            return Task.FromResult<IReadOnlyList<GraphEntity>>(result);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<GraphEntity> ReadEntitiesAsync(
        string? tenantId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var entity in Entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tenantId is null || string.Equals(GraphProvenance.TenantOf(entity), tenantId, StringComparison.Ordinal))
            {
                yield return entity;
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<GraphRelation> ReadRelationsAsync(
        string? tenantId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var relation in Relations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tenantId is null || string.Equals(GraphProvenance.TenantOf(relation), tenantId, StringComparison.Ordinal))
            {
                yield return relation;
            }
        }
    }

    private static bool Owns(string tenantId, string? owner) =>
        string.Equals(owner, tenantId, StringComparison.Ordinal);

    private static List<string> Neighbours(Dictionary<string, List<string>> map, string id)
    {
        if (!map.TryGetValue(id, out var list))
        {
            list = [];
            map[id] = list;
        }
        return list;
    }

    // Cypher's SET x += $props over a property map (null treated as empty).
    private static Dictionary<string, string> SetPlus(
        IReadOnlyDictionary<string, string>? stored, IReadOnlyDictionary<string, string>? incoming)
    {
        var merged = new Dictionary<string, string>(GraphProvenance.OrEmpty(stored), StringComparer.Ordinal);
        foreach (var (key, value) in GraphProvenance.OrEmpty(incoming))
        {
            merged[key] = value;
        }
        return merged;
    }
}
