# Graph data: tenant-scoped traversal, the store contract, server notes and alternative backends

Companion reference for the book chapter *Graph Data and Entity Resolution*. The chapter keeps the
decision (add a graph retriever only for relationship questions the evaluation shows failing), the
failure modes (under- and over-merged entities, classification laundering, a walk that crosses a
tenant) and the code-reading path (`DocumentToGraphPipeline`, `GraphProvenance`,
`GraphRetriever`, `IGraphStore`). This page keeps the detail it points to. The code lives in
`src/SmartDocs.Retrieval/Graph/`.

## Tenant-scoped traversal: what changed in the second edition

Two tenant gaps of the first-edition graph are closed in code.

1. **The traversal side channel.** Picture P and R owned by tenant A, joined only through Q, which
   tenant B wrote. When the tenant filter ran only on the result of an unscoped walk, tenant A's
   query on P returned R. No B content was shown, but R's presence revealed that B's graph connects
   the two. The tenant-aware `IGraphStore.TraverseAsync(entityNames, maxHops, tenantId, ct)` now
   checks ownership on every hop:
   - `Neo4jGraphStore` filters the seed and every node and relationship of each path on
     `sd_tenant = $tenantId` and on the per-source `sd_src:*` records (each must end with
     `|{tenantId}`), so a node or edge that any other tenant contributed to is not walked.
   - `InMemoryGraphStore` skips every seed, node and relation the tenant does not own alone.
2. **Cross-tenant denial of service.** Two tenants extracting `acme` used to write one mixed node
   that was then dropped for both. `GraphProvenance.EntityId` now prefixes every id with its
   tenant (`tenant-a/acme`, `tenant-b/acme`), so tenant B mentioning an entity can neither mix
   A's node nor make it vanish.

## What remains open

- **Fan-out is unbounded** in the shipped walk. A hub inside one tenant costs as much as before;
  bound it in Cypher (the chapter shows a seed limit and a degree cap).
- **Nodes mixed before namespacing**, or by a writer that bypasses `DocumentToGraphPipeline`,
  still fail closed and are denied to both tenants. Re-ingesting adds namespaced nodes beside the
  old bare-id ones instead of migrating them; [runbooks/graph-tenant-ids.md](../runbooks/graph-tenant-ids.md)
  rebuilds the graph.
- **Tenant ids the namespace cannot hold.** An empty tenant id, or one containing `/` or `|`, is
  refused with an `ArgumentException` by the ingest pipeline (before the extractor runs), by
  `GraphProvenance` and by the Neo4j walk (before any round trip). With either character two
  different (tenant, id) pairs could produce the same node id.
- **`Mixed` is a reserved value** (`GraphProvenance.MixedScope`). A real tenant whose id is the
  literal `Mixed` is read as unknown ownership and denied every graph result; reject that id at
  onboarding. This is also in [production-readiness.md](../production-readiness.md).
- **The obsolete two-argument `TraverseAsync`** walks every tenant. It is marked `[Obsolete]`;
  treat its warning as an error.
- **Strongest isolation** is still one graph per tenant (a database per tenant in Neo4j
  Enterprise or Aura). Database-side property-based access control is defense in depth; the
  in-process checks are the ones the tests can see.

## The `IGraphStore` contract rules

From the XML documentation of `IGraphStore`:

- An adapter must merge the property map additively or replace it entirely; it must never keep old
  facts while dropping their `sd_*` keys, or provenance breaks.
- Given a tenant, `TraverseAsync` must keep the seed, every node on a path and every edge on it
  inside that tenant alone. `null` walks the whole graph.
- `IGraphReader`, a separate interface, streams the whole graph back for eager GraphRAG.

## Testing without a live Neo4j

`InMemoryGraphStore` implements `IGraphStore` and `IGraphReader` with the Neo4j adapter's write
semantics: entities merge by id additively, a relation is kept only when both endpoints exist, and
types are sanitized the same way. It has no Cypher engine (`QueryAsync` is not supported) and
seeds by substring rather than the full-text index. The unit tests wire a real `EntityExtractor`
over a stub `IChatClient` returning canned JSON (`tests/SmartDocs.UnitTests/Retrieval/GraphHardeningTests.cs`,
`GraphUnificationTests.cs`).

