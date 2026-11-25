// Microsoft.Web/serverfarms + sites — Linux App Service hosting SmartDocs.Api: system-assigned identity, Key Vault references for secrets, /health/ready probe.

@description('Logical environment name (dev, staging, prod). Used as a name suffix.')
param environment string

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('App Service Plan SKU. P0V3 in dev, P2V3 in prod.')
param planSku string = 'P0V3'

// --- Autoscale bounds (Ch 25 §3.6, capacity breakpoints) -------------------------------
// The chapter sizes the API against three breakpoints: ~1,200 queries/day (small),
// ~12K/day (mid), ~120K/day (enterprise). Horizontal scale-out makes "scale past the
// breakpoint" executable: dev rides 1–2 instances, prod 2–10. The prod maximum of 10
// P2V3 instances is what carries the ~120K/day enterprise breakpoint with headroom; lift
// `autoscaleMaxInstances` (and/or the SKU) to go beyond it.
@description('Minimum App Service Plan instances. dev 1, prod 2 (always-warm for HA + zero-downtime slot swaps).')
@minValue(1)
param autoscaleMinInstances int = 1

@description('Maximum App Service Plan instances scale-out can reach. prod 10 P2V3 instances carries the ~120K queries/day enterprise breakpoint.')
@minValue(1)
param autoscaleMaxInstances int = 2

@description('Container image for SmartDocs.Api.')
param image string = 'ghcr.io/rachiddahir/smartdocs-api:latest'

@description('Key Vault name backing the @Microsoft.KeyVault app-setting references.')
param keyVaultName string

@description('Azure OpenAI endpoint.')
param openAiEndpoint string

@description('Cosmos DB endpoint.')
param cosmosEndpoint string

@description('Redis host (host:port). The API signs in with Entra ID (SmartDocs:Cache:Redis:Authentication).')
param redisHost string

@description('Qdrant host (private IP / gRPC host). Empty when running the managed search backend.')
param qdrantHost string = ''

@description('Azure AI Search endpoint (https://<name>.search.windows.net). Empty when running the qdrant backend.')
param searchEndpoint string = ''

@description('Neo4j bolt host.')
param neo4jHost string = ''

@description('Application Insights connection string.')
param appInsightsConnectionString string

@description('Storage blob endpoint.')
param blobEndpoint string = ''

@description('Hybrid retrieval backend: azure-search (default) | qdrant (dev-only).')
param hybridBackend string = 'azure-search'

@description('Embedding width of the vector index (SmartDocs:Retrieval:VectorSize). 1536 = text-embedding-3-small, the embedding deployment written below.')
@minValue(1)
param vectorSize int = 1536

@description('Azure AI Search index the API queries (SmartDocs:Retrieval:AzureSearch:IndexName). Read when hybridBackend = azure-search.')
param searchIndexName string = 'smartdocs-chunks'

@description('Qdrant collection the API queries (SmartDocs:Retrieval:Qdrant:Collection). Read when hybridBackend = qdrant.')
param qdrantCollection string = 'smartdocs-chunks'

@description('Azure App Configuration endpoint (SmartDocs:AppConfig:Endpoint). The API binds it and probes it as an optional readiness dependency; the App Configuration provider is not wired in this host, so feature flags still come from the configuration of the app itself.')
param appConfigEndpoint string = ''

@description('OAuth 2.0 authority that issues the access tokens of the API (SmartDocs:Authentication:Authority). Defaults to the Entra ID v2.0 endpoint of this tenant.')
param apiAuthority string = '${az.environment().authentication.loginEndpoint}${tenant().tenantId}/v2.0'

@description('App ID URI of the API registration (SmartDocs:Authentication:Audience). Entra ID v1.0 access tokens carry it as aud.')
param apiAudience string = 'api://smartdocs-api-${environment}'

@description('Application (client) id of the API registration in Entra ID. Entra ID v2.0 access tokens carry this GUID as aud, not the App ID URI. Left empty, every token is rejected: v2.0 tokens fail the audience, and v1.0 tokens fail the issuer of the default v2.0 apiAuthority.')
param apiClientId string = ''

