# Named compositions

`SmartDocs.Api` runs as exactly one of three named compositions. The name
fixes which environments, vector backends, LLM providers, registries,
generation pointers and entitlement sources the host may use. At startup the
API checks the configuration against that profile and **refuses to start**,
listing every failed check at once, rather than running with a half-right
setup. The book teaches this in Chapter 29; Chapter 1 says what each profile
runs and Chapter 2 uses the offline one. The decisions are in
[ADR-0020](decisions/0020-second-edition-contracts.md) and
[ADR-0021](decisions/0021-index-generations-pinning-and-pointers.md).

The code is `src/SmartDocs.Api/Composition/NamedCompositions.cs`:
`SmartDocsComposition`, `CompositionProfile`, `CompositionProfiles`,
`CompositionValidator`, `CompositionReport`, `CompositionCheck`,
`CompositionValidationException` and `NamedCompositionExtensions`.
`Program.cs` calls `builder.AddSmartDocsComposition()` and
`app.MapCompositionReport()`.

## Choosing one

`SmartDocs:Composition` (environment variable `SmartDocs__Composition`) names
the composition. It is **required outside Development**. In Development it
defaults to `OfflineDemo`. An unknown name, or a missing one outside
Development, stops the host with a message that names the setting.

## The three profiles

| | OfflineDemo | LocalReference | AzureReference |
|---|---|---|---|
| Runs in | Development only | Development, Staging | any environment |
| Vector backend (`SmartDocs:Retrieval:Backend`) | `in-memory-demo` (seeded demo corpus) | `qdrant` | `azure-search` or `qdrant` |
| LLM provider (`SmartDocs:Llm:Provider`) | `Offline` (`OfflineExtractiveChatClient` + `HashingEmbeddingGenerator`, no key, no network) | `Ollama` | `AzureOpenAI` |
| Document and generation registries | in memory (`Volatile`), reseeded on every start | durable file journals, read lock-free | durable file journals on the shared `/home` mount, read lock-free |
| Generation pointer (`SmartDocs:Generations:Pointer`) | `in-memory` | `file` (default), `qdrant-alias`, `postgres-row` | `azure-search-alias` or `qdrant-alias` (default follows the backend), `postgres-row` |
| Entitlement source (`SmartDocs:Authorization:EntitlementSource`) | `in-memory` (seeded demo subject) | `file` (revocable `entitlements.json`) | `claims` (from the token) |
| Authentication | none: every request is tenant `contoso-demo`, subject `demo-user` | JWT bearer: an authority, or a symmetric `SigningKey` (LocalReference only, at least 32 bytes) | JWT bearer against `SmartDocs:Authentication:Authority` (Entra ID) |
| Distributed cache | in process | in process (Redis optional) | Redis required (`SmartDocs:Cache:Redis:Host`) |
| Ownership index (`TenantGuard` over the registry) | checked when present, not required | required | required |

Outside OfflineDemo, `/api/ask` and `/api/ask/stream` require an
authenticated caller. Every request runs inside a `RetrievalContext` that
`RetrievalScopeMiddleware` begins; see [authorization.md](authorization.md).

**SSE wire format (second edition).** `/api/ask/stream` sends `sources`,
`token`*, `citations` and `done`, with `error` in place of the last two
when the stream fails. Two payloads changed shape for parity with
`/api/ask`: `citations` was a bare JSON array and is now an object
`{ "citations": [...], "requestId": "...", "indexGeneration": "..." }`, and
`done` was empty and is now `{ "requestId", "indexGeneration", "queryId",
"strategy" }`. A client written against the first edition must read
`citations.citations` instead of the array. Nothing in this repository
parses the old shapes: `tools/SmartDocs.SmokeTest` checks only the event
names (`sources`, `done`) and the token data, `tools/SmartDocs.LoadTest` does
not read the payloads, and no sample calls the stream.

## Revocation SLA

How long a revoked grant can still be served, per composition. The
disclosure guard caches each subject's entitlements for
`SmartDocs:Authorization:EntitlementCacheTtl` (a `TimeSpan`, default
`00:00:30`, design Q13); a value of `00:00:00` turns the cache off.

| Composition | Entitlement source | Revocation SLA | What `/health/composition` prints (default TTL) |
|---|---|---|---|
| OfflineDemo | `InMemoryEntitlementSource` | the entitlement cache TTL | `<= 30 s (entitlement cache TTL)` |
| LocalReference | `FileEntitlementSource`: editing the file is the revocation | file reload (at most `FileEntitlementSource.DefaultReloadInterval`, 2 s) + the entitlement cache TTL | `<= 2 s file reload + 30 s entitlement cache TTL` |
| AzureReference | `ClaimsEntitlementSource`: entitlements come from the token | the token lifetime + the entitlement cache TTL: there is no server-side revocation | `token lifetime + 30 s entitlement cache TTL (claims entitlement source: no server-side revocation)` |

