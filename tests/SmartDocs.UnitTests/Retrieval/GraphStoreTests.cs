using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;

namespace SmartDocs.UnitTests.Retrieval;

/// <summary>
/// <see cref="InMemoryGraphStore"/> keeps the <see cref="IGraphStore"/> merge contract
/// of the Neo4j adapter (additive <c>SET +=</c>, relations kept only between existing
/// endpoints) and reads the graph back through <see cref="IGraphReader"/>.
/// </summary>
public sealed class GraphStoreTests
{
    private static Dictionary<string, string> Props(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static DocumentChunk Source(string id, string? tenant)
    {
        var meta = new DocumentMetadata(id, "s", "d", "Paris", "Internal", "Policy", 2026, "a",
            new DateOnly(2026, 1, 1), "t")
        {
            TenantId = tenant,
        };
        return new DocumentChunk(id + "#0", id, 0, "x", 0, 1, meta);
    }

    [Fact]
    public async Task Upsert_merges_properties_additively_by_id()
    {
        var store = new InMemoryGraphStore();
        await store.UpsertEntityAsync(new GraphEntity("acme", "Client", "Acme", Props(("industry", "manufacturing"), ("value", "1.2M"))));
        await store.UpsertEntityAsync(new GraphEntity("acme", "Client", "Acme Corp", Props(("value", "1.5M"))));

        var acme = Assert.Single(store.Entities);
        Assert.Equal("Acme Corp", acme.Name);
        Assert.Equal("manufacturing", acme.Properties["industry"]);
        Assert.Equal("1.5M", acme.Properties["value"]);
        Assert.True(store.TryGetEntity("acme", out var found));
        Assert.Same(acme, found);
    }

    [Fact]
    public async Task A_relation_is_kept_only_when_both_endpoints_exist_and_is_merged_by_key()
    {
        var store = new InMemoryGraphStore();
        await store.UpsertEntityAsync(new GraphEntity("a", "T", "A", Props()));
        await store.UpsertRelationAsync(new GraphRelation("a", "missing", "R", Props()));
        await store.UpsertEntityAsync(new GraphEntity("b", "T", "B", Props()));
        await store.UpsertRelationAsync(new GraphRelation("a", "b", "R", Props(("k", "1"))));
        await store.UpsertRelationAsync(new GraphRelation("a", "b", "R", Props(("j", "2"))));

        var rel = Assert.Single(store.Relations);
        Assert.Equal("1", rel.Properties["k"]);
        Assert.Equal("2", rel.Properties["j"]);
        Assert.Equal(1, store.DroppedRelations);
    }

    [Fact]
    public async Task A_relation_type_is_sanitized_and_merged_like_the_Neo4j_adapter()
    {
        // Neo4j MERGEs on the sanitized relationship type ([A-Za-z0-9_] only) and reads
        // that type back, so "SIGNED-BY" and "SIGNED BY" are one relationship there.
        var store = new InMemoryGraphStore();
        await store.UpsertEntityAsync(new GraphEntity("a", "T", "A", Props()));
        await store.UpsertEntityAsync(new GraphEntity("b", "T", "B", Props()));
        await store.UpsertRelationAsync(new GraphRelation("a", "b", "SIGNED-BY", Props(("k", "1"))));
        await store.UpsertRelationAsync(new GraphRelation("a", "b", "SIGNED BY", Props(("j", "2"))));
        await store.UpsertRelationAsync(new GraphRelation("a", "b", "!!", Props()));

        Assert.Equal(["SIGNEDBY", "Unknown"], store.Relations.Select(r => r.Type).Order(StringComparer.Ordinal));
        var signed = store.Relations.Single(r => r.Type == "SIGNEDBY");
        Assert.Equal("1", signed.Properties["k"]);
        Assert.Equal("2", signed.Properties["j"]);
    }

    [Fact]
    public async Task Traverse_follows_relations_up_to_max_hops_in_both_directions()
    {
        var store = new InMemoryGraphStore();
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            await store.UpsertEntityAsync(new GraphEntity(id, "T", "Node " + id.ToUpperInvariant(), Props()));
        }
        await store.UpsertRelationAsync(new GraphRelation("b", "a", "R", Props()));
        await store.UpsertRelationAsync(new GraphRelation("b", "c", "R", Props()));
        await store.UpsertRelationAsync(new GraphRelation("c", "d", "R", Props()));

        var oneHop = await store.TraverseAsync(["node a"], maxHops: 1, tenantId: null);
        var twoHops = await store.TraverseAsync(["Node A"], maxHops: 2, tenantId: null);

        Assert.Equal(["a", "b"], oneHop.Select(e => e.Id).Order(StringComparer.Ordinal));
        Assert.Equal(["a", "b", "c"], twoHops.Select(e => e.Id).Order(StringComparer.Ordinal));
        Assert.Empty(await store.TraverseAsync(["nobody"], maxHops: 2, tenantId: null));
    }

    [Fact]
    public async Task A_tenant_scoped_traversal_walks_only_that_tenants_nodes_and_edges()
    {
        // a(A) -[A]- b(A) -[B]- c(A) -[A]- d(A), and a(A) -[A]- x(B) -[A]- c(A):
        // c and d are tenant A's, but A reaches them only through B's edge or B's node.
        var store = new InMemoryGraphStore();
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            await store.UpsertEntityAsync(new GraphEntity(id, "T", "Node " + id, GraphProvenance.Stamp(null, [Source("c" + id, "tenant-a")])));
        }
        await store.UpsertEntityAsync(new GraphEntity("x", "T", "Node x", GraphProvenance.Stamp(null, [Source("cx", "tenant-b")])));
        var byA = GraphProvenance.Stamp(null, [Source("ra", "tenant-a")]);
        var byB = GraphProvenance.Stamp(null, [Source("rb", "tenant-b")]);
        await store.UpsertRelationAsync(new GraphRelation("a", "b", "R", byA));
        await store.UpsertRelationAsync(new GraphRelation("b", "c", "R", byB));
        await store.UpsertRelationAsync(new GraphRelation("c", "d", "R", byA));
        await store.UpsertRelationAsync(new GraphRelation("a", "x", "R", byA));
        await store.UpsertRelationAsync(new GraphRelation("x", "c", "R", byA));