// --- Request logs (alerts.bicep reads them) -------------------------------------------
@description('Log Analytics workspace id that receives AppServiceHTTPLogs and AppServiceConsoleLogs from the site and its staging slot. Empty = no diagnostic setting.')
param logAnalyticsWorkspaceId string = ''

// --- Scheduled reindex (a triggered WebJob on this site) --------------------------------
// The reindex tool is the single writer of the registries under /home/smartdocs, the
// App Service shared mount the API reads, so it runs where that mount is: as a scheduled
// triggered WebJob of the production site (one instance per run). deploy-prod.yml installs
// the job files (deploy/webjobs/smartdocs-reindex) with the schedule main.bicep outputs.
// The settings below are read by run.sh, not by the API: none starts with SmartDocs__.
@description('Turn the scheduled reindex WebJob on (WEBJOBS_DISABLE_SCHEDULE = 0 on the production site; the staging slot always has it off) and create its user-assigned identity.')
param enableScheduledReindex bool = false

@description('What each scheduled run does. maintain = status + collect every retired/failed generation past retention. rebuild = maintain, then discover + build + validate a new generation from reindexSourceDirectory.')
@allowed([
  'maintain'
  'rebuild'
])
param reindexMode string = 'maintain'

@description('rebuild only: publish the new generation when validate passes. false = leave it Ready for an operator to publish (reindex-cutover.md, step 4).')
param reindexAutoPublish bool = false

@description('rebuild only: folder the build reads (--source). A missing or empty folder skips the rebuild.')
param reindexSourceDirectory string = '/home/smartdocs/source'

@description('rebuild only: embedding model of the generation spec; also the Azure OpenAI deployment name the build embeds with.')
param reindexSpecModel string = 'text-embedding-3-small'

@description('rebuild only: native vector width of reindexSpecModel.')
@minValue(1)
param reindexSpecDimensions int = vectorSize

@description('rebuild only: chunker id of the generation spec (recursive-<n> or sentence-<n>).')
param reindexSpecChunker string = 'recursive-800'

@description('WEBJOBS_IDLE_TIMEOUT for the triggered job, in seconds: a run with no output and no CPU for this long is aborted. A build waits on embedding calls, so keep it generous.')
@minValue(60)
param reindexIdleTimeoutSeconds int = 7200

var tags = {
  environment: environment
  app: 'smartdocs'
}

var suffix = uniqueString(resourceGroup().id, environment)
var planName = 'plan-smartdocs-${environment}-${suffix}'
var siteName = 'app-smartdocs-${environment}-${suffix}'

// The scheduled reindex job signs in to Azure AI Search with its own user-assigned identity
// (run.sh exports AZURE_CLIENT_ID for the tool's process only), so the API's system identity
// keeps read-only search roles. Code in the same container can still request this identity's
// token: it separates the roles, it is not an isolation boundary.
resource reindexIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = if (enableScheduledReindex) {
  name: 'id-smartdocs-reindex-${environment}-${suffix}'
  location: location
  tags: tags
}

// Key Vault reference strings — the .NET config provider resolves these at runtime
// via the site's managed identity (granted Key Vault Secrets User in main.bicep).
var openAiKeyRef = '@Microsoft.KeyVault(VaultName=${keyVaultName};SecretName=openai-api-key)'
var neo4jPasswordRef = '@Microsoft.KeyVault(VaultName=${keyVaultName};SecretName=neo4j-password)'

