# Chapter 29 reference: composition types, the Azure resource list, packaging and wiring notes

Companion to *The Reproducible Production Capstone* (Chapter 29 of the second
edition). The chapter keeps the named compositions and their refused start, the
supported-storage decision, the gated pipeline, the release floor, the
limitations table and the release dossier; this page keeps the type listings,
the resource inventory and the packaging detail that moved out of it. The one
list of known gaps is [production-readiness.md](../production-readiness.md).

## The composition profile record

```csharp
// from src/SmartDocs.Api/Composition/NamedCompositions.cs
[JsonConverter(typeof(JsonStringEnumConverter<SmartDocsComposition>))]
public enum SmartDocsComposition
{
    OfflineDemo,
    LocalReference,
    AzureReference,
}

public sealed record CompositionProfile(
    SmartDocsComposition Name,
    IReadOnlySet<string> AllowedEnvironments,
    IReadOnlySet<string> AllowedBackends,
    IReadOnlySet<LlmProvider> AllowedProviders,
    RegistryDurability MinimumRegistryDurability,
    IReadOnlySet<string> AllowedPointerKinds,
    IReadOnlySet<string> AllowedEntitlementSources,
    bool RequiresAuthentication,
    bool RequiresDistributedCache,
    bool RequiresOwnershipIndex);
```

`RegistryDurability` is the vocabulary from Chapter 5: `Volatile` is fine for a
demo that reseeds itself, and nowhere else. `RequiresOwnershipIndex` makes the
disclosure guard check every disclosed row against the document registry. The
concrete profiles live in a static `CompositionProfiles.For(composition)` lookup.

## Where validation sits in startup

```csharp
// from src/SmartDocs.Api/Composition/NamedCompositions.cs
public static SmartDocsComposition AddSmartDocsComposition(this WebApplicationBuilder builder)
{
    // ...
    var profile = CompositionProfiles.For(composition);
    var report = CompositionValidator.Validate(profile, builder.Configuration, builder.Environment);
    if (!report.IsValid)
    {
        throw new CompositionValidationException(report);
    }

    CompositionRegistration.Register(builder.Services, builder.Configuration, builder.Environment, profile, report);
    return composition;
}
```

Only after validation passes does `CompositionRegistration` wire the registries,
pointer, entitlement source, guards, retrieval chain, pipeline and
authentication.

## The resources `deploy/main.bicep` provisions

- **Azure App Service (Linux), with a staging slot:** hosts `SmartDocs.Api` under
  `SmartDocs__Composition=AzureReference`, with the plan SKU as a parameter and
  `/health/ready` as the readiness probe.
- **Azure Container Apps:** the MCP server, Neo4j, and the `IngestEventConsumer`
  worker, each with its own scale rule.
- **Azure AI Search:** the default and only supported vector backend outside a
  disposable dev environment.
- **Qdrant on Container Instances (dev only):** a single node behind the
  `qdrantOnAciDevOnly` acknowledgement flag.
- **Azure Cache for Redis:** required by `AzureReference`, because a scaled-out
  host must share its caches and conversation state; Entra ID authentication, no
  access key.
- **Azure OpenAI:** the chat and embedding deployments.
- **Azure Storage (Blob):** source documents (the system of record from which
  every index can be rebuilt), the immutable `audit-archive` container, and
  backups.
- **Azure Cosmos DB:** provisioned for the audit log, the incident register and
  the consent registry. The repository ships the seams (`IIncidentStore`, the
  audit sink, the consent registry) and a `CosmosHealthCheck`, not a Cosmos-backed
  implementation of them; that is host code you add.
- **Azure Key Vault, Application Insights and App Configuration:** secrets by
  managed identity, OpenTelemetry traces and metrics, and a configuration store
  the host does not wire yet (`IFeatureGate` reads `IConfiguration`).

The network module creates the three subnets with NSGs that enforce the inbound
chain: frontend admits public HTTPS for a gateway, backend admits only the
frontend, data admits only the backend. Key Vault gets a private endpoint in
staging and prod. The template does not provision the Application Gateway or
private endpoints for the other data services.

### Role assignments

The App Service and its slot get Key Vault Secrets User, App Configuration Data
Reader and Search Index Data Reader; the ingest worker gets Search Index Data
Contributor. Azure AI Search runs with key authentication disabled, so those
roles are the only way in. The only explicit `dependsOn` in `main.bicep`
serializes two Redis access-policy assignments, because the cache accepts one
such operation at a time.

### Data residency parameters

`dataResidency` accepts `none` (the default), `eu` or `us`. Anything holding
corpus, embeddings, audit records, cached answers or configuration payloads takes
`location: dataLocation`; the VNet, Key Vault metadata, telemetry and compute
follow `location`. Because the dev Qdrant node is injected into the data subnet,
under a residency boundary the VNet must sit in the `dataPlaneLocation` region.

