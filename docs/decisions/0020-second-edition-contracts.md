# 0020 — Second-edition contracts: retrieval context, evidence identity, disclosure guard and named compositions

Date: 2026-11-19

## Status

Accepted. Records the code contracts of the second edition ("Lot 3"),
integrated on `edition-2` over waves 1 to 4. Index generations, request
pinning and pointers have their own record, ADR-0021. ADR-0019 records the
cohort bump at the manuscript freeze (MAF 1.28, decision D-A, accepted
2026-11-20) and supersedes ADR-0018 as the dependency baseline.

## Context

The first edition authorized by building a metadata filter from a
`SecurityContext` and trusting each store to apply it. A review of the
first-edition code found the gaps that this record closes:

- **Storage identity had no tenant.** Qdrant derived the point id from the
  chunk id and `InMemoryVectorStore` replaced rows by chunk id, so tenant B
  ingesting `doc-1#0` overwrote tenant A's `doc-1#0`. Two versions of one
  chunk could not coexist either.
- **Authorization happened after the expensive, outbound steps.** Candidates
  reached the hosted reranker before anything checked them, and a cache hit
  returned whatever an earlier caller had been allowed to see. The cache
  partition had no tenant.
- **There was no revocation story.** A removed grant took effect whenever a
  cache entry expired, and the book promised more than the code did.
- **Documents had no lifecycle.** Re-ingestion wrote over the live rows, a
  replay could apply an old event after a newer one, and a citation could not
  say which version of which document it quoted.
- **Every host composed itself differently.** The API had no
  authentication scheme of its own, and nothing stopped a production host
  from starting with in-memory registries.
- **Evaluation compared numbers, not answers.** The eval-runner could not
  record per-case outcomes or compare two configurations case by case.

## Decision

The design is `Seconde-Edition/lot3/contracts-design.md` (revision 2, with
the decisions of its section 21). Its main points as built:

1. **`IRetriever.RetrieveAsync(query, topK, ct)` is unchanged.** A
   `RetrievalContext` (`SmartDocs.Core.Authorization`) travels through an
   `AsyncLocal` accessor, `AmbientRetrievalContextAccessor`, that an
   `IRetrievalScopeFactory` begins once per request. Singletons (agents, MCP
   tools) read it without capturing a scoped service. `SecurityContext` and
   `SecurityLevels` moved to Core. `RetrievalContext.SubjectId` is the OIDC
   `sub` and maps to `AuditEntry.UserId` (Q9).
2. **Rows carry stamps and a tenant-qualified key.** `DocumentMetadata` gains
   init-only `TenantId`, `AccessGroup`, `DocumentVersion` and
   `IndexGeneration`. `StorageKey(TenantId, ChunkId, Version)` is the row
   identity; the point id is derived from all three (`ToPointKey`). Stamped
   rows are deleted with the new `IVectorStore.DeleteByStorageKeyAsync`;
   `DeleteAsync(chunkIds)` keeps its meaning for unstamped rows.
3. **Evidence has an identity.** `EvidenceIdentity` pins tenant, document,
   chunk, version, content hash, offsets and generation. `Citation.Evidence`
   projects it, `CitationStatus.Withheld` marks a citation the caller may no
   longer see, and `RagResponse` carries `RequestId` and `IndexGeneration`.
4. **One document lifecycle with a durable registry.** prepare → validate →
   publish → collect, through `DocumentPublicationService` over
   `IDocumentRegistry`. The registry is a dependency-free JSON Lines journal
   (`FileDocumentRegistry`): fsync, snapshot plus atomic rename, an operation
   sequence that makes replay idempotent, and a single-writer lock taken only
   by writers. Readers (`FileDocumentRegistryReader`) are lock-free.
5. **One `IDisclosureGuard`, at trust crossings only.** `DisclosureGuard`
   re-reads entitlements within a TTL, classifies the metadata, checks
   ownership against the registry in one batched call (`TenantGuard`) and
   checks the published version. It runs at nine boundaries
   (`DisclosureBoundary`): vector search, external reranker, retrieval cache,
   response cache, citation replay, MCP tool, agent tool, graph summary and
   conversation memory. In-process hops reuse the list already authorized.
   The table is in [authorization.md](../authorization.md).
6. **Revocation has a stated SLA.** A revoked grant is denied at every
   boundary no later than the entitlement cache TTL (30 s by default, Q13)
   after the source changes. Each composition names its source:
   `InMemoryEntitlementSource`, `FileEntitlementSource` (reload ≤ 2 s plus
   the TTL) or `ClaimsEntitlementSource` (the token lifetime).
7. **Caches are partitioned by the context.** `RetrievalContextCacheScope`
   keys entries by `RetrievalContext.PartitionKey`: tenant, clearance, scope,
   policy digest, generation and groups. Subjects with identical entitlements
   share entries (Q3). Every hit is reauthorized.