// Shared app settings — the production site and the blue-green 'staging' slot run the
// SAME configuration so a slot swap is a true like-for-like cutover (Ch 25 §3.4).
var appSettings = [
  {
    name: 'WEBSITES_PORT'
    value: '8080'
  }
  // --- Telemetry ---
  {
    name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
    value: appInsightsConnectionString
  }
  // --- Composition (Ch 29) ---
  // The API validates every setting below against the AzureReference profile at startup and
  // refuses to start, listing every failed check. GET /health/composition reports the result.
  {
    name: 'SmartDocs__Composition'
    value: 'AzureReference'
  }
  // The durable document and generation registries the reindex job writes (one writer, Q6);
  // the API reads them lock-free over the App Service shared /home mount. Both live under the
  // job's state root (--state /home/smartdocs, deploy-prod.yml): {state}/registry and
  // {state}/generations.
  {
    name: 'WEBSITES_ENABLE_APP_SERVICE_STORAGE'
    value: 'true'
  }
  {
    name: 'SmartDocs__Registry__Directory'
    value: '/home/smartdocs/registry'
  }
  {
    name: 'SmartDocs__Generations__Directory'
    value: '/home/smartdocs/generations'
  }
  // The alias the reindex job publishes under: its --alias, whose default is 'smartdocs'.
  // Without it the API would fall back to the index or collection name ('smartdocs-chunks').
  {
    name: 'SmartDocs__Generations__Alias'
    value: 'smartdocs'
  }
  // Entra ID JWT bearer: /api/ask and /api/ask/stream need a token carrying 'tid' and 'sub'.
  {
    name: 'SmartDocs__Authentication__Authority'
    value: apiAuthority
  }
  {
    name: 'SmartDocs__Authentication__Audience'
    value: apiAudience
  }
  // Every accepted aud (SmartDocs:Authentication:ValidAudiences): the App ID URI of v1.0
  // tokens and the client id of v2.0 tokens. An empty entry is ignored.
  {
    name: 'SmartDocs__Authentication__ValidAudiences__0'
    value: apiAudience
  }
  {
    name: 'SmartDocs__Authentication__ValidAudiences__1'
    value: apiClientId
  }
  // --- Config + feature management (Azure App Configuration) ---
  // Every SmartDocs__* name below is a structured key the API binds (__ is the ':'
  // separator): tests/SmartDocs.IntegrationTests/Api/BicepSettingsBindingTests.cs parses
  // this list and fails when a name is added or renamed without the API reading it.
  // The App Configuration endpoint is bound and probed (optional) but the provider is
  // not wired yet: feature flags come from the app's own configuration.
  {
    name: 'SmartDocs__AppConfig__Endpoint'
    value: appConfigEndpoint
  }
  // --- LLM (Azure OpenAI) ---
  {
    name: 'SmartDocs__Llm__Provider'
    value: 'AzureOpenAI'
  }
  {
    name: 'SmartDocs__Llm__Endpoint'
    value: openAiEndpoint
  }
  {
    name: 'SmartDocs__Llm__ChatModel'
    value: 'gpt-5.6-terra'
  }
  {
    name: 'SmartDocs__Llm__EmbeddingModel'
    value: 'text-embedding-3-small'
  }
  {
    name: 'SmartDocs__Llm__ApiKey'
    value: openAiKeyRef
  }
  // --- Retrieval backend (switched by hybridBackend) ---
  {
    name: 'SmartDocs__Retrieval__Backend'
    value: hybridBackend
  }
  {
    name: 'SmartDocs__Retrieval__VectorSize'
    value: string(vectorSize)
  }
  {
    name: 'SmartDocs__Retrieval__Qdrant__Host'
    value: qdrantHost
  }
  {
    name: 'SmartDocs__Retrieval__Qdrant__Collection'
    value: qdrantCollection
  }
  {
    name: 'SmartDocs__Retrieval__AzureSearch__Endpoint'
    value: searchEndpoint
  }
  {
    name: 'SmartDocs__Retrieval__AzureSearch__IndexName'
    value: searchIndexName
  }
  {
    name: 'SmartDocs__Graph__Neo4j__Uri'
    value: neo4jHost
  }
  {
    name: 'SmartDocs__Graph__Neo4j__Password'
    value: neo4jPasswordRef
  }
  // --- Cache ---
  {
    name: 'SmartDocs__Cache__Redis__Host'
    value: redisHost
  }
  // redis.bicep enables Entra ID auth and hands out no access key: the API signs in with
  // the site's (or the slot's) managed identity, granted a data access policy in main.bicep.
  {
    name: 'SmartDocs__Cache__Redis__Authentication'
    value: 'EntraId'
  }
  // --- Compliance store ---
  {
    name: 'SmartDocs__Audit__Cosmos__Endpoint'
    value: cosmosEndpoint
  }
  {
    name: 'SmartDocs__Storage__BlobEndpoint'
    value: blobEndpoint
  }
]

