# Hybrid backends: row keys, tuning knobs, live-test status and the roads not taken

Companion reference for the book chapter *Hybrid Backends in Practice*. The chapter keeps the
decision (single-store hybrid behind the `IRetriever` port, and which engine), the failure modes
(a leg that ignores the tenant, an inner join that drops one-leg hits, a hybrid retriever over a
single-vector generation) and the code-reading path (`PostgresHybridRetriever`,
`QdrantHybridRetriever`, `AzureAiSearchHybridRetriever`, `AddSmartDocsHybridRetriever`). This page
keeps the detail it points to. The adapters live in `src/SmartDocs.Retrieval/Hybrid/`.

## Row keys in the PostgreSQL fusion

`chunk_id` alone is not a safe row key in a shared table: two tenants can both own `doc-1#0`, and
one tenant can hold two versions of it, so a join on the chunk id alone repeats the chunk.

- With `PostgresHybridOptions.RowKeyColumn` left `null` (the default), the fusion keys by the
  storage key. Each leg carries it as three columns (`key_chunk_id`, `key_tenant_id`,
  `key_document_version`). Both joins compare the chunk id by plain equality, which an index on
  `chunk_id` can serve, and each stamp with `IS NOT DISTINCT FROM`, so a `null` pre-tenancy stamp
  matches only another `null`.
- A table with its own unique key column, for example one holding `StorageKey.ToPointKey()`,
  names it in `RowKeyColumn`; the `key_*` columns then give way to a single `row_key`.

Other `PostgresHybridOptions` defaults: `CandidateMultiplier = 4` (each leg fetches
`topK * 4`), `RrfConstant = 60` on the retriever, and the stamp columns `tenant_id`,
`access_group`, `document_version`, `index_generation` (set one to `null` if your table lacks it).
PostgreSQL truncates identifiers past 63 bytes, so keep generation table names short enough not to
collide.

## pgvector HNSW knobs

| Knob | When | Effect |
|---|---|---|
| `m` | Build time | Graph neighbors per node. Higher means better recall and a bigger, slower-to-build index. |
| `ef_construction` | Build time | Search width while inserting. Raise it when recall plateaus. |
| `hnsw.ef_search` | Query time, per session | Candidates the query explores; moves recall and p95 latency against each other on a live system. |

pgvector 0.8.0 added iterative index scans, which address the filtered-recall cliff a tenant
predicate can cause.

## True BM25 and larger indexes in PostgreSQL

`ts_rank_cd` is cover-density ranking, not BM25: no IDF, no term-frequency saturation, no length
normalization. Extensions that provide BM25 include ParadeDB's `pg_search` (Tantivy),
VectorChord-bm25 (a `bm25vector` type with Block-WeakAnd scoring) and TigerData's
`pg_textsearch` (preview). When HNSW stops scaling, VectorChord and pgvectorscale offer a
quantized, disk-friendly index behind the same vector column; because `PostgresHybridRetriever`
issues raw SQL, that is a DDL change rather than an adapter rewrite. None of these is used or
tested by the repository.

## Learned sparse vectors

Learned sparse models (SPLADE, BM42, miniCOIL) produce sparse vectors whose term weights a
transformer learns rather than counts. Qdrant accepts them in the same sparse slot the hashed
term-frequency leg uses, so adopting one is a corpus-side change. The repository does not ship
one.

## Azure AI Search knowledge bases (agentic retrieval)

Microsoft's direction for new RAG on Azure is agentic retrieval: a knowledge base where a model
plans the query, fans out subqueries, reranks each and returns grounded results. The richer
options have arrived through preview API versions first, and the .NET client surface for them is
in preview releases of `Azure.Search.Documents`, while the repository pins the GA package. Tier
choices (Serverless versus Dedicated) constrain features such as indexers over private endpoints,
so check the service documentation for your API version and pick the tier at creation. A pilot
belongs in its own project, measured against the classic adapter on the same cases.

## Live-test status of the hybrid adapters

| Adapter | Offline tests (every build) | Live test | Recorded live run |
|---|---|---|---|
| `PostgresHybridRetriever` | `tests/SmartDocs.UnitTests/Retrieval/PostgresHybridSqlTests.cs` (SQL text and bound parameters) | `tests/SmartDocs.IntegrationTests/Postgres/PostgresHybridRetrieverTests.cs`, `RUN_POSTGRES_INTEGRATION=1` plus `POSTGRES_CONNECTION_STRING` | 2026-11-25 against a local PostgreSQL 18.4: both tests failed with `0A000: extension "vector" is not available` (no pgvector on that server). 2026-11-26, the same server with pgvector 0.8.7: both passed ([live-matrix-2026-11-26.md](../qualification/live-matrix-2026-11-26.md)). No managed PostgreSQL. |
| `QdrantHybridRetriever` | `tests/SmartDocs.UnitTests/VectorStores/QdrantHybridRetrieverContextTests.cs` (a fake gRPC server records the request) | `tests/SmartDocs.IntegrationTests/Qdrant/QdrantGenerationIntegrationTests.cs`, `RUN_QDRANT_INTEGRATION=1` | The 2026-11-05 Qdrant record (ADR-0018, MAF 1.27.0 cohort) predates the hybrid case, which arrived in `911743c` (2026-11-19) and `fd63bdd` (2026-11-20). One local run on 2026-11-22, 1.28.0 cohort, against Qdrant 1.19.1: every Qdrant-named integration test passed, 26/26 ([ch08-vector-store-notes.md](ch08-vector-store-notes.md)). On 2026-11-25, Qdrant 1.19.1: `Category=RealQdrant` 16/16, including the hybrid generation served by `QdrantHybridRetriever` and the reindex CLI building a `qdrant/hybrid/v1` generation that the hybrid retriever answers from ([live-matrix-2026-11-25.md](../qualification/live-matrix-2026-11-25.md)); 16/16 again on 2026-11-26 ([live-matrix-2026-11-26.md](../qualification/live-matrix-2026-11-26.md)). No run against a Qdrant 1.20 server. |
| `AzureAiSearchHybridRetriever` | `tests/SmartDocs.UnitTests/VectorStores/AzureAiSearchHybridContextTests.cs` | None for the hybrid adapter. `AzureAiSearchConformanceTests` covers the plain vector store behind `RUN_AZURE_SEARCH_INTEGRATION=1`. | None. |