8. **Three named compositions.** `OfflineDemo`, `LocalReference` and
   `AzureReference` fix what a host may run with; startup validates the
   configuration and refuses to start, naming every failed check, and
   `GET /health/composition` reports the result and the revocation SLA. The
   API gains JWT bearer authentication and `LlmProvider.Offline`. See
   [compositions.md](../compositions.md).
9. **Evaluation records runs (schema 4).** `SmartDocs.Evaluation.Runs` owns
   the run model (`EvalRunRecord`, `EvalCaseRecord`, `CaseOutcome`,
   `JsonlEvalResultRecorder`) and paired comparison (`PairedComparer`,
   `PairedGate`). It is built on the Lot 2 gate and keeps every field and
   block rule; `tools/eval-runner` is a thin CLI over it (`--record`,
   `--report`).
10. **MAF features as guarded, testable pieces.** Tool approvals as
    permissions (`ToolPermissionPolicy`), a function-middleware guard on the
    retrieval tools (`RetrievalToolGuardExtensions`), `SmartDocsTextSearch`
    over MAF's `TextSearchProvider`, `SmartDocsChatHistoryMemory` scoped by
    tenant and subject, partitioned session stores, compaction, agent
    telemetry and `ReusableResearchWorkflow`. Public types that depend on an
    `[Experimental("MAAI001")]` API carry the attribute themselves; consumers
    suppress it with one scoped pragma per file.
11. **New samples have topic names.** `MeasuredBaseline`, `ReliableIngestion`,
    `AuthorizationBoundaries` and `ContextualRetrievalDemo`. The 24 `ChNN_`
    samples are renamed in the last wave.

## Where the code differs from the design

Each item was a conscious choice during implementation or a gap left open;
the book must describe the code, not the design.

- **`ClaimsEntitlementSource`** takes a `Func<ClaimsPrincipal?>` (and
  optional `ClaimsRetrievalContextOptions`) instead of being parameterless:
  it reads the current principal per call.
- **`GenerationAwareErasureStore`** implements `IReceiptAwareErasureStore`
  (an `IErasureStore` that also takes the receipt id and returns per-generation
  counts), and it does not advance `ErasureWatermark` (ADR-0021).
- **The API cross-tenant cache gap is closed** (the partition key has the
  tenant), and the `SecurityContextBridgeScope` that bridged the old cache
  scope was removed. `AddSmartDocsRetrievalBackend` now also registers the
  generation provisioner of the backend.
- **The Claims revocation SLA string omits the entitlement cache TTL**
  (compositions.md explains why that holds only while the source is the
  token).
- **A symmetric JWT signing key is accepted by LocalReference only**;
  AzureReference must validate against an authority.
- **Agents deny by default.** `MultiAgentWorkflow` gains `RunAsync`,
  `RunAgentsAsToolsAsync` and `RunSequentialAsync` overloads that take a
  `RetrievalContext`; the overloads without one run with no context, so the
  retrieval tools refuse. The workflow also takes an optional audit callback and
  logger factory. The researcher's tool is `vector_search` with a `query`
  parameter.
- **`AgentJudge`** (Ch20 sample) sets `GenerationEvaluator.RejectUnparsableVerdicts
  = true`: an agent's verdict that does not parse counts as unsupported.
- **The graph-summary boundary** is tested in `Mcp/GraphSearchToolTests.cs`
  and `Retrieval/GraphUnificationTests.cs`, not in a separate
  `GraphTenantProvenanceTests.cs`.
- **`MeasuredBaseline`**: `PairedGate` refuses to rule on K=3 against K=5
  (exit 2), because K is part of the run identity: the sample prints the
  paired comparison and the refusal, then passes K=5 against its re-run.
  `WordOverlapJudge` and `HrCorpus` are local copies in the sample.
- **pgvector** has a CAS pointer and no provisioner (Q12).
- **Digest input order.** `RetrievalContext.PartitionKey` hashes (tenant,
  clearance, office, silo, `AclPolicyVersion`, `IndexGeneration`, sorted
  groups): the groups come last. `Entitlements.PolicyVersion` hashes
  (clearance, office, silo, disabled, sorted groups): `disabled` comes before
  the groups. The design listed the groups earlier in both. Both encodings
  are injective (the groups carry a count prefix), and reordering them would
  move every cache partition and policy version, so the code order stands;
  `Contracts/DigestOrderTests` pins it with golden digests.
- **`RequiresEnvFactAttribute`** moved to `tests/SmartDocs.TestSupport` in the
  `SmartDocs.TestSupport` namespace (the design kept the old namespace);
  IntegrationTests reach it through `global using SmartDocs.TestSupport;`.
