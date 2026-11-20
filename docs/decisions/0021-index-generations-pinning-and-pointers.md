# 0021 — Index generations, request pinning and active-generation pointers

Date: 2026-11-19

## Status

Accepted. Part of the second-edition contracts (ADR-0020). Replaces the first
edition's single live index and its `StaticIndexGeneration("gen-0")` cache
stamp, and the six-stage shadow / dual-write migration of
`tools/SmartDocs.Reindex` as the way an index is rebuilt.

## Context

The first edition queried one physical index per backend and changed it in
place. Three things went wrong with that:

- **A rebuild was not atomic.** A re-embed (new model, new chunker, new index
  format) wrote into the index that readers were using, or into a shadow that
  was cut over by hand. A request could see half of each.
- **There was no rollback.** Once the cut-over happened, the previous index
  was gone or out of date.
- **GDPR erasure touched one index.** `VectorStoreErasureStore` held a single
  `IVectorStore`. Rows in a shadow, a prepared rebuild or a kept-for-rollback
  index were not erased, and a rollback could bring erased text back.

Readers also opened the backend by its configured name. With an alias in front
of the index, `QdrantVectorStore.EnsureCollectionExistsAsync` would create a
collection that shadows the alias, and the Azure store would try to create an
index under the alias name.

## Decision

### 1. A generation is a physical index

`IndexGeneration` (`SmartDocs.Core.Generations`) names one physical index:
a Qdrant collection, an Azure AI Search index or a pgvector table. Its id is
`g-{yyyyMMdd}-{seq:000}` and its registry physical name
(`IndexGeneration.PhysicalIndexName`) is `{alias}__{id}`. The service name is
per backend: `{alias}__{id}` for a Qdrant collection and a pgvector table, but
`{alias}-{id}` for an Azure AI Search index, because Azure index names forbid
consecutive underscores (`AzureSearchGenerationIndexProvisioner.ServiceIndexName`).
The Azure pointer reports the service name in
`ActiveGeneration.PhysicalIndexName`, so the two names of one generation differ:
**compare generations across a pointer and the registry by `GenerationId`,
never by `PhysicalIndexName`.** The spec
of a generation (`IndexGenerationSpec`) records what makes two indexes
incompatible: the `EmbeddingProfile` (model, dimensions, distance), the
chunker id, the parser identities and an `IndexFormatVersion`. A change to any
of them is a new generation, never an in-place edit.

### 2. One state machine, checked in one place

The allowed moves are:

- `Discovered → Preparing`
- `Preparing → Validating | Failed`
- `Validating → Ready | Failed`
- `Ready → Published | Retired`
- `Published → Retired`
- `Retired → Published` (rollback) `| Collected`
- `Failed → Collected`

`IndexGenerationTransitions.IsAllowed` is the only table. Every write goes
through `IIndexGenerationRegistry.TransitionAsync` with an expected revision;
a stale writer gets `GenerationConcurrencyException`, a forbidden move gets
`InvalidGenerationTransitionException`. `Failed` is an addition to the
seven-state model of the plan: a build that fails validation can never be
`Ready` (design Q5).

`IndexGenerationLifecycle` (`SmartDocs.Ingestion.Generations`) drives it:
`DiscoverAsync`, `BeginPreparingAsync` (creates the physical index through the
provisioner), `ValidateAsync` (runs every `IGenerationGate`, then `Ready` or
`Failed`), `PublishAsync`, `RollbackAsync` and `CollectAsync`. Collect refuses
the pointer's target and any generation still inside
`GenerationLifecycleOptions.RetentionPeriod` (24 h by default).

### 3. Compare-and-swap lives in the registry; pointers are reconciled

Publish is three steps: re-apply erasures past the generation's watermark
(section 5), move the registry (`Ready → Published`, the previous `Published →
Retired`) with a revision check, then move the pointer with
`IActiveGenerationPointer.TryCompareAndSwapAsync`. If the pointer swap loses,
the registry move is compensated and `PublishConflictException` is thrown.

Each backend's pointer is as strong as the backend allows, and the book says
which is which:

| Pointer (`Kind`) | Where | Swap semantics |
|---|---|---|
| `InMemoryActiveGenerationPointer` (`in-memory`) | Core | Interlocked CAS. Samples and OfflineDemo. |
| `FileActiveGenerationPointer` (`file`) | Ingestion | `pointer.json` with a counter revision, swapped under the directory's writer lock. LocalReference default. |
| `QdrantAliasGenerationPointer` (`qdrant-alias`) | Retrieval | **No CAS on aliases in Qdrant.** It re-reads the alias, refuses on a mismatch, then sends one `UpdateAliasesAsync([delete, create])`, which is atomic and idempotent. A concurrent writer between the read and the update is excluded only by the registry revision check. |
| `AzureSearchAliasGenerationPointer` (`azure-search-alias`) | Retrieval | True CAS: it re-reads the alias, refuses at once when the ETag is not the expected revision, then sends that alias object back with `CreateOrUpdateAliasAsync(alias, onlyIfUnchanged: true)`, so the `If-Match` header is the expected ETag (412 or 404 → `false`); an unset alias uses `CreateAliasAsync` (409 → `false`). |
| `PostgresGenerationPointer` (`postgres-row`) | Retrieval | True CAS: `UPDATE … WHERE name = @n AND revision = @expected` on `smartdocs_active_generation`; an unset pointer uses `INSERT … ON CONFLICT DO NOTHING`. |

`CachingActiveGenerationPointer` caches reads for at most
`CachingActiveGenerationPointer.DefaultTtl` (1 s). A swap always passes
through and refreshes the cache. A stale read pins a request to the previous
generation for up to that second, which is safe because the previous
generation stays queryable through the retention period.

### 4. A request is pinned once; readers never open the alias

At request start, the `IRetrievalScopeFactory` (`DemoRetrievalScopeFactory`
offline, `ClaimsRetrievalScopeFactory` behind authentication) reads the
pointer once and puts both `IndexGeneration` and `PhysicalIndexName` into the
`RetrievalContext`. `GenerationRoutingVectorStore` opens that physical index
through `IGenerationIndexProvisioner.Open` and keeps one store per generation
id. It refuses writes: a writer names its generation explicitly.

- `IGenerationIndexProvisioner.Open` never creates anything; only `CreateAsync`
  does.
- `QdrantVectorStore` and `AzureAiSearchVectorStore` check, before creating,
  whether the name is an alias, and throw instead of shadowing it.
- There is no read-time generation filter and no retry. Rows still carry an
  `index_generation` stamp, for evidence and audit only; the Qdrant
  provisioner creates payload indexes for `tenant_id` and `access_group`, and
  none for `index_generation`.
- The generation is part of every cache partition
  (`RetrievalContext.PartitionKey`), so a publish makes every cached entry
  of the previous generation unreachable.

A request already pinned to g1 finishes on g1 after the pointer moves to g2;
the next request reads g2 (`GenerationPinningTests`).

### 5. GDPR erasure is a registry operation

`IErasureTombstoneLog` (Core; `InMemoryErasureTombstoneLog`, and
`FileErasureTombstoneLog` in Ingestion) records one `ErasureTombstone` per
erased document, with a sequence number. Each generation carries an
`ErasureWatermark`: the last sequence applied to it.

- `IndexGenerationLifecycle.PublishAsync` and `RollbackAsync` re-apply every
  tombstone past the target's watermark **before** the pointer moves. A
  generation built while an erasure ran cannot publish the erased rows, and a
  rollback cannot resurrect them.
- `GenerationAwareErasureStore` (`SmartDocs.Operations.Compliance`) writes
  the tombstones first, then, for every generation that is not `Collected`,
  deletes the subject's rows of every revision through the provisioner, and
  tombstones the documents in the document registry. The receipt lists the
  rows erased per generation (`GenerationErasureCount`).

### 6. One writer