        var forA = await store.TraverseAsync(["Node a"], maxHops: 4, tenantId: "tenant-a");
        var forB = await store.TraverseAsync(["Node a"], maxHops: 4, tenantId: "tenant-b");
        var unscoped = await store.TraverseAsync(["Node a"], maxHops: 4, tenantId: null);

        Assert.Equal(["a", "b"], forA.Select(e => e.Id).Order(StringComparer.Ordinal));
        Assert.Empty(forB);   // the seed is not B's
        Assert.Equal(["a", "b", "c", "d", "x"], unscoped.Select(e => e.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_obsolete_traversal_overload_is_the_unscoped_walk()
    {
        IGraphStore store = new InMemoryGraphStore();
        await store.UpsertEntityAsync(new GraphEntity("a", "T", "Node a", Props()));
        await store.UpsertEntityAsync(new GraphEntity("b", "T", "Node b", Props()));
        await store.UpsertRelationAsync(new GraphRelation("a", "b", "R", Props()));

#pragma warning disable CS0618 // the old signature is kept for existing callers
        var walked = await store.TraverseAsync(["Node a"], 1);
#pragma warning restore CS0618

        Assert.Equal(["a", "b"], walked.Select(e => e.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_tenant_scoped_Neo4j_traversal_filters_the_seed_and_every_hop_on_sd_tenant()
    {
        var scoped = Neo4jGraphStore.TraverseCypher(maxHops: 3, tenantScoped: true);
        var unscoped = Neo4jGraphStore.TraverseCypher(maxHops: 3, tenantScoped: false);

        Assert.Contains("[*1..3]", scoped, StringComparison.Ordinal);
        Assert.Contains("WITH start WHERE start.sd_tenant = $tenantId", scoped, StringComparison.Ordinal);
        Assert.Contains("all(n IN nodes(p) WHERE n.sd_tenant = $tenantId", scoped, StringComparison.Ordinal);
        Assert.Contains("all(r IN relationships(p) WHERE r.sd_tenant = $tenantId", scoped, StringComparison.Ordinal);
        // Per-source records must agree too (a node two tenants wrote is nobody's).
        Assert.Contains("NOT k STARTS WITH 'sd_src:' OR n[k] ENDS WITH $tenantSuffix", scoped, StringComparison.Ordinal);
        Assert.Contains("NOT k STARTS WITH 'sd_src:' OR r[k] ENDS WITH $tenantSuffix", scoped, StringComparison.Ordinal);
        Assert.DoesNotContain("$tenantId", unscoped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reader_streams_everything_or_only_one_tenant()
    {
        var store = new InMemoryGraphStore();
        await store.UpsertEntityAsync(new GraphEntity("a", "T", "A", GraphProvenance.Stamp(null, [Source("ca", "tenant-a")])));
        await store.UpsertEntityAsync(new GraphEntity("b", "T", "B", GraphProvenance.Stamp(null, [Source("cb", "tenant-b")])));
        await store.UpsertEntityAsync(new GraphEntity("legacy", "T", "Legacy", Props()));
        await store.UpsertRelationAsync(new GraphRelation("a", "b", "R", GraphProvenance.Stamp(null, [Source("cb", "tenant-b")])));

        var all = await store.ReadEntitiesAsync().ToListAsync();
        var onlyA = await store.ReadEntitiesAsync("tenant-a").ToListAsync();
        var relationsA = await store.ReadRelationsAsync("tenant-a").ToListAsync();
        var relationsB = await store.ReadRelationsAsync("tenant-b").ToListAsync();

        Assert.Equal(3, all.Count);
        Assert.Equal("a", Assert.Single(onlyA).Id);
        Assert.Empty(relationsA);
        Assert.Single(relationsB);
    }

    [Fact]
    public void Tenant_provenance_is_absent_for_unstamped_sources_and_mixed_when_they_disagree()
    {
        var none = GraphProvenance.Stamp(null, [Source("c1", null)]);
        var mixed = GraphProvenance.Stamp(null, [Source("c1", "tenant-a"), Source("c2", "tenant-b")]);

        Assert.False(none.ContainsKey(GraphProvenance.TenantKey));
        Assert.Equal(GraphProvenance.MixedScope, mixed[GraphProvenance.TenantKey]);
        Assert.Null(GraphProvenance.TenantOf(new GraphEntity("x", "T", "X", none)));
        Assert.Null(GraphProvenance.TenantOf(new GraphEntity("x", "T", "X", mixed)));
    }

    [Fact]
    public void A_per_source_record_written_before_tenants_existed_still_parses()
    {
        // Five-part sd_src value (no tenant): its label is read; its tenant is unknown.
        var entity = new GraphEntity("x", "T", "X", Props(("sd_src:old#0", "Restricted|Paris|legal|2025|2025-01-01")));

        var meta = GraphProvenance.DeriveMetadata([entity], "x", "GraphNode", "graph", "t");

        Assert.Equal("Restricted", meta.ConfidentialityLevel);
        Assert.Equal("Paris", meta.Office);
        Assert.Null(meta.TenantId);
    }
}