- **Document registry.** `TombstoneAsync` also moves every `Prepared` or
  `Validated` revision to `Rejected` (reason "tombstoned"), so a revision
  still pending at a delete or an erasure can never publish. Of two
  concurrent `PublishAsync` calls from the same registry revision, the loser
  gets `PublishOutcome` with `Unchanged = true`, not a conflict.
  `FileDocumentRegistry.OpenWriterAsync` has a second overload that takes an
  `ILogger` for the torn-line recovery warning.
- **Graph provenance is tenant-qualified.** Per-source keys are
  `sd_src:{tenantId}/{chunkId}`, community ids `{tenantId}/community-{n}` for a
  tenant-scoped read, `GraphRetriever` takes an optional
  `IRetrievalContextAccessor`, and `GraphRagPipeline.IndexAsync` summarizes one
  tenant at a time. The target, which the graph follow-up completes, is a
  tenant-aware `TraverseAsync` and tenant-namespaced entity ids (today two
  tenants that extract the same id write one mixed node, which is denied for
  both).
- **Physical index names differ per backend.** Qdrant and pgvector use
  `{alias}__{id}`; Azure AI Search uses `{alias}-{id}`. Code compares
  generations by `GenerationId`, never by `PhysicalIndexName`, and the Azure
  pointer's CAS is `CreateOrUpdateAliasAsync(alias, onlyIfUnchanged: true)`
  (ADR-0021).
- **Citation replay fails closed.** When the guard denies any supplied row or
  withholds a citation (`CitationReplay.AnyDenied`), every `ClaimText` is
  blanked and the `RagResponse` overload replaces the answer with
  `CitationReauthorizer.WithheldAnswer` and sets `RagResponse.AnswerWithheld`.
  Match a citation against evidence with the public `CitationEvidence.Pins`,
  never by record equality with `Citation.Evidence` (that also compares the
  locator). The internal `AnswerStamps.GenerationOf` treats an empty generation as
  unpinned. `CitationAuditor` looks chunks up by id only (`IChunkLookup`), so
  another tenant's row under the cited id is traced as gone: a false
  `ChangedSinceAnswer` when the caller's own row still exists.
- **MCP scope is a filter.** `WithSmartDocsRetrievalScope` begins one
  `RetrievalContext` per tool call and resource read; without a context the
  call gets `McpRetrievalScopeExtensions.AccessDeniedMessage`. `get_chunk` reads
  through `ITenantChunkLookup` (tenant-qualified), and `graph_search` takes a
  `GraphSummaryGuard`. Section 5.4 of the design is read this way: a
  cross-tenant `get_chunk` returns `NotFoundOrDenied` like an unknown id, and an
  incident is raised only when the lookup returns a row stamped with another
  tenant.
- **`ContextualRetrievalDemo`.** In configured mode the report title names the
  client ("configured client: Ollama {model}") and rungs 2 to 4 record
  `PromptTemplateVersion = "contextual-chunker"`; the probe checks that
  `OLLAMA_CHAT_MODEL` is installed (`GET /api/tags`) and exits 2 otherwise.
- **`FailureLabs` is a single Exe project**: the labs and the runner in one
  assembly, the lab types internal, exposed to
  `SmartDocs.FailureLabs.Tests` with `InternalsVisibleTo`.
- **Version-pair lab (pending author approval).** The lab reproduces the
  failure only through `GetResponsesClient().AsIChatClient()` with a
  `HostedMcpServerTool`: `TypeLoadException` on
  `OpenAI.Responses.GlobalMcpToolCallApprovalPolicy` (MEAI.OpenAI 10.10.0
  beside OpenAI 2.14.0). A plain chat-completions call runs on both pin sets.
  The design described a chat-client call; the plan's pair rule (OpenAI row)
  and the Ch28 text must follow once the author approves.

## Open gaps

These are known and are not fixed by this record. Each one fails closed: the
worst case is repeated work, a refusal or a row reported as gone, never a
disclosure.

- **`QueryCache` is process-local, and no host composes it.** Its entries and
  its `CachedDependencyTracker` live in one process, so a publication observed
  in another instance does not evict them (`QueryCache`, remarks). The API
  caches through `ResponseCache` instead.
- **Cross-process cache invalidation (w4-6a).** The reindex job publishes in
  its own process, so a publication there does not evict the API's
  in-process caches. Safe because the generation is part of every cache
  partition key (a publish makes the previous generation's entries
  unreachable) and every hit is reauthorized under the caller's current
  entitlements.
- **The registry does not advance the erasure watermark (w2-10a, w3-25b).**
  `IIndexGenerationRegistry` moves `ErasureWatermark` only with a state
  transition, so a later publish or rollback of an erased generation
  re-applies the same tombstones. An erasure is only re-applied, never lost.
- **An alternative log sequence on `DocumentRevision` (w3-25c)** is still for
  the author to choose. Until then, the erasure log's sequence and the
  generation watermark are the only ordering, as ADR-0021 section 5 describes.