The document registry, the generation registry and the erasure log are
written by one process: the reindex job (`tools/SmartDocs.Reindex`, a thin
CLI over `SmartDocs.Operations.Generations.ReindexCommands`: `ReindexOptions`,
`ReindexBuildResult` and `ReindexStatus` beside it, `ReindexCli` for the command
line, `ReindexSources.FromDirectory` for `build --source`, and
`RetrievalEvaluationGate` / `RetrievalGateOptions` as the Ch25 release gate over
the Ch23 retrieval metrics; a build is a generation backfill
(`GenerationBackfillOptions`, `BackfillDocument`, `GenerationBackfillReport` in
`SmartDocs.Operations`). It takes the
single-writer lock of each journal under `--state`:
`{state}/documents`, `{state}/generations` and `{state}/erasures`. The API
and the MCP hosts read the first two lock-free (`FileDocumentRegistryReader`,
`FileIndexGenerationRegistryReader`), so `SmartDocs:Registry:Directory` must
name `{state}/documents` and `SmartDocs:Generations:Directory` must name
`{state}/generations`. On Azure the writer and the readers share the App
Service `/home` mount. A Cosmos DB or Table storage registry for more than
one writer is left as an exercise (design Q6).

## Known gaps, recorded here so the book can state them

- **The watermark is not advanced by erasure.** `IIndexGenerationRegistry`
  moves `ErasureWatermark` only with a state transition, and no transition
  keeps the state. A later publish or rollback of an erased generation
  therefore re-applies the same tombstones. That is safe (a delete of a gone
  row is a no-op, and a document re-created under an erased id is erased
  again), but it is repeated work until a watermark-advance operation exists
  in the registry.
- **A `Failed` generation without a physical index** is visited by erasure
  until it is collected. Collect failed generations promptly.
- **Unstamped legacy rows.** Erasure deletes unstamped rows of the named
  document across tenants, because an unstamped row has no tenant. Stamp
  every row (build a first generation with the reindex tool) before enabling
  multi-tenant erasure. There is no in-place migration (design Q2).
- **`GenerationAwareErasureStore` verification** probes by document id. It
  should also page while the hit count equals the page size, or filter by
  tenant, to rule out a false "verified" on a large index.
- **`FileIndexGenerationRegistryReader`** creates its directory when it
  opens it, which is a side effect on a host that should only read.
- **The writer is not deployed, and its layout differs from the Bicep
  settings.** Nothing in `deploy/` runs the reindex job. The Bicep app
  settings point the API at `/home/smartdocs/registry` and
  `/home/smartdocs/generations`, while the job writes `{state}/documents`
  and `{state}/generations`: run it with `--state /home/smartdocs` and set
  the registry directory to `/home/smartdocs/documents`, or change one side.
  `docs/runbooks/reindex-cutover.md` describes the generation commands
  (`discover`, `build`, `validate`, `publish`, `rollback`, `retire`, `collect`,
  `status`) and repeats this gap under its Known gaps.
- **The reindex job writes Qdrant only.** With `--qdrant` the pointer is the
  Qdrant alias and each generation a collection; without it only `discover`,
  `retire` and `status` run. There is no Azure AI Search writer yet, so an
  AzureReference deployment on `azure-search` has no generation to read until
  one is built by other means. For the same reason a LocalReference host that
  reads generations built by the job must use `SmartDocs:Generations:Pointer
  = qdrant-alias`, not the `file` default: the job never moves a file pointer
  for a generation it built.
- **pgvector has a pointer and no provisioner.** `PostgresHybridRetriever`
  reads the pinned `PhysicalIndexName` as its table name; creating and
  dropping one table per generation is an exercise (design Q12).

## Consequences

- A model migration is "build a new generation, validate it, publish it",
  and rolling back is a pointer move inside the retention period.
- Every host composes a pointer, even offline: samples and OfflineDemo seed
  an `InMemoryActiveGenerationPointer` with one generation whose physical
  name is the existing store name.
- Readers need no lock and no alias logic; writers need the generation id.
- Chapters: Ch5 introduces the lifecycle, Ch25 teaches publish, rollback,
  collect and erasure re-apply, Ch8 the index format version, Ch24 the
  generation in cache keys, Ch27 erasure as a registry operation, Ch29 the
  pointer each composition runs.