```bicep
// from deploy/main.bicep
param dataResidency string = 'none'

@description('Region for data-plane resources when a residency boundary is enforced. Defaults to `location`; set this to an in-boundary region (e.g. westeurope for \'eu\') when dataResidency != \'none\'.')
param dataPlaneLocation string = location
// ...
var dataLocation = dataResidency == 'none' ? location : dataPlaneLocation
```

## NuGet packaging

`publish-nuget.yml` packs every `IsPackable` project when an operator dispatches
it (`workflow_dispatch` only, from the release tag): `SmartDocs.Core` (the ports, document model, authorization contracts and
offline clients), `SmartDocs.Ingestion`, the three `IVectorStore` adapters
(`SmartDocs.Retrieval.Qdrant`, `.Postgres`, `.AzureSearch`), two `IReranker`
adapters (`SmartDocs.Reranking.Cohere`, and `SmartDocs.Reranking.Onnx`, isolated
so its native runtime stays off lean consumers), `SmartDocs.Mcp`,
`SmartDocs.Evaluation` and `SmartDocs.Security`, plus four support packages the
leaves depend on (`SmartDocs.Generation`, `SmartDocs.Reranking`,
`SmartDocs.Retrieval`, `SmartDocs.Routing`): 14 in all. A team that wants only the
ports and the Cohere reranker takes `SmartDocs.Core` and
`SmartDocs.Reranking.Cohere`.

The packages are not on nuget.org: the workflow pushes only when it is dispatched
with `NUGET_API_KEY` configured (without it the scan, pack and SBOM run and the
push is skipped with a notice), and that has not happened. One step is a
hard gate and two are not:

```yaml
# from .github/workflows/publish-nuget.yml
      - name: Vulnerability scan (fail on any vulnerable package)
        run: |
          # ...
          report="$(dotnet list RAG-in-DotNet.slnx package --vulnerable --include-transitive)"
          if echo "$report" | grep -q "has the following vulnerable"; then
            echo "::error::Vulnerable NuGet package(s) detected — blocking the release. See the report above."
            exit 1
          fi
# ...
      - name: Generate SBOM (CycloneDX)
        continue-on-error: true
# ...
      - name: Sign packages (optional)
        if: env.NUGET_SIGN_CERT_BASE64 != ''
```

The scan parses the output itself because `dotnet list package --vulnerable`
exits 0 even when it finds advisories. The SBOM step is `continue-on-error`, and
signing runs only when a certificate secret exists: reasonable defaults for a
repository forks must be able to run. For a release you support, make both
blocking.

## Conversation state

`IConversationStateStore` (`src/SmartDocs.Core/Conversations/IConversationStateStore.cs`)
stores an already-serialized session blob under an opaque id with a
time-to-live; the agent layer owns serialization (for a MAF agent, an
`AgentSession` serialized with `AIAgent.SerializeSessionAsync`). The
Redis-backed `DistributedConversationStateStore` over `IDistributedCache` is
picked whenever `SmartDocs:Cache:Redis:Host` is set. The agents of Chapter 22 use
MAF's own `AgentSessionStore`; use the framework's seam for a MAF agent, and this
one when the host is not.

## Listings that moved out of the chapter

Each is an excerpt of the file named in its header (`// ...` marks an elision).

### The dev-only Qdrant guard in `deploy/main.bicep`

```bicep
// from deploy/main.bicep
param hybridBackend string = 'azure-search'

param qdrantOnAciDevOnly bool = false
// ...
var qdrantAciAllowed = hybridBackend != 'qdrant' || qdrantOnAciDevOnly
  ? true
  : fail('hybridBackend = \'qdrant\' deploys modules/qdrant.bicep: Qdrant on Azure Container Instances with an Azure Files (SMB) volume, which Qdrant does not support. It is dev-only. Use hybridBackend = \'azure-search\' (environment = \'${environment}\'), or set qdrantOnAciDevOnly = true for a disposable dev environment.')
// ...
module qdrant 'modules/qdrant.bicep' = if (hybridBackend == 'qdrant' && qdrantAciAllowed) {
```

### The top of `deploy/main.bicep`

```bicep
// from deploy/main.bicep
// ...
module keyVault 'modules/keyvault.bicep' = {
  name: 'keyvault'
  params: {
    environment: environment
    location: location
    dataSubnetId: network.outputs.dataSubnetId
    enablePrivateEndpoint: keyVaultPrivateEndpoint
  }
}
// ...
module azureSearch 'modules/azureSearch.bicep' = if (hybridBackend == 'azure-search') {
// ...
module appService 'modules/appService.bicep' = {
  name: 'appService'
  params: {
    // ...
    keyVaultName: keyVault.outputs.name
    openAiEndpoint: openai.outputs.endpoint
    cosmosEndpoint: cosmos.outputs.endpoint
    redisHost: redis.outputs.host
    // ...
  }
}
```

### The smoke test's stream check