// Production-site-only settings: the WebJob schedule switch and the knobs run.sh reads.
var reindexSiteSettings = [
  {
    name: 'WEBJOBS_DISABLE_SCHEDULE'
    value: enableScheduledReindex ? '0' : '1'
  }
  {
    name: 'WEBJOBS_IDLE_TIMEOUT'
    value: string(reindexIdleTimeoutSeconds)
  }
  {
    name: 'REINDEX_MODE'
    value: reindexMode
  }
  {
    name: 'REINDEX_AUTO_PUBLISH'
    value: reindexAutoPublish ? 'true' : 'false'
  }
  {
    name: 'REINDEX_SOURCE'
    value: reindexSourceDirectory
  }
  {
    name: 'REINDEX_SPEC_MODEL'
    value: reindexSpecModel
  }
  {
    name: 'REINDEX_SPEC_DIMENSIONS'
    value: string(reindexSpecDimensions)
  }
  {
    name: 'REINDEX_SPEC_CHUNKER'
    value: reindexSpecChunker
  }
  {
    name: 'REINDEX_IDENTITY_CLIENT_ID'
    value: enableScheduledReindex ? reindexIdentity!.properties.clientId : ''
  }
]

// The staging slot never runs the schedule: two reindex writers would contend for the lock.
var slotOnlySettings = [
  {
    name: 'WEBJOBS_DISABLE_SCHEDULE'
    value: '1'
  }
]

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: planName
  location: location
  tags: tags
  sku: {
    name: planSku
  }
  kind: 'linux'
  properties: {
    reserved: true
  }
}

// --- Autoscale (Ch 25 §3.6) -----------------------------------------------------------
// Scale the plan horizontally on sustained load. Scale OUT when CPU > 70% (compute-bound
// retrieval/generation) OR the HTTP queue backs up (requests waiting on a worker); scale
// IN when CPU falls below 30%, one instance at a time on a longer cooldown so we shed
// capacity gently. Bounds come from `autoscaleMin/MaxInstances` — prod's max of 10 is what
// makes the ~120K queries/day enterprise breakpoint reachable without a manual resize.
resource planAutoscale 'Microsoft.Insights/autoscaleSettings@2022-10-01' = {
  name: 'autoscale-${planName}'
  location: location
  tags: tags
  properties: {
    enabled: true
    targetResourceUri: plan.id
    profiles: [
      {
        name: 'cpu-and-http-queue'
        capacity: {
          minimum: string(autoscaleMinInstances)
          maximum: string(autoscaleMaxInstances)
          default: string(autoscaleMinInstances)
        }
        rules: [
          // Scale OUT: average CPU > 70% over 5 min → +1 instance (5 min cooldown).
          {
            metricTrigger: {
              metricName: 'CpuPercentage'
              metricResourceUri: plan.id
              timeGrain: 'PT1M'
              statistic: 'Average'
              timeWindow: 'PT5M'
              timeAggregation: 'Average'
              operator: 'GreaterThan'
              threshold: 70
            }
            scaleAction: {
              direction: 'Increase'
              type: 'ChangeCount'
              value: '1'
              cooldown: 'PT5M'
            }
          }
          // Scale OUT: HTTP queue length > 100 over 5 min → +1 instance (requests are
          // waiting on a free worker, which CPU alone can miss on I/O-bound waits).
          {
            metricTrigger: {
              metricName: 'HttpQueueLength'
              metricResourceUri: plan.id
              timeGrain: 'PT1M'
              statistic: 'Average'
              timeWindow: 'PT5M'
              timeAggregation: 'Average'
              operator: 'GreaterThan'
              threshold: 100
            }
            scaleAction: {
              direction: 'Increase'
              type: 'ChangeCount'
              value: '1'
              cooldown: 'PT5M'
            }
          }
          // Scale IN: average CPU < 30% over 10 min → -1 instance (10 min cooldown).
          {
            metricTrigger: {
              metricName: 'CpuPercentage'
              metricResourceUri: plan.id
              timeGrain: 'PT1M'
              statistic: 'Average'
              timeWindow: 'PT10M'
              timeAggregation: 'Average'
              operator: 'LessThan'
              threshold: 30
            }
            scaleAction: {
              direction: 'Decrease'
              type: 'ChangeCount'
              value: '1'
              cooldown: 'PT10M'
            }
          }
        ]
      }
    ]
  }
}