`tests/SmartDocs.UnitTests/Routing/AuthorizedRetrievalWiringTests.cs` checks offline that every
backend registered through `AddSmartDocsHybridRetriever` is wrapped in `AuthorizingRetriever` and
receives the context accessor. See [production-readiness.md](../production-readiness.md)
(level 4) for the current record of every gate.

## Generations for hybrid backends (updated 2026-11-26)

Both former gaps are closed in code (CodeSample `edition-2` @ `bcfe0d8`); see the limitations
table of [production-readiness.md](../production-readiness.md) for what remains unqualified.

- **pgvector generations.** `PostgresGenerationIndexProvisioner`
  (`src/SmartDocs.Retrieval/Generations/PostgresGenerationIndexProvisioner.cs`) creates one
  table `{alias}__{id}` per generation through `PostgresVectorStore`, with HNSW, GIN, chunk-id and
  tenant indexes, and drops it unless a `PostgresGenerationPointer` row still names it. The
  reindex tool selects it with `--postgres <connection | env:VARIABLE>` (pointer `postgres-row`).
  Live-tested on 2026-11-26 against PostgreSQL 18.4 with pgvector 0.8.7: the reindex provisioner
  ran end to end (discover, build, validate, publish, pointer row moved)
  ([live-matrix-2026-11-26.md](../qualification/live-matrix-2026-11-26.md)). On 2026-11-25, before
  pgvector was installed, `PostgresGenerationProvisionerIntegrationTests` failed at
  `CREATE EXTENSION`.
- **Hybrid Qdrant generations.** The spec records the layout in `IndexFormatVersion`:
  `qdrant/hybrid/v1` is a named `dense` vector plus an IDF-modified `sparse` vector (what
  `QdrantHybridRetriever` queries), `qdrant/hnsw/v1` one unnamed dense vector. The reindex tool
  discovers new Qdrant generations in the hybrid format by default; `--qdrant-layout dense` keeps
  the old layout, and older dense generations still open as dense. A hybrid retriever pinned to a
  dense generation fails loudly on the missing named vectors.

## SQL Server and Azure SQL vector status (checked 2026-11-25)

- `VECTOR` and `VECTOR_DISTANCE` are generally available in SQL Server 2025.
- `CREATE VECTOR INDEX` (DiskANN) and `VECTOR_SEARCH` are generally available in Azure SQL
  Database, Azure SQL Managed Instance (always-up-to-date update policy) and SQL database in
  Microsoft Fabric since 2026-09-29 (Azure SQL blog, "DiskANN Vector Index and Vector Search Are
  Now Generally Available in Azure SQL"). In SQL Server 2025 they remain preview features behind
  the `PREVIEW_FEATURES` database-scoped configuration.

## The offline `AzureAiSearchAgent` run

Moved from the book chapter on 2026-11-25. With `EchoChatClient` and `CannedAzureSearchRetriever`
the sample prints a fixed answer:

```
> dotnet run --project samples/AzureAiSearchAgent -c Release
Question: How does Contoso's RAG pipeline use Azure AI Search?

Answer:
Contoso runs Azure AI Search behind a ChatClientAgent. Hybrid queries fan out across vector and keyword indexes; the agent calls azure_search and then composes a citation-grounded reply. [Source 1]
```

The echo client never calls the tool, so this proves the agent wiring only.

## Composition-root wiring test

```csharp
// from tests/SmartDocs.UnitTests/Routing/AuthorizedRetrievalWiringTests.cs
[Theory]
[InlineData("qdrant", typeof(QdrantHybridRetriever))]
[InlineData("postgres", typeof(PostgresHybridRetriever))]
[InlineData("azure", typeof(AzureAiSearchHybridRetriever))]
public async Task Every_native_hybrid_retriever_is_wrapped_and_receives_the_context(string backend, Type expected)
{
    // ...
    var retriever = Assert.IsType<AuthorizingRetriever>(sp.GetRequiredService<IRetriever>());
    Assert.IsType(expected, retriever.Inner);
    Assert.Same(world.Accessor, ContextAccessorOf(retriever.Inner));
    // No context: refused at the exit check before any network call.
    await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => retriever.RetrieveAsync("parental leave", 3));
}
```