Within the SLA a revoked grant is still served; after it, the grant is
denied at every boundary, even for a request that holds the old context. The
tests check both sides (`tests/SmartDocs.UnitTests/Authorization/RevocationSlaTests.cs`).

For AzureReference the TTL adds to the token lifetime because the guard
caches entitlements by tenant and subject, not by token: when a subject's
new token carries fewer claims, the cached entitlements of the old token are
still served until they expire. A server-side source (an Entra group lookup
with a cache) is the exercise Chapter 13 gives; it would replace the token
lifetime with its own refresh interval, still plus the TTL.

## Startup checks

`CompositionValidator.Validate` runs every configuration check, then
`MapCompositionReport` adds the service checks once the container is built.
The names are what `/health/composition` and the startup exception print:

| Check | What it verifies |
|---|---|
| `environment` | The host environment is one the profile allows (OfflineDemo is refused in Production). |
| `backend`, `backend-settings` | The vector backend is allowed and every setting it needs is present (for example `SmartDocs:Retrieval:Qdrant:Host`). |
| `llm-provider` | The LLM provider is allowed. |
| `document-registry`, `generation-registry` | `SmartDocs:Registry:Directory` and `SmartDocs:Generations:Directory` are set when the profile needs a durable registry. |
| `generation-pointer` | The pointer kind is allowed and matches the backend (a Qdrant alias needs `qdrant`, an Azure alias needs `azure-search`, `postgres-row` needs `SmartDocs:Generations:Postgres:ConnectionString`). |
| `entitlement-source` | The source is allowed; the `file` source needs an existing `SmartDocs:Authorization:EntitlementsFile`. |
| `entitlement-cache-ttl` | The TTL is a non-negative `TimeSpan`. |
| `authentication` | Audience set; an authority, or (LocalReference only) a signing key of at least 32 bytes together with an issuer. |
| `distributed-cache` | Redis is configured when the profile scales out. |
| `ownership-index` | The disclosure guard can check every row's owner in the document registry. |
| `vector-store` (service) | The registered reader `IVectorStore` is still the `AuthorizedVectorStore` over the pinned generation. |
| `retriever` (service, one per retriever) | Every `IRetriever` was built over the authorized store or wrapped in an `AuthorizingRetriever`. |
| `reranker` (service, one per `RerankingMiddleware` in a chain) | A hosted reranker (`cohere`, `llm`: an `IExternalReranker`) sits behind an `AuthorizingReranker`, so its candidates cross the `ExternalReranker` boundary first. `AddSmartDocsReranking` itself refuses a hosted reranker when no `IDisclosureGuard` is registered. |

The service check walks each registration's decorator chain. The decorators
the composition builds (`RerankingMiddleware`, `RetrievalCache`, both
`IDecoratingRetriever`) are followed through `Inner` to the retriever that
queries an index, which must be a `DenseRetriever` or an
`AuthorizingRetriever`. A reranker or cache around an unwrapped hybrid or
graph retriever therefore fails startup, and the detail prints the chain
(`RerankingMiddleware -> OwnIndexRetriever`). Register such retrievers with
`AddSmartDocsAuthorizingRetriever`.

## Running each one

### OfflineDemo

No key, no network, no service:

```bash
dotnet run --project src/SmartDocs.Api
curl http://localhost:5232/health/composition
```

`dotnet run` uses the launch profile (Development, port 5232) and the
project folder as the content root, whose `appsettings.json` already says
`SmartDocs:Llm:Provider = Offline`. Started from another directory (for
example `dotnet src/SmartDocs.Api/bin/Release/net10.0/SmartDocs.Api.dll` from
the repository root), it finds no `appsettings.json`, falls back to the
`Ollama` default, and refuses to start:

```
SmartDocs.Api.Composition.CompositionValidationException: The OfflineDemo composition cannot start:
  - llm-provider: SmartDocs:Llm:Provider = 'Ollama' is not allowed by OfflineDemo; expected 'Offline'.
```