The live leg is `tests/SmartDocs.IntegrationTests/Neo4j/Neo4jGraphTenantTraversalTests.cs`,
gated behind `RUN_NEO4J_INTEGRATION=1` plus `NEO4J_URI`, `NEO4J_USER` and `NEO4J_PASSWORD`. It
passed on 2026-11-26 against a local Neo4j Community 2026.10.2 on a Temurin 21 JRE, and again on Temurin 25
([live-matrix-2026-11-26.md](../qualification/live-matrix-2026-11-26.md)). That qualifies the
tenant-scoped walk on one local server, not Neo4j AuraDB, the Container Apps deployment or
capacity; run it against your own server before relying on it.

## Server notes

The Azure template pins Neo4j 5.26 Community, the long-term-support line (the final 5.x release;
Neo4j states support until June 2028, checked 2026-11-25); `docs/local-setup.md` accepts 5.26 or a
2026.x release.
Newer calendar-versioned Neo4j releases add a Cypher `SEARCH` clause (an alternative to the
`db.index.fulltext.queryNodes` procedure the adapter calls, which is still supported) and
property-based access control that can reference user tags. Neither is used by the adapter.

## Alternative backends

`IGraphStore` is a port, so the backend is a swap: Neo4j AuraDB (managed, `neo4j+s://` URI),
Azure Cosmos DB for Apache Gremlin, Memgraph (Bolt-compatible, in-memory-first) or Apache AGE on
PostgreSQL. Whichever you pick, the adapter must honor the property-merge contract above. None of
these has an adapter in the repository.

## `Neo4jContextProvider` (third party)

Neo4j publishes `Neo4j.AgentFramework.GraphRAG` on NuGet as a prerelease (0.1.0-preview.2, last
updated 2026-03-31, checked on nuget.org on 2026-11-25; source in the `neo4j-labs/neo4j-maf-provider`
repository). Its
`Neo4jContextProvider` is an `AIContextProvider`: you give it the driver, an index, an embedding
generator, a `TopK`, and optionally a Cypher `RetrievalQuery` that expands each vector hit across
the graph. It runs before every model call, whether the question is relational or not, and it
knows nothing about `sd_*` provenance or tenants, so tenant scoping becomes the `RetrievalQuery`'s
job. The repository does not reference it; test it against the Agent Framework packages pinned in
`Directory.Packages.props` before adopting it.

## Provenance keys and the incremental-ingest test

Moved from the book chapter on 2026-11-25.

```csharp
// from src/SmartDocs.Retrieval/Graph/GraphProvenance.cs
public const string KeyPrefix = "sd_";
public const string ConfidentialityKey = "sd_confidentiality";
public const string OfficeKey = "sd_office";
// ...
public const string TenantKey = "sd_tenant";
public const string SourceChunksKey = "sd_sourceChunkIds";
public const string SourceKeyPrefix = "sd_src:";
public const string MixedScope = "Mixed";
public const string MostRestrictiveLevel = "Confidential";
```

`sd_lastModified` and `sd_fiscalYear` carry the latest source date among a node's sources; each
`sd_src:{tenantId}/{chunkId}` record keeps that chunk's own labels and date.

```csharp
// from tests/SmartDocs.UnitTests/Retrieval/GraphHardeningTests.cs
await pipeline.IngestAsync([Chunk("acme-msa", "Acme contract worth 9.9M", confidentiality: "Restricted")]);
await pipeline.IngestAsync([Chunk("acme-brochure", "Acme brochure", confidentiality: "Public", office: "London")]);
// ...
var summary = await lazy.SummarizeAsync("Tell me about Acme");
Assert.Equal("Restricted", summary.Chunk.Metadata.ConfidentialityLevel);
Assert.Equal(GraphProvenance.MixedScope, summary.Chunk.Metadata.Office);
Assert.False(new SecurityContext("Internal").ToFilter().Matches(summary.Chunk.Metadata));
```

The tenant rule is pinned in `GraphUnificationTests.cs`: Acme ingested for `tenant-a`, an HR
policy for `tenant-b`, and `RetrieveAsync("Tell me about Acme", 5)` inside a `tenant-b`
`RetrievalContext` returns no hits. The endpoint rewrite (`DocumentToGraphPipeline.Resolve`) tries
the chunk-local id, then the run's alias table, then `GraphProvenance.EntityId(tenant, id)`.
