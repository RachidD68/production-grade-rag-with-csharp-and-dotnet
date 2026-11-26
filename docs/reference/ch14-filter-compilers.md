# Metadata filters: row stamps, compiler behavior, operators and conformance status

Companion reference for the book chapter *Metadata Filters and Query Construction*. The chapter
keeps the decision (a security scope from the request, a relaxable scope from the question, one
`And` between them), the failure modes (post-filtering a small tenant to zero, a model that names
another tenant, a compiler that silently drops a clause) and the code-reading path
(`MetadataFilter`, `RetrievalContext.ToFilter`, `SelfQueryRetriever`). This page keeps the
member-level detail it points to.

## Row stamps on `DocumentMetadata`

`src/SmartDocs.Core/Documents/DocumentMetadata.cs` carries four optional, init-only stamps. Every
existing constructor call still compiles, and an unstamped row behaves as in the first edition.

| Stamp | Meaning | Blank value | Filtered on? |
|---|---|---|---|
| `TenantId` | The owning tenant. `null` means unknown ownership and is denied under a `RetrievalContext`. | Stored as `null` (a store can hand back an empty `tenant_id` for an unset field), so it fails closed. | Yes, always, by `RetrievalContext.ToFilter`. |
| `AccessGroup` | The single ACL grant a caller needs. `null` means every member of the tenant within their clearance. | Kept as given on purpose: turning a blank group into `null` would make the row tenant-public, so a blank group is one nobody holds. | Yes. |
| `DocumentVersion` | The indexed revision. | Stored as `null`, which reads as an unpublished version. | Checked by the disclosure guard against the registry. |
| `IndexGeneration` | Which index build wrote the row. An audit stamp. | Kept as given. | Never. A request is pinned to one generation's physical index, so the Qdrant provisioner and the Azure index leave it out of the filterable fields. |

The stamps live on the metadata rather than on the chunk because only `DocumentMetadata` members
can be pre-filtered by the compilers.

## Payload keys

`QdrantFilterCompiler` maps each property to its payload key. The stamp keys are spelled out
rather than left to the snake_case fallback, because the authorization pre-filter depends on them
matching the keys the store writes; a rename has to break a test, not a tenant boundary.

| Property | Key |
|---|---|
| `Department`, `Office`, `Silo`, `Author`, `Title` | `department`, `office`, `silo`, `author`, `title` |
| `ConfidentialityLevel` | `confidentiality` |
| `DocumentType` | `document_type` |
| `FiscalYear` | `fiscal_year` |
| `Id` | `document_id` |
| `TenantId`, `AccessGroup`, `DocumentVersion`, `IndexGeneration` | `tenant_id`, `access_group`, `document_version`, `index_generation` |

## What each compiler does

| Compiler | Output | On a clause it cannot translate |
|---|---|---|
| `QdrantFilterCompiler` (`src/SmartDocs.Retrieval/Filtering/QdrantFilterCompiler.cs`) | JSON (`Compile`) or gRPC (`ToGrpcFilter`, used by the live `QdrantVectorStore`), rendered from one small intermediate representation so the expression tree is walked once. | Throws `NotSupportedException` naming the node. Nothing is searched. |
| `PostgresFilterCompiler`, internal, declared in `src/SmartDocs.Retrieval/Hybrid/PostgresHybridRetriever.cs` and used by `PostgresHybridRetriever` and `PostgresVectorStore` | A `WHERE` fragment with every value bound as a parameter; no tenant id or group name ever becomes SQL text. Inequality compiles to `IS DISTINCT FROM` rather than `<>`, because C# treats `null != "x"` as true while SQL's `<>` yields `NULL` and would drop the row. | Throws, including on an unmapped stamp column and on `Title.StartsWith`. SQL has no post-filter to fall back on, so the query is refused rather than widened. |
| `AzureSearchFilterCompiler` (`src/SmartDocs.Retrieval/Filtering/AzureSearchFilterCompiler.cs`) | OData `$filter`. `TryCompile` returns `null` when the whole filter does not compile; `CompileConjuncts` splits the top-level `AND` chain and compiles it clause by clause. | Only a clause the index cannot filter on (title is searchable but not filterable, a `StartsWith`) is left for in-process checking, and the authorization clauses stay server-side. An `OR` is never split, because dropping one side would lose rows. |

The Azure and PostgreSQL compilers read the same node family as the Qdrant one, including the
`Invoke` nodes `MetadataFilter.And` produces, which is why a composed `RetrievalContext` filter
compiles server-side on all three.

## Operators the Qdrant compiler supports

Equality, inequality (`must_not`), `int` ranges, `OrElse` (`should`), constant-array `Contains`
(`match: { any: [...] }`) and null checks (`is_empty`; `!= null` maps to `must_not`). The
in-memory matcher runs the compiled delegate, so it supports every operator.

```csharp
// a range + set-membership scope, ANDed together
var validAsOf = MetadataFilter
    .Where(m => m.FiscalYear <= 2026)
    .And(MetadataFilter.Where(m =>
        new[] { "Policy", "Runbook" }.Contains(m.DocumentType)));

var json = QdrantFilterCompiler.Compile(validAsOf);
// => must: [ { key: fiscal_year, range: { lte: 2026 } },
//           { key: document_type, match: { any: [Policy, Runbook] } } ]
```

## The conformance suite and its live status

`VectorStoreConformance` (`tests/SmartDocs.TestSupport/VectorStoreConformance.cs`) holds six
protected cases; each fixture declares one fact per case.

