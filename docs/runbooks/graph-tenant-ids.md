# Runbook: graph tenant ids (`{tenant}/{id}` nodes beside pre-tenancy bare-id nodes)

**Alert:** none; this is a migration condition, not a runtime signal ([alerts.md](../operations/alerts.md#signals-with-no-rule)).

**Trigger:** a Neo4j graph that was written before the second-edition tenancy work is now read by a tenant-scoped retriever (`GraphRetriever`, `LazyGraphRagRetriever`, `GraphRagPipeline` with a `RetrievalContext`), or an ingest fails with `ArgumentException` on a tenant id.

## How entity ids are namespaced

`DocumentToGraphPipeline` names every entity it reads from a chunk of tenant `T` as `T/{id}` (`GraphProvenance.EntityId`). Two tenants that both mention `acme` write two nodes, `tenant-a/acme` and `tenant-b/acme`, and a relation endpoint never resolves into another tenant's namespace. A chunk with no tenant (`DocumentMetadata.TenantId` is null) keeps the bare extracted id, as in the first edition.

Each node and relation also carries per-source provenance keys, `sd_src:{tenant}/{chunkId}`, whose value ends with `|{tenant}`. A tenant-scoped `TraverseAsync` keeps a seed, and every node and edge of a path, only when the aggregate `sd_tenant` and every one of those records name the caller's tenant alone.

Both encodings split on `/` and `|`. A tenant id that contains either character is therefore refused with `ArgumentException` by `GraphProvenance.EntityId`, `GraphProvenance.Stamp`, `DocumentToGraphPipeline.IngestAsync` (before the chunk is sent to the extractor) and `Neo4jGraphStore.TraverseAsync`. `RetrievalContext.TenantId` already refuses `/` and `@`, so a request context can never carry a `/`. A `|` would reach the graph only from chunk metadata or from a direct call.

**Fix for that error:** correct the tenant id at the source, meaning the ingest metadata or the identity provider's `tid` mapping. Do not escape it. There is no escaping scheme, and a tenant id has to be the same string everywhere it is stamped.

## What a graph written before tenancy looks like

- **Bare-id nodes stay where they are.** Nodes such as `acme`, written before ids were namespaced, have no `sd_tenant` key, or carry five-part `sd_src:*` records that have no tenant part. `GraphProvenance.TenantOf` reads them as unknown ownership, so every tenant-scoped read denies them. They are not lost: an unscoped read (no accessor, `tenantId: null`) still returns them.
- **Re-ingest adds nodes beside them and never moves them.** Ingesting the same chunks again with tenant-stamped metadata writes `tenant-a/acme` next to the old `acme`. `MERGE (e:Entity { id: $id })` matches on the id only, so the old node is neither renamed nor merged. Its edges stay attached to the bare ids.
- **No migration exists.** Nothing rewrites bare ids to `{tenant}/{id}`, on purpose. A bare node may hold facts from several tenants' chunks, and its provenance does not always say which fact came from which chunk (graphs written before the per-source `sd_src:*` keys have no record at all). Any automatic split would have to guess, and a wrong guess discloses one tenant's facts to another.

The result is a graph where tenant-scoped reads see only the namespaced nodes, unscoped reads see both generations, and the bare nodes are stranded until someone removes them.

## Procedure: rebuild the graph

The graph is derived data. The source chunks are the system of record, so the fix is to rebuild the graph from them, not to edit it in place.

### 1. Check whether the graph needs it

```cypher
// Bare-id (pre-tenancy) nodes: no tenant namespace in the id and no sd_tenant key.
MATCH (e:Entity) WHERE NOT e.id CONTAINS '/' AND e.sd_tenant IS NULL
RETURN count(e) AS bareNodes;

// Namespaced nodes per tenant.
MATCH (e:Entity) WHERE e.id CONTAINS '/'
RETURN split(e.id, '/')[0] AS tenant, count(e) AS nodes ORDER BY tenant;

// Nodes whose provenance already disagrees (denied to every tenant).
MATCH (e:Entity) WHERE e.sd_tenant = 'Mixed' RETURN count(e) AS mixedNodes;
```

If `bareNodes` is 0 and every source chunk carries a tenant, nothing needs to be done.

### 2. Stop graph ingest

Pause whatever runs `DocumentToGraphPipeline.IngestAsync` and the community-summary indexer, so that nothing writes during the rebuild.

### 3. Back up the database

On Neo4j Community, stop the server and run `neo4j-admin database dump neo4j --to-path=<dir>`. On AuraDB, take a snapshot from the console. The dump is your rollback.

### 4. Rebuild into an empty graph

Prefer a fresh Neo4j instance over deleting in place. `Neo4jGraphStore` opens sessions on the server's default database, and Community edition has only one user database, so "fresh" means a new instance:

1. Point the graph store at the empty instance (`UseNeo4j(...)` with the new URI).
2. Run `EnsureSchemaExistsAsync`, which creates the `entity_id` uniqueness constraint and the `entity_name` full-text index.
3. Re-ingest **every** source chunk through `DocumentToGraphPipeline.IngestAsync`, each one with its `DocumentMetadata.TenantId` set. A chunk left without a tenant writes a bare-id node again.
4. Rebuild the community summaries per tenant (`GraphRagPipeline` with a tenant-scoped context), which writes ids of the form `{tenant}/community-{n}`.

If you have to rebuild in place instead, delete the old graph in batches before re-ingesting:

```cypher
// Run as an implicit (auto-commit) transaction, e.g. prefix with :auto in Neo4j Browser.
MATCH (e:Entity) CALL { WITH e DETACH DELETE e } IN TRANSACTIONS OF 10000 ROWS;
```

Do not delete only the bare nodes and keep the rest. A namespaced node can carry per-source records from earlier runs, and those labels only tighten, so a partial delete keeps stale facts on nodes that are still live.

### 5. Verify

- The first query from step 1 returns `bareNodes = 0`.
- For two tenants that share an entity name, a tenant-scoped `TraverseAsync` returns only `{tenant}/...` ids. The gated test `tests/SmartDocs.IntegrationTests/Neo4j/Neo4jGraphTenantTraversalTests.cs` checks exactly this. Run it against the rebuilt instance with `RUN_NEO4J_INTEGRATION=1` and `NEO4J_URI` / `NEO4J_USER` / `NEO4J_PASSWORD` set; it writes and deletes its own run-scoped nodes.
- Resume ingest, then repoint readers if you built a new instance.

### 6. Roll back

Restore the dump from step 3 (`neo4j-admin database load`) and point the store back at it. Tenant-scoped reads go back to denying the bare nodes. They never return them, so a rollback does not reopen a disclosure.
