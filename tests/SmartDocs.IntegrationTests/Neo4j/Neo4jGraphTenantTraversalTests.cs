using Neo4j.Driver;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Graph;

namespace SmartDocs.IntegrationTests.Neo4j;

/// <summary>
/// <see cref="Neo4jGraphStore.TraverseAsync(IEnumerable{string}, int, string?, CancellationToken)"/>
/// against a live Neo4j: two tenants write the same entity, each under its own
/// <c>{tenant}/{id}</c> node, and a tenant-scoped walk returns only the caller's nodes and
/// never crosses another tenant's node or edge at any hop. Gated behind
/// <c>RUN_NEO4J_INTEGRATION=1</c> plus <c>NEO4J_URI</c>, <c>NEO4J_USER</c> and
/// <c>NEO4J_PASSWORD</c>. Each run uses its own tenant ids and entity names and deletes its
/// nodes afterwards, so it can share a database with other data.
/// </summary>
[Trait("Category", "RealNeo4j")]
public sealed class Neo4jGraphTenantTraversalTests
{
    private const string GateVar = "RUN_NEO4J_INTEGRATION";
    private const string HowToRun = "set NEO4J_URI, NEO4J_USER and NEO4J_PASSWORD to a Neo4j 5 you may write to";

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task A_tenant_scoped_walk_returns_only_the_callers_nodes_and_never_crosses_another_tenants_edges()
    {
        var uri = Environment.GetEnvironmentVariable("NEO4J_URI");
        var user = Environment.GetEnvironmentVariable("NEO4J_USER");
        var password = Environment.GetEnvironmentVariable("NEO4J_PASSWORD");
        Assert.False(string.IsNullOrWhiteSpace(uri), "NEO4J_URI must be set when the gate is on.");

        var run = Guid.NewGuid().ToString("N")[..12];
        var tenantA = $"itest-a-{run}";
        var tenantB = $"itest-b-{run}";
        var acme = $"Acme{run}"; // one Lucene token, unique to this run

        var driver = GraphDatabase.Driver(uri!, AuthTokens.Basic(user ?? "neo4j", password ?? string.Empty));
        await using var store = new Neo4jGraphStore(driver);
        try
        {
            await store.EnsureSchemaExistsAsync();

            // Both tenants extract the same entity "acme": two nodes, one per namespace.
            await Entity(store, tenantA, "acme", acme);
            await Entity(store, tenantA, "pivot", "Pivot");
            await Entity(store, tenantA, "hidden", "Hidden");
            await Entity(store, tenantA, "far", "Far");
            await Entity(store, tenantB, "acme", acme);
            await Entity(store, tenantB, "secret", "Secret");
            await Entity(store, tenantB, "relay", "Relay");

            await Relation(store, tenantA, (tenantA, "acme"), (tenantA, "pivot"));
            await Relation(store, tenantB, (tenantB, "acme"), (tenantB, "secret"));
            // A tenant-A node reachable from A's seed only through tenant B's EDGE.
            await Relation(store, tenantB, (tenantA, "pivot"), (tenantA, "hidden"));
            // A tenant-A node reachable from A's seed only through tenant B's NODE.
            await Relation(store, tenantA, (tenantA, "acme"), (tenantB, "relay"));
            await Relation(store, tenantA, (tenantB, "relay"), (tenantA, "far"));

            await store.QueryAsync("CALL db.awaitIndexes(60)");

            var walkA = await store.TraverseAsync([acme], maxHops: 3, tenantId: tenantA);
            var walkB = await store.TraverseAsync([acme], maxHops: 3, tenantId: tenantB);

            Assert.Equal(
                [$"{tenantA}/acme", $"{tenantA}/pivot"],
                walkA.Select(e => e.Id).Order(StringComparer.Ordinal));
            Assert.All(walkA, e => Assert.Equal(tenantA, GraphProvenance.TenantOf(e)));

            Assert.Equal(
                [$"{tenantB}/acme", $"{tenantB}/secret"],
                walkB.Select(e => e.Id).Order(StringComparer.Ordinal));
            Assert.All(walkB, e => Assert.Equal(tenantB, GraphProvenance.TenantOf(e)));

            // Unscoped, the same walk sees the whole bridged component (the reason the scope exists).
            var unscoped = await store.TraverseAsync([acme], maxHops: 3, tenantId: null);
            Assert.Contains(unscoped, e => e.Id == $"{tenantA}/hidden");
            Assert.Contains(unscoped, e => e.Id == $"{tenantA}/far");
        }
        finally
        {
            await using var session = driver.AsyncSession();
            await session.ExecuteWriteAsync(async tx =>
            {
                var cursor = await tx.RunAsync(
                    "MATCH (e:Entity) WHERE e.id STARTS WITH $a OR e.id STARTS WITH $b DETACH DELETE e",
                    new { a = tenantA + "/", b = tenantB + "/" });
                await cursor.ConsumeAsync();
            });
        }
    }

    private static DocumentChunk Source(string tenant, string id)
    {
        var meta = new DocumentMetadata($"doc-{id}", "legal-contracts", "Legal", "Paris", "Internal", "Contract",
            2026, "itest", new DateOnly(2026, 3, 1), $"Title {id}")
        { TenantId = tenant };
        return new DocumentChunk($"doc-{id}#0", $"doc-{id}", 0, id, 0, id.Length, meta);
    }

    private static Task Entity(Neo4jGraphStore store, string tenant, string id, string name) =>
        store.UpsertEntityAsync(new GraphEntity(
            GraphProvenance.EntityId(tenant, id), "Client", name,
            GraphProvenance.Stamp(null, [Source(tenant, id)])));

    private static Task Relation(Neo4jGraphStore store, string writer, (string Tenant, string Id) from, (string Tenant, string Id) to) =>
        store.UpsertRelationAsync(new GraphRelation(
            GraphProvenance.EntityId(from.Tenant, from.Id), GraphProvenance.EntityId(to.Tenant, to.Id), "RELATES_TO",
            GraphProvenance.Stamp(null, [Source(writer, from.Id + "-" + to.Id)])));
}
