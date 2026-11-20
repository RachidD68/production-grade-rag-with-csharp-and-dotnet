# Authorization: trust crossings and the disclosure guard

This page is the map of where SmartDocs decides what a caller may see. The
book teaches it in Chapter 13; the decisions are in
[ADR-0020](decisions/0020-second-edition-contracts.md). How each named
composition supplies entitlements, and how fast a revocation takes effect, is
in [compositions.md](compositions.md).

## The rule in one paragraph

Every request runs inside a `RetrievalContext` (`SmartDocs.Core.Authorization`):
tenant, subject, clearance and scope (`SecurityContext`), groups, the digest of
those entitlements (`AclPolicyVersion`), the pinned index generation and its
physical index, and a request id. An `IRetrievalScopeFactory` begins it once
per request, and an `AsyncLocal` accessor (`AmbientRetrievalContextAccessor`)
carries it to every component, singletons included, without changing
`IRetriever.RetrieveAsync`. Evidence is disclosed only after **one**
`IDisclosureGuard` has passed it, and the guard runs **at trust crossings
only**: where evidence leaves a component that SmartDocs does not control, or
comes back from somewhere it was stored. A component that needs a context and
has none throws `RetrievalContextRequiredException` (or, for an agent tool,
returns a refusal string). There is no anonymous fallback.

## Where the context comes from

| Factory | Used by | Principal |
|---|---|---|
| `DemoRetrievalScopeFactory` (Core) | OfflineDemo, samples, the stdio MCP server | A fixed demo subject (tenant `contoso-demo`, subject `demo-user` in the API) |
| `ClaimsRetrievalScopeFactory` (Security) | LocalReference, AzureReference, the HTTP MCP server | The authenticated `ClaimsPrincipal`: `tid`, then `ClaimTypes.NameIdentifier` or `sub`; entitlements from the composition's `IEntitlementSource` |

`RetrievalScopeMiddleware` (API) begins the scope for endpoints marked with
`RequireRetrievalScope()`. Outside `OfflineDemo`, an anonymous caller gets 401
from authentication (`RequireAuthorization()` on `/api/ask` and
`/api/ask/stream`). An authenticated principal the factory refuses (no tenant or
subject claim, or a subject the entitlement source does not know or has
disabled) gets 403 `No retrieval context` from the middleware. Neither reaches
retrieval.

## What the guard checks

`DisclosureGuard` (`SmartDocs.Security.Authorization`), for each page of
candidates:

1. **Current entitlements.** It reads `IEntitlementSource.GetAsync(tenant,
   subject)`, cached per (tenant, subject) for at most
   `DisclosureGuardOptions.EntitlementCacheTtl` (30 s by default). Unknown or
   disabled subjects are denied everything (`SubjectDisabled`). If the
   current digest differs from the context's `AclPolicyVersion`, the guard
   decides under the current entitlements and sets `EntitlementsChanged`.
2. **Metadata.** `DenialClassifier.Classify`: `UnknownOwnership` (no tenant
   stamp), `WrongTenant`, `ClearanceExceeded`, `ScopeMismatch`,
   `GroupNotGranted`.
3. **Ownership.** One batched `IDocumentRegistryReader.GetOwnersAsync` for the
   page, checked by `TenantGuard`. A row whose registered owner is another
   tenant is `WrongTenant` and raises a `tenant-leak-prevented` incident on
   `ISecurityAlertSink`; a row with no registered owner is `UnknownOwnership`
   when `RequireOwnershipIndex` is on.
4. **Publication.** One `GetPublishedVersionsAsync` for the page: a row whose
   `DocumentVersion` is not the published one is `UnpublishedVersion`
   (prepared and superseded rows stay hidden).
5. **Telemetry.** Every denial increments `smartdocs.authz.denied`, tagged
   `boundary` and `reason`. Chunk text is never logged.

`MetadataDisclosureGuard` (Core) runs step 2 only; it is the reference guard
for samples and tests that have no registry.

## Trust-crossing boundaries

Each row is a `DisclosureBoundary` value, with the test file that asserts it.
`Authorization/RevocationSlaTests.cs` checks the revocation SLA through the
store and the external reranker; the cache, citation, MCP and agent-tool test
files each carry their own revocation case.