```csharp
// from tools/SmartDocs.SmokeTest/Program.cs
async Task CheckStreamAsync(HttpClient client, string q)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ask/stream")
    {
        Content = JsonContent.Create(new { question = q }),
    };
    // ...
    var parser = SseParser.Create(stream);
    await foreach (var item in parser.EnumerateAsync().ConfigureAwait(false))
    {
        switch (item.EventType)
        {
            case "sources":
                sawSources = true;
                break;
            case "token":
                totalTokenLength += item.Data?.Length ?? 0;
                break;
            case "done":
                sawDone = true;
                break;
            // ...
        }
    }

    AssertTrue(sawSources, "SSE stream contained a 'sources' event");
    AssertTrue(sawDone, "SSE stream contained a 'done' event");
    AssertTrue(totalTokenLength > 0, $"SSE 'token' frames carried data (total length = {totalTokenLength})");
}
```

### The App Service autoscale queue rule

```bicep
// from deploy/modules/appService.bicep
            metricTrigger: {
              metricName: 'HttpQueueLength'
              // ...
              operator: 'GreaterThan'
              threshold: 100
            }
            // ...
```

## Details that moved out of the chapter (2026-11-25)

### Startup and composition details

- Only Development falls back to `OfflineDemo` when `SmartDocs:Composition` is
  unset. In `Program.cs` the composition is added before the app is built, and
  authentication, authorization and the `RetrievalScopeMiddleware` run in that
  order before any endpoint; outside `OfflineDemo` both ask endpoints require
  authorization.
- The `CompositionReport` carries the check list plus the revocation SLA;
  `IsValid` is true only when every check passed.

### Storage history

The first edition put Qdrant on Azure Container Instances with an Azure Files
share. It deployed and served, but Qdrant requires block-level storage with a
POSIX-compatible filesystem and does not support network filesystems, so the
second edition made managed Azure AI Search the default and fenced the ACI module
behind the `fail()` guard above. The dev parameter file sets both flags, with a
comment saying the index is disposable; staging and prod set
`hybridBackend = 'azure-search'`. The first edition also claimed a gitleaks
pre-commit hook and CI step that the repository never had.

### The resilience profile the API registers

```csharp
// from src/SmartDocs.Api/Program.cs
builder.Services.AddResilientLlmHttpClient("llm");
builder.Services.AddResilientLlmHttpClient("embeddings");
```

`src/SmartDocs.Performance/ResilienceWiring.cs` configures
`AddStandardResilienceHandler` with four retries (exponential backoff, jitter,
`ShouldRetryAfterHeader = true` so Retry-After wins), a 30-second attempt
timeout, a 100-second total budget, and a breaker that opens when at least half
of at least ten sampled attempts in a 60-second window fail. The default
`MinimumThroughput` of 100 is sized for chatty services; at RAG call volumes the
breaker would almost never open. Registering the named client also registers a
marker that `AddSmartDocsCore` reads to route the chat and embedding clients
through those handlers and disable the SDK's own retries. Chapter 24 is the
canonical treatment.

### The reindex tool's offline runbook

With no arguments, `dotnet run --project tools/SmartDocs.Reindex` runs every verb
once, offline:

```
$ smartdocs-reindex discover --model bag-of-words-256 --dimensions 256 --reason first build
discovered g-20261119-001 (smartdocs__g-20261119-001) bag-of-words-256/256 cosine, chunker recursive-800
...
$ smartdocs-reindex validate g-20261119-001
validated g-20261119-001: Ready (docs=6 chunks=6 recall@3=1.000)
...
rolled back to g-20261119-001: pointer -> smartdocs__g-20261119-001 (rolled back; erasures re-applied: 1 document(s); after erasure: 5 document(s), 5 chunk(s))
...
=== runbook complete: exit 0 ===
```

Between the two publications a document was erased, and the rollback re-applied
the erasure before the pointer moved back. `validate` runs
`RetrievalEvaluationGate`, which fails closed when the query embedder is not the
generation's model, no gold query is scored, or the baseline used a different K.

### Budget enforcement

```csharp
// from src/SmartDocs.Operations/Budgeting/BudgetEnforcement.cs
public sealed record BudgetPolicy(
    double SpendQuotaUsd,
    int MaxRequests,
    TimeSpan RateWindow,
    TimeSpan BreakerCooldown)
// ...
```

A refusal throws `BudgetExceededException(tenant, reason)`, which the API maps to
a 429; pricing reuses `CostMeter` and `TokenPricing`.

### The eval gate's exit codes and the real-model runs

The regression gate exits 2 on a missing or malformed baseline, a case present in
only one run, or a judge error, and 1 on a regression. With the release floor the
stricter exit code wins. The dated real-model runs (2026-11-22), with model
digests, commands and the per-run table, are in
`docs/qualification/real-model-eval.md`; Chapter 23 explains how the floor of
`--min-pass-rate 0.75 --min-correctness 0.70` was chosen from them.

### Smoke test and health checks

The smoke test asserts the exact frame names (`sources`, `token`, `citations`,
`done`, in that order): too strict on names the server never sends and every
deploy fails; too loose and a broken one goes green. The health-check set is
framework-only, with no community packages; `/health/live` maps to the live tag
and `/health/ready` to the ready tag.