resource site 'Microsoft.Web/sites@2024-04-01' = {
  name: siteName
  location: location
  tags: tags
  kind: 'app,linux,container'
  identity: enableScheduledReindex
    ? {
        type: 'SystemAssigned, UserAssigned'
        userAssignedIdentities: {
          '${reindexIdentity.id}': {}
        }
      }
    : {
        type: 'SystemAssigned'
      }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOCKER|${image}'
      alwaysOn: true
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      healthCheckPath: '/health/ready'
      appSettings: concat(appSettings, reindexSiteSettings)
    }
  }
}

// --- Blue-green deployment slot (Ch 25 §3.4) -------------------------------------------
// Canary / rollback flow for the App Service API:
//   1. Deploy the new image to the 'staging' slot at 0% production traffic.
//   2. Run smoke tests + a faithfulness probe against the slot's own hostname.
//   3. Swap 'staging' <-> 'production' — the warmed slot takes 100% atomically.
//   4. Auto-rollback: if the rolling faithfulness signal drops post-swap, swap back
//      (the previous image is still warm in the now-'staging' slot). See
//      docs/runbooks/canary-rollback.md.
// The slot inherits the SAME app settings as production (shared `appSettings` var) so the
// swap is a true like-for-like cutover, and carries its own managed identity for RBAC.
resource stagingSlot 'Microsoft.Web/sites/slots@2024-04-01' = {
  parent: site
  name: 'staging'
  location: location
  tags: tags
  kind: 'app,linux,container'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOCKER|${image}'
      alwaysOn: true
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      healthCheckPath: '/health/ready'
      appSettings: concat(appSettings, slotOnlySettings)
    }
  }
}

// The schedule switch and the reindex knobs stay with the production site on a swap.
resource stickySettings 'Microsoft.Web/sites/config@2024-04-01' = {
  parent: site
  name: 'slotConfigNames'
  properties: {
    appSettingNames: [
      'WEBJOBS_DISABLE_SCHEDULE'
      'WEBJOBS_IDLE_TIMEOUT'
      'REINDEX_MODE'
      'REINDEX_AUTO_PUBLISH'
      'REINDEX_SOURCE'
      'REINDEX_SPEC_MODEL'
      'REINDEX_SPEC_DIMENSIONS'
      'REINDEX_SPEC_CHUNKER'
      'REINDEX_IDENTITY_CLIENT_ID'
    ]
  }
}

// Request and console logs of the site and the slot, to Log Analytics (alerts.bicep).
resource siteDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(logAnalyticsWorkspaceId)) {
  name: 'smartdocs-logs'
  scope: site
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logs: [
      {
        category: 'AppServiceHTTPLogs'
        enabled: true
      }
      {
        category: 'AppServiceConsoleLogs'
        enabled: true
      }
    ]
  }
}

resource slotDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(logAnalyticsWorkspaceId)) {
  name: 'smartdocs-logs'
  scope: stagingSlot
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logs: [
      {
        category: 'AppServiceHTTPLogs'
        enabled: true
      }
      {
        category: 'AppServiceConsoleLogs'
        enabled: true
      }
    ]
  }
}

output id string = site.id
output name string = site.name
output defaultHostName string = site.properties.defaultHostName
// System-assigned identity — granted Key Vault Secrets User + data-plane roles in main.
output principalId string = site.identity.principalId
// Blue-green staging slot — its own identity also needs the data-plane roles granted.
output slotName string = stagingSlot.name
output slotPrincipalId string = stagingSlot.identity.principalId
output slotId string = stagingSlot.id
// The scheduled reindex job's identity (empty when the schedule is off).
output reindexPrincipalId string = enableScheduledReindex ? reindexIdentity!.properties.principalId : ''