- **Rollback against collect (w2-13).** A rollback and a collect of the same
  retired generation are not fenced against each other. In the narrow window
  where the pointer names a generation whose index is being dropped, readers
  fail closed: `IGenerationIndexProvisioner.Open` or the first query fails,
  and nothing is served from a half-dropped index.
- **`IChunkLookup` does not know `StorageKey` (w3-8b).** `CitationAuditor`
  looks chunks up by id only, so another tenant's row under the cited id is
  traced as gone (a false `ChangedSinceAnswer` when the caller's own row
  still exists). Nothing is disclosed: the row is reported gone, and the
  tenant-mismatch disclosure itself is closed (w3-8a).
- **The erasure probe pages without a cursor.** `IVectorStore` has no cursor
  or offset, so `GenerationAwareErasureStore` probes a page at a time by
  filter. Rows of whole-document targets always make progress, because each
  pass deletes what it found. A partial-erasure document whose unlisted rows
  fill a full probe page can still hide later unlisted rows, and
  `CountRemainingAsync` probes one page per leg, so its "verified" covers what
  one page shows.
- **`IndexGenerationSpec` does not record the Qdrant hybrid layout**, and the
  reindex job (`tools/SmartDocs.Reindex`, through `ReindexBackend.Select`)
  provisions single-vector Qdrant collections. A hybrid retriever over such a
  collection fails loudly on the missing named vectors; it does not degrade
  silently to dense-only results.
- **`samples/TrustByDesign` erases agent sessions with a local
  `AgentSessionErasureStore`** (design Q7) rather than a shared keyed store.

Closed since this record was first written, checked against the code:

- SSE `citations` and `done` events carry `RequestId` and `IndexGeneration`
  (`src/SmartDocs.Api/Program.cs`, `StreamCitations` and `StreamDone`).
- `CompositionStartupCheck` follows `IDecoratingRetriever.Inner` through the
  decorators it composes (`RerankingMiddleware`, `RetrievalCache`) to the
  retriever underneath.
- `CitationReauthorizer` keys on the full `StorageKey` (tenant, chunk,
  version). A `RetrievalContext` has one tenant, so a citation stamped with
  another tenant finds no permitted row and is withheld; a subject working
  in several tenants replays each answer under that answer's tenant.
- `ComplianceDashboard` audit replay conceals the document id and the
  section path of a source the reviewer may not see, and redaction blanks
  citation titles and drops the section path of every retrieved-evidence
  locator.
- The AzureReference audience: `SmartDocs:Authentication:ValidAudiences`
  accepts the client id that v2.0 tokens carry as `aud`.
- `IngestEventConsumer` passes the tenant with the document id; the
  document-only overload is `[Obsolete]`.
- `DisclosureGuardTests` and `McpBoundaryTests` run in one non-parallel
  collection (`AuthorizationMeterGroup`), so their meter listeners no longer
  interfere.

## Threat notes

- **A forged payload can restamp tenant and version.** `TenantGuard` checks the
  `StorageKey` a hit carries (tenant, chunk id and document version, read from
  the row's payload) against the owners the document registry records. A row
  written to the vector store outside `DocumentPublicationService`, whose
  payload restamps the tenant and the version to a key the registry attributes
  to the caller's tenant, is read as the caller's own row: the guard proves
  that the key is owned, not that the row's text is the owned text. Write
  access to the store is the boundary. Content hashes on citations
  (`ContentSha256`) and provenance signatures detect the mismatch on a later
  replay or audit; they do not stop the first disclosure.

## Consequences

- The 24 `IRetriever` implementations in `src/` and `samples/` (and the test
  doubles) compile unchanged; every host must
  begin a retrieval scope, and a component that needs a context and lacks
  one fails closed.
- Legacy unstamped rows are unreadable under a `RetrievalContext`
  (`UnknownOwnership`). There is no in-place migration: OfflineDemo reseeds,
  and LocalReference and AzureReference build a first generation with the
  reindex tool (Q2).
- The book teaches at most twelve new public types per chapter; the rest are
  marked "Reference" in their XML summary.

## Verification

Run on `lot3/w5-docs-adrs` (from `edition-2` at `024c21a`), Windows 11,
.NET SDK 11.0.100 (`global.json` rolls forward; `LangVersion` 14):

- `dotnet build RAG-in-DotNet.slnx -c Release -warnaserror`: 0 warnings,
  0 errors.
- `dotnet test RAG-in-DotNet.slnx -c Release --no-build`, no services:
  **1691 passed, 22 skipped, 0 failed** (unit 1419 + 1 skipped, security 73,
  eval 87, integration 112 + 21 skipped).
- `dotnet format RAG-in-DotNet.slnx --verify-no-changes --severity warn`:
  clean.