The report of a correct start lists fourteen checks, all passed, ending with
`vector-store` ("The reader store is the AuthorizedVectorStore over the
pinned generation.") and `retriever` ("DenseRetriever (dense)."), and
`"revocationSla": "<= 30 s (entitlement cache TTL)"`.

### LocalReference

Ollama, a local Qdrant (see [local-setup.md](local-setup.md)), a JWT and the
durable state the reindex job writes. A minimal set of settings:

```bash
export SmartDocs__Composition=LocalReference
export SmartDocs__Llm__Provider=Ollama
export SmartDocs__Retrieval__Backend=qdrant
export SmartDocs__Retrieval__Qdrant__Host=localhost
export SmartDocs__Retrieval__Qdrant__Collection=smartdocs
export SmartDocs__Registry__Directory=./.smartdocs-reindex/documents
export SmartDocs__Generations__Directory=./.smartdocs-reindex/generations
export SmartDocs__Generations__Pointer=qdrant-alias
export SmartDocs__Authorization__EntitlementsFile=./entitlements.json
export SmartDocs__Authentication__Audience=smartdocs-local
export SmartDocs__Authentication__SigningKey=<at least 32 bytes, from user-secrets>
export SmartDocs__Authentication__Issuer=smartdocs-local
```

`entitlements.json` maps tenant → subject → entitlements:

```json
{ "contoso": { "alice": { "clearance": "Internal", "groups": ["finance"], "disabled": false } } }
```

Three things must line up with the reindex job (`tools/SmartDocs.Reindex`):

- the job writes `{state}/documents`, `{state}/generations` and
  `{state}/erasures` (`--state`, default `./.smartdocs-reindex`); the API
  reads the first two;
- with `--qdrant` the job publishes by moving the Qdrant alias (`--alias`,
  default `smartdocs`), so the API needs `Pointer = qdrant-alias` and an alias
  equal to the job's (`SmartDocs:Generations:Alias`, or the Qdrant collection
  name when that is unset). The `file` pointer default is only useful for a
  pointer some other writer moves;
- tokens must carry `tid` and `sub` claims (inbound claim mapping is off).
  With a signing key, `SmartDocs:Authentication:Issuer` is required and every
  token's `iss` must equal it. The key is accepted in Staging as well as
  Development by design: LocalReference is the self-hosted rehearsal of the
  full contract, and it runs only in those two environments, so the key can
  never reach Production. The Azure staging slot runs AzureReference, which
  refuses a signing key in every environment.

### AzureReference

`deploy/modules/appService.bicep` sets `SmartDocs__Composition=AzureReference`,
the registry directories on the shared mount, the Entra authority and the
audience, and the integration test `BicepSettingsBindingTests` checks that the
API reads each setting.

**App registration.** Register the API in Entra ID and expose a scope.
Entra issues v2.0 access tokens whose `aud` is the application (client) id,
a GUID, not the App ID URI; v1.0 tokens carry the URI. The API accepts every
audience in `SmartDocs:Authentication:Audience` plus the list
`SmartDocs:Authentication:ValidAudiences` (`ValidAudiences:0`, `:1`, ...).
The Bicep writes both forms: `ValidAudiences__0` is `apiAudience` (default
`api://smartdocs-api-<env>`) and `ValidAudiences__1` is `apiClientId`.
`apiClientId` is required in practice: left empty, the API rejects every
Entra token, because v2.0 tokens fail the audience and v1.0 tokens fail the
issuer (the default `apiAuthority` is the v2.0 endpoint, whose issuer is
`https://login.microsoftonline.com/{tenant}/v2.0`, while v1.0 tokens carry
`https://sts.windows.net/{tenant}/`). `staging.bicepparam` and
`prod.bicepparam` therefore read it with
`readEnvironmentVariable('SMARTDOCS_API_CLIENT_ID')` and no default, and the
Provision step of `deploy-prod.yml` sets that variable from the repository
variable of the same name and stops when it is empty. A missing value fails
the deployment instead of shipping an API that refuses every caller. Clients
request `api://<client-id>/.default`.

**One writer.** The document and generation registries are written by one
process, the reindex job, and read lock-free by every API instance over the
App Service `/home` mount (design Q6). After each API deployment (staging
and prod), `deploy-prod.yml` publishes `tools/SmartDocs.Reindex`
self-contained for linux-x64, ships it to `/home/site/tools/reindex` and runs
one command through the Kudu command API:
`<verb> --state /home/smartdocs --azure-search <searchEndpoint> --alias
smartdocs`. The verb is the dispatch input `reindex_command` (default
`status`, which only reports; building and publishing a generation are
operator decisions, see the reindex cutover runbook). Kudu answers HTTP 200
whatever the command did, so the step reads `ExitCode` from the response and
fails the deployment when it is not 0. The Bicep sets
`SmartDocs__Generations__Alias=smartdocs`, the tool's default `--alias`
(without it the API falls back to the index name, `smartdocs-chunks`), and
gives the API `{state}/registry` and `{state}/generations`.
`BicepSettingsBindingTests` pins the deployment side: the state root, the
alias, `--azure-search` and the exit-code check.

The tool side is not in place yet. The reindex tool still writes its
document registry to `{state}/documents` and has no `--azure-search` option:
the layout change to `{state}/registry` and the Azure AI Search backend are
the reindex tool's own change. Until it lands, the API reads a registry the
tool does not write, and the deployment step fails on the tool's non-zero
exit code instead of passing silently. No test yet pins the tool's folders
against the Bicep settings.

## Known limits

- Publications made by the reindex job do not evict the API's in-process
  caches: invalidation is in process only (`CachedDependencyTracker`). The
  generation in the cache partition and reauthorization at every hit keep
  this safe; see [authorization.md](authorization.md#known-gaps).
- `FileIndexGenerationRegistryReader` creates its directory when it opens
  it, so the read-only host needs write access to the parent folder.