| Boundary | Where the guard runs | Why it is a crossing | Test |
|---|---|---|---|
| `VectorSearch` | `AuthorizedVectorStore` (Retrieval): pre-filter `ctx.ToFilter()`, then the exit check, with an over-fetch loop (`OverFetchFactor` 2, `MaxCandidates` 200) when rows are denied. `AuthorizingRetriever` does the same exit check for hybrid, graph and self-query retrievers that query an index of their own. | The store and the hybrid backends are outside the process; their filter is a performance hint, not a control. | `Authorization/VectorSearchBoundaryTests.cs` |
| `ExternalReranker` | `AuthorizingReranker` and `RerankingMiddleware` (Reranking), for rerankers marked `IExternalReranker` (Cohere, LLM rerank) | Candidates are sent to a third party. Forbidden evidence must never reach it. | `Authorization/RerankerBoundaryTests.cs` |
| `RetrievalCache` | `RetrievalCache` hit path (Performance) | A cached result was authorized for an earlier context. | `Performance/CacheBoundaryTests.cs` |
| `ResponseCache` | `ResponseCache` and `QueryCache` hit paths (Performance) | A cached answer carries sources authorized for an earlier context. A denied source turns the hit into a miss, evicts the entry and increments `smartdocs.cache.reauth_denied`; nothing is written while `EntitlementsChanged`. | `Performance/CacheBoundaryTests.cs` |
| `Citation` | `CitationReauthorizer` (Generation): explanation panel, audit replay, conversation history | A replayed answer is shown later, possibly after a revocation. Denied citations become `CitationStatus.Withheld`; if anything was denied, the answer text is withheld too. | `Generation/CitationBoundaryTests.cs` |
| `McpTool` | `SearchTool`, `GetChunkTool`, `ChunkResource` (Mcp), through `McpBoundary` | Tool output leaves for an MCP client. `get_chunk` looks up a tenant-qualified `StorageKey`; unknown, unpublished and denied ids are indistinguishable. | `Mcp/McpBoundaryTests.cs` |
| `GraphSummary` | `GraphSearchTool` (Mcp), over the `sd_tenant` provenance that `LazyGraphRagRetriever` keeps | A graph summary is built from many chunks; it is disclosed only if its sources pass. | `Mcp/GraphSearchToolTests.cs`, `Retrieval/GraphUnificationTests.cs` |
| `AgentTool` | `RetrievalToolGuardExtensions` (Agents): MAF function middleware around the retrieval tools | The model decides when to call a tool. A call without a context returns `"retrieval unavailable: no authorized context"` and the tool body is not run; with one, the tool's search goes through `AuthorizedVectorStore`. Every call is counted on `smartdocs.authz.agent_tool`. | `Agents/AgentToolBoundaryTests.cs` |
| `ConversationMemory` | `SmartDocsChatHistoryMemory` (Agents): `ChatHistoryMemoryProvider` scoped to `(ApplicationId = tenant, UserId = subject)`; `SmartDocsMemoryProvider` recall filtered by the context | Memory written in one session is read in another. | `Agents/MemoryBoundaryTests.cs` |

### Hops that are not crossings

These reuse the list that was just authorized, so they do not call the guard
again:

- an in-process reranker (`OnnxCrossEncoderReranker`, `NoOpReranker`):
  `RerankingMiddleware` authorizes only before an `IExternalReranker`;
- citation building on a fresh answer: a fresh answer cites only the sources
  it was given;
- parent resolution (`ParentResolvingVectorStore`) and generation routing
  (`GenerationRoutingVectorStore`), which sit under `AuthorizedVectorStore`
  in the reader chain `Authorized → ParentResolving → GenerationRouting`.

## Revocation

A revoked grant is denied at every boundary **no later than the composition's
revocation SLA** after the entitlement source changes, even for a request
that still holds the old `RetrievalContext`. The SLA per composition is the
table in [compositions.md](compositions.md#revocation-sla); the
`/health/composition` endpoint prints the one a host runs with.

## Known gaps

Recorded so the book does not promise more than the code does. Each one
fails closed; ADR-0020 ("Open gaps") keeps the full list.

- **Cross-process invalidation.** Publishing a document version evicts the
  cached answers that cited the old one through `CacheInvalidator` and
  `CachedDependencyTracker`, but only in the process that published. In
  LocalReference and AzureReference the reindex job publishes in its own
  process, so the API's in-process caches are not evicted. They stay safe
  because the generation is in every cache partition key and every hit is
  reauthorized under the caller's current entitlements.
- **`QueryCache` is process-local, and no host composes it.** The API caches
  through `ResponseCache`; a `QueryCache` in another instance is not evicted
  by a publication observed here.
- **The citation auditor looks chunks up by id.** `IChunkLookup` does not
  know `StorageKey`, so another tenant's row under a cited id is traced as
  gone: the row is reported gone and nothing is disclosed. The
  tenant-mismatch disclosure itself is closed.
- **AzureReference revocation is the token lifetime plus the entitlement
  cache TTL.** The claims source has no server-side revocation, and the guard
  caches entitlements by subject, so a new token with fewer claims takes
  effect once the cached entitlements expire (30 s by default). An Entra
  group lookup with a cache is the exercise Chapter 13 gives.

Closed, checked against the code: SSE `citations` and `done` events carry
`RequestId` and `IndexGeneration`; `CompositionStartupCheck` follows
`IDecoratingRetriever.Inner` through `RerankingMiddleware` and
`RetrievalCache`; `CitationReauthorizer` keys on the full `StorageKey`
(tenant, chunk, version), so a citation from another tenant is withheld;
audit replay conceals the document id and section path of a source the
reviewer may not see; `IngestEventConsumer` passes the tenant with the
document id.