| Case | What it proves |
|---|---|
| `TwoVersionsOfOneChunkBothSurvive` | Two versions of one chunk get different point ids. |
| `TwoTenantsWithTheSameDocumentIdBothSurvive` | Two tenants' rows for the same document id do not overwrite each other. |
| `DeleteByStorageKeyRemovesExactlyOneRow` | `DeleteByStorageKeyAsync` names tenant and version and removes one row. |
| `DeleteByChunkIdLeavesStampedRows` | The legacy `DeleteAsync(chunkIds)` touches unstamped rows only. |
| `TenantPrefilterDrawsTopKFromTheTenant` | The store pre-filters: top-k comes from the caller's tenant even when another tenant's rows sit closer to the query. |
| `StampsRoundTrip` | All four stamps come back exactly as written. |

| Fixture | Runs | Recorded live run |
|---|---|---|
| `InMemoryVectorStoreConformanceTests` (`tests/SmartDocs.UnitTests/VectorStores/`) | Every offline build. | Not applicable. |
| `QdrantVectorStoreConformanceTests` (`tests/SmartDocs.IntegrationTests/Qdrant/`) | `RUN_QDRANT_INTEGRATION=1` and a Qdrant on `localhost:6334`. | The 2026-11-05 Qdrant record (ADR-0018, MAF 1.27.0 cohort) predates this fixture, which arrived in `911743c` (2026-11-19). That commit records 9 passed against a local Qdrant 1.19.1; the 1.28.0 cohort re-run on 2026-11-22 against Qdrant 1.19.1 passed 6/6 ([ch08-vector-store-notes.md](ch08-vector-store-notes.md)). 2026-11-25 and, latest, 2026-11-26, Qdrant 1.19.1: all six passed inside the 16/16 `Category=RealQdrant` run ([live-matrix-2026-11-26.md](../qualification/live-matrix-2026-11-26.md)). No run against a Qdrant 1.20 server. |
| `PostgresVectorStoreConformanceTests` (`tests/SmartDocs.IntegrationTests/Postgres/`) | `RUN_POSTGRES_INTEGRATION=1` plus `POSTGRES_CONNECTION_STRING`, on a database that allows `CREATE EXTENSION vector`. | 2026-11-26, PostgreSQL 18.4 with pgvector 0.8.7: all six passed inside the 11/11 PostgreSQL run ([live-matrix-2026-11-26.md](../qualification/live-matrix-2026-11-26.md)). No managed PostgreSQL. |
| `AzureAiSearchConformanceTests` (`tests/SmartDocs.IntegrationTests/AzureSearch/`) | `RUN_AZURE_SEARCH_INTEGRATION=1` plus `AZURE_SEARCH_ENDPOINT`. | None. Written and compiled, not qualified. |

`PostgresHybridRetriever` is a retriever, so it has no conformance subclass; it shares
`PostgresFilterCompiler` with `PostgresVectorStore` (the `IVectorStore` the pgvector generation
provisioner opens, covered above). The hybrid SQL is checked offline by `PostgresHybridSqlTests`
and live, behind `RUN_POSTGRES_INTEGRATION=1`, by `PostgresHybridRetrieverTests`, which passed on
2026-11-26 against PostgreSQL 18.4 with pgvector 0.8.7
([live-matrix-2026-11-26.md](../qualification/live-matrix-2026-11-26.md)). On 2026-11-25, before
pgvector was installed, they failed with `0A000: extension "vector" is not available`
([live-matrix-2026-11-25.md](../qualification/live-matrix-2026-11-25.md)).
Without its service a gated fact reports a skip, never a pass. See
[production-readiness.md](../production-readiness.md) (level 4) for the current record.

The Qdrant adapter's offline tests put the real `QdrantClient` over a scripted gRPC call invoker
(`tests/SmartDocs.UnitTests/VectorStores/QdrantFakeGrpc.cs`) and assert on the request it would
have sent, which catches a filter that never reaches the wire.

## Conjunct splitting, pinned by a test

Moved from the book chapter on 2026-11-25. Title is searchable but not filterable in the Azure
index, so a context filter with a title clause does not compile as a whole; its conjuncts do.

```csharp
// from tests/SmartDocs.UnitTests/Routing/MetadataFilterTests.cs
var ctx = AuthorizationFixtures.Context(tenant: "tenant-a", clearance: "Internal", groups: ["hr"]);
var filter = ctx.ToFilter()
    .And(MetadataFilter.Where(m => m.Title == "Vacation Policy"))
    .And(MetadataFilter.Where(m => m.Department == "HR"));

// The whole filter does not compile (title), but its conjuncts mostly do.
Assert.Null(AzureSearchFilterCompiler.TryCompile(filter));
var (odata, hasRemainder) = AzureSearchFilterCompiler.CompileConjuncts(filter);

Assert.True(hasRemainder);
Assert.Contains("tenant_id eq 'tenant-a'", odata, StringComparison.Ordinal);
// ...
Assert.DoesNotContain("title", odata, StringComparison.Ordinal);
```

## `QueryConstructor.ExtractAsync` parse fallback

```csharp
// from src/SmartDocs.Routing/Filtering/QueryConstructor.cs
var json = ExtractJsonObject(raw);
try
{
    return JsonSerializer.Deserialize<ExtractedFilter>(json, JsonOptions) ?? new ExtractedFilter();
}
catch (JsonException)
{
    return new ExtractedFilter { FreeTextQuery = question };
}
```

The row identity (`StorageKey`, `ToPointKey`, and the split between `DeleteAsync(chunkIds)` and
`DeleteByStorageKeyAsync`) is explained in the authorization chapter; see
[ch13-authorization-reference.md](ch13-authorization-reference.md).
