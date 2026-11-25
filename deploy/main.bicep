// deploy/main.bicep — SmartDocs Ch 25 production capstone.
//
// One VNet, three subnets (frontend/backend/data), eleven resources:
//   network, keyVault, storage, cosmos, openai, azureSearch (default) | qdrant (dev-only),
//   redis, neo4j, appInsights, appService, mcp, ingestWorker.
// Plus, behind parameters: the alert rules the runbooks answer (alerts, enableAlerts) and
// the scheduled reindex WebJob's settings and identity (enableScheduledReindex).
//
// Modules are independent; dependencies thread through outputs. Bicep derives
// the deployment order from those references — Key Vault before secret consumers,
// network first, the data/telemetry tier before the App Service that reads them.
//
// Deploy (resource-group scope):
//   az deployment group create -g rg-smartdocs-prod \
//     -f deploy/main.bicep -p deploy/parameters/prod.bicepparam

targetScope = 'resourceGroup'

@description('Logical environment name (dev, staging, prod). Threaded into every module name + tag.')
param environment string

@description('Azure region for all resources. Defaults to the resource group region.')
param location string = resourceGroup().location

// --- Data residency / sovereignty (Ch 25 §3.9) ---------------------------------------
// `dataResidency` declares a sovereignty boundary for the DATA PLANE — the resources that
// persist or process customer content: Cosmos (audit/consent), Storage (documents +
// immutable archive), Azure OpenAI (prompts/completions), the vector backend
// (Qdrant | Azure AI Search), Redis (cached answers), and App Configuration. When set to a
// boundary ('eu' / 'us'), every one of those is pinned to `dataPlaneLocation`, so no
// data-plane resource can silently land in a region outside the boundary even if the
// resource group itself lives elsewhere. This is the IaC counterpart of Microsoft's
// EU Data Boundary: a contractual + technical commitment that customer data is stored and
// processed within the declared geography. Control-plane-only resources (VNet, Key Vault
// metadata, App Insights, the Container Apps environment, the App Service/MCP/ingest
// compute) continue to follow `location`.
@description('Data sovereignty boundary for data-plane resources. \'none\' = follow `location`; \'eu\'/\'us\' = pin all data-plane resources to `dataPlaneLocation` (EU Data Boundary pattern).')
@allowed([
  'none'
  'eu'
  'us'
])
param dataResidency string = 'none'

@description('Region for data-plane resources when a residency boundary is enforced. Defaults to `location`; set this to an in-boundary region (e.g. westeurope for \'eu\') when dataResidency != \'none\'.')
param dataPlaneLocation string = location

// Effective data-plane region: pinned to `dataPlaneLocation` inside a residency boundary,
// otherwise the same as the control-plane `location`.
var dataLocation = dataResidency == 'none' ? location : dataPlaneLocation

// --- Vector / hybrid retrieval backend ------------------------------------------------
// 'azure-search' (managed Azure AI Search) is the default and the only backend this
// template supports outside a disposable dev environment.
//
// 'qdrant' deploys modules/qdrant.bicep: a single Qdrant node on Azure Container Instances
// whose storage is an Azure Files share. ACI mounts Azure Files over SMB and offers no
// block-storage volume, while Qdrant requires block-level storage with a POSIX-compatible
// filesystem and does not support network filesystems (Qdrant installation docs). That
// module is therefore DEV-ONLY: the index can be corrupted or lost, and it must be treated
// as disposable and rebuilt from the source documents. Selecting it requires the explicit
// `qdrantOnAciDevOnly = true` acknowledgement below; without it the deployment fails.
// Supported self-hosted Qdrant targets (not in this template): AKS with Qdrant's official
// Helm chart on an Azure Disk CSI volume, a VM with a managed data disk, or Qdrant Cloud.
@description('Hybrid retrieval backend. azure-search = managed Azure AI Search (default, supported); qdrant = single Qdrant node on ACI + Azure Files, DEV-ONLY (requires qdrantOnAciDevOnly = true).')
@allowed([
  'qdrant'
  'azure-search'
])
param hybridBackend string = 'azure-search'

@description('Explicit acknowledgement that hybridBackend = qdrant deploys the DEV-ONLY ACI module (Azure Files storage, unsupported by Qdrant, no backup). Without it a qdrant deployment fails.')
param qdrantOnAciDevOnly bool = false

@description('Azure AI Search SKU when hybridBackend = azure-search.')
param searchSku string = 'standard'

@description('Azure AI Search replica count (query throughput and availability).')
@minValue(1)
param searchReplicaCount int = 1

@description('Azure AI Search partition count (index size and write throughput).')
@minValue(1)
param searchPartitionCount int = 1

// Deployment guard. fail() stops the deployment when the dev-only Qdrant module is selected
// without the acknowledgement. It is evaluated in the qdrant module's condition, which only
// reads parameters, so ARM resolves it before any resource is created.
var qdrantAciAllowed = hybridBackend != 'qdrant' || qdrantOnAciDevOnly
  ? true
  : fail('hybridBackend = \'qdrant\' deploys modules/qdrant.bicep: Qdrant on Azure Container Instances with an Azure Files (SMB) volume, which Qdrant does not support. It is dev-only. Use hybridBackend = \'azure-search\' (environment = \'${environment}\'), or set qdrantOnAciDevOnly = true for a disposable dev environment.')

// --- SKU / capacity knobs, defaulted for dev and overridden per environment ---
@description('App Service Plan SKU.')
param appServicePlanSku string = 'P0V3'

// Autoscale bounds for the App Service Plan. Defaulted for dev (1–2); prod overrides to
// 2–10, whose maximum carries the ~120K queries/day enterprise breakpoint (Ch 25 §3.6).
@description('Minimum App Service Plan instances (dev 1, prod 2).')
param appServiceAutoscaleMin int = 1

@description('Maximum App Service Plan instances (dev 2, prod 10 ≈ enterprise breakpoint).')
param appServiceAutoscaleMax int = 2

@description('Cosmos in serverless mode (dev) vs provisioned throughput (prod).')
param cosmosServerless bool = true

@description('Cosmos provisioned throughput (RU/s) when not serverless.')
param cosmosThroughput int = 20000

@description('Azure OpenAI account SKU (S0 = PAYG; provisioned SKU for prod PTU).')
param openAiSku string = 'S0'

@description('Redis SKU name (Basic | Standard | Premium).')
param redisSkuName string = 'Basic'

@description('Redis SKU family (C | P).')
param redisSkuFamily string = 'C'

@description('Redis capacity (C0=0 .. C6=6).')
param redisSkuCapacity int = 0

@description('Storage account SKU.')
param storageSku string = 'Standard_LRS'

@description('Enable the Key Vault private endpoint (off in dev).')
param keyVaultPrivateEndpoint bool = false

@description('Application (client) id of the SmartDocs API registration in Entra ID. Entra ID v2.0 access tokens carry it as aud. Left empty, every token is rejected: v2.0 tokens fail the audience, and v1.0 tokens fail the issuer of the default v2.0 authority. staging/prod.bicepparam read it from SMARTDOCS_API_CLIENT_ID.')
param apiClientId string = ''

// --- Alerts (modules/alerts.bicep, docs/operations/alerts.md) ---------------------------
@description('Deploy the Azure Monitor alert rules the runbooks answer, and the request-log diagnostic settings they read.')
param enableAlerts bool = true

@description('Paging receivers by e-mail: [{ name, emailAddress }]. Empty by default: no action group, the rules fire without notifying anyone.')
param alertPageEmailReceivers array = []

@description('Paging receivers by webhook: [{ name, serviceUri }] (an on-call tool\'s inbound URL).')
param alertPageWebhookReceivers array = []

@description('Non-paging receivers by e-mail: [{ name, emailAddress }].')
param alertNotifyEmailReceivers array = []

@description('Non-paging receivers by webhook: [{ name, serviceUri }].')
param alertNotifyWebhookReceivers array = []

@description('Threshold overrides, any subset of: errorRatePercent, latencyP95Ms, canaryErrorRatePercent, minRequestsPerWindow, minCanaryRequestsPerWindow, cosmosThrottledRequests, reindexMissedWindow. Defaults and tuning: docs/operations/alerts.md.')
param alertThresholds object = {}

// --- Scheduled reindex (a triggered WebJob on the API site; runbooks/reindex-cutover.md) ---
@description('Run the reindex tool on a schedule as a triggered WebJob of the production site. deploy-prod.yml installs the job with reindexSchedule.')
param enableScheduledReindex bool = true

@description('NCRONTAB schedule of the reindex WebJob (six fields, seconds first, UTC). Default: every night at 02:00 UTC.')
param reindexSchedule string = '0 0 2 * * *'

@description('What a scheduled run does: maintain (status + collect expired generations) or rebuild (maintain, then discover + build + validate a new generation from reindexSourceDirectory).')
@allowed([
  'maintain'
  'rebuild'
])
param reindexMode string = 'maintain'

@description('rebuild only: publish the new generation when validate passes (false = leave it Ready for an operator).')
param reindexAutoPublish bool = false

@description('rebuild only: the folder on the site\'s /home mount the build reads.')
param reindexSourceDirectory string = '/home/smartdocs/source'

// Built-in role definition id: Key Vault Secrets User.
var keyVaultSecretsUserRoleId = '4633458b-17de-408a-b874-0445c86b69e6'
// Built-in role definition id: App Configuration Data Reader (read keys + feature flags).
var appConfigDataReaderRoleId = '516239f1-63e1-4d78-a4de-a74fb236a071'
// Built-in role definition ids: Search Index Data Reader / Search Index Data Contributor.
var searchIndexDataReaderRoleId = '1407120a-92aa-4202-b7e9-c0e197c71c8f'
var searchIndexDataContributorRoleId = '8ebe5a00-799e-43f5-93ac-243d3dce84a7'
// Built-in role definition id: Search Service Contributor (create indexes and aliases).
var searchServiceContributorRoleId = '7ca78c08-252a-4471-8644-bb5ff32d4ba0'

// 1. Network — must exist before any VNet-injected / private-endpoint resource.
module network 'modules/network.bicep' = {
  name: 'network'
  params: {
    environment: environment
    location: location
  }
}

// 2. Key Vault — before every secret consumer.
module keyVault 'modules/keyvault.bicep' = {
  name: 'keyvault'
  params: {
    environment: environment
    location: location
    dataSubnetId: network.outputs.dataSubnetId
    enablePrivateEndpoint: keyVaultPrivateEndpoint
  }
}

// 3. Storage — documents + immutable audit archive + backup.
module storage 'modules/storage.bicep' = {
  name: 'storage'
  params: {
    environment: environment
    // Data-plane: documents + immutable audit archive live inside the residency boundary.
    location: dataLocation
    skuName: storageSku
  }
}

// 4. Cosmos — audit log / incident register / consent registry.
module cosmos 'modules/cosmos.bicep' = {
  name: 'cosmos'
  params: {
    environment: environment
    // Data-plane: audit log / incident register / consent registry stay in-boundary.
    location: dataLocation
    serverless: cosmosServerless
    provisionedThroughput: cosmosThroughput
  }
}

// 5. Azure OpenAI — gpt-5.6-terra + text-embedding-3-small.
module openai 'modules/openai.bicep' = {
  name: 'openai'
  params: {
    environment: environment
    // Data-plane: prompts + completions are processed in-boundary. NB the chosen
    // dataPlaneLocation must carry the gpt-5.6-terra / embedding models you deploy.
    location: dataLocation
    skuName: openAiSku
  }
}

// 6a. Qdrant (self-hosted, DEV-ONLY) — only when hybridBackend == 'qdrant' and the
//     dev-only acknowledgement is set (see qdrantAciAllowed above).
module qdrant 'modules/qdrant.bicep' = if (hybridBackend == 'qdrant' && qdrantAciAllowed) {
  name: 'qdrant'
  params: {
    environment: environment
    // Data-plane: the vector index holds chunk embeddings — keep it in-boundary.
    // NB Qdrant is VNet-injected into the data subnet, so when a residency boundary is
    // enforced the VNet (control-plane `location`) must sit in the same region as
    // `dataPlaneLocation`; otherwise run the managed `azure-search` backend instead.
    location: dataLocation
    dataSubnetId: network.outputs.dataSubnetId
  }
}

// 6b. Azure AI Search (managed) — the default backend (hybridBackend == 'azure-search').
module azureSearch 'modules/azureSearch.bicep' = if (hybridBackend == 'azure-search') {
  name: 'azureSearch'
  params: {
    environment: environment
    // Data-plane: the managed vector/search index stays in-boundary.
    location: dataLocation
    skuName: searchSku
    replicaCount: searchReplicaCount
    partitionCount: searchPartitionCount
  }
}

// 7. Redis — four-layer response cache.
module redis 'modules/redis.bicep' = {
  name: 'redis'
  params: {
    environment: environment
    // Data-plane: cached answers can contain customer content — keep it in-boundary.
    location: dataLocation
    skuName: redisSkuName
    skuFamily: redisSkuFamily
    skuCapacity: redisSkuCapacity
  }
}

// 8. App Insights — Log Analytics workspace + Application Insights.
module appInsights 'modules/appInsights.bicep' = {
  name: 'appInsights'
  params: {
    environment: environment
    location: location
  }
}

// 8b. App Configuration — centralised config + feature flags (read at request scope).
module appConfig 'modules/appConfig.bicep' = {
  name: 'appConfig'
  params: {
    environment: environment
    // Data-plane: config values + feature-flag payloads stay in-boundary.
    location: dataLocation
  }
}

// 9. Container Apps environment — shared by neo4j, mcp, ingestWorker.
module containerEnv 'modules/containerEnv.bicep' = {
  name: 'containerEnv'
  params: {
    environment: environment
    location: location
    infrastructureSubnetId: network.outputs.backendSubnetId
    logAnalyticsWorkspaceName: appInsights.outputs.workspaceName
  }
}

// 10. Neo4j — graph store on Container Apps.
module neo4j 'modules/neo4j.bicep' = {
  name: 'neo4j'
  params: {
    environment: environment
    location: location
    managedEnvironmentId: containerEnv.outputs.id
    keyVaultName: keyVault.outputs.name
  }
}

// Guard the conditional qdrant output: empty host when running the managed search backend.
var qdrantHost = hybridBackend == 'qdrant' ? qdrant!.outputs.host : ''
var searchHost = hybridBackend == 'azure-search' ? azureSearch!.outputs.host : ''
var searchEndpoint = hybridBackend == 'azure-search' ? azureSearch!.outputs.endpoint : ''

// 11. App Service — SmartDocs.Api. Every dependency (Key Vault, Qdrant or Search, Redis,
// Cosmos, OpenAI, App Insights, App Configuration) is reached through an output reference,
// so Bicep derives the deployment order and no explicit dependsOn is needed.
module appService 'modules/appService.bicep' = {
  name: 'appService'
  params: {
    environment: environment
    location: location
    planSku: appServicePlanSku
    autoscaleMinInstances: appServiceAutoscaleMin
    autoscaleMaxInstances: appServiceAutoscaleMax
    keyVaultName: keyVault.outputs.name
    openAiEndpoint: openai.outputs.endpoint
    cosmosEndpoint: cosmos.outputs.endpoint
    redisHost: redis.outputs.host
    qdrantHost: qdrantHost
    searchEndpoint: searchEndpoint
    neo4jHost: neo4j.outputs.host
    appInsightsConnectionString: appInsights.outputs.connectionString
    blobEndpoint: storage.outputs.blobEndpoint
    hybridBackend: hybridBackend
    appConfigEndpoint: appConfig.outputs.endpoint
    apiClientId: apiClientId
    logAnalyticsWorkspaceId: enableAlerts ? appInsights.outputs.workspaceId : ''
    enableScheduledReindex: enableScheduledReindex
    reindexMode: reindexMode
    reindexAutoPublish: reindexAutoPublish
    reindexSourceDirectory: reindexSourceDirectory
  }
}

// MCP server — HTTP Container App fronting the API.
module mcp 'modules/mcp.bicep' = {
  name: 'mcp'
  params: {
    environment: environment
    location: location
    managedEnvironmentId: containerEnv.outputs.id
    appInsightsConnectionString: appInsights.outputs.connectionString
    apiBaseUrl: 'https://${appService.outputs.defaultHostName}'
  }
}

// Ingest worker — scale-to-zero Container App, scales on queue depth.
module ingestWorker 'modules/ingestWorker.bicep' = {
  name: 'ingestWorker'
  params: {
    environment: environment
    location: location
    managedEnvironmentId: containerEnv.outputs.id
    appInsightsConnectionString: appInsights.outputs.connectionString
    keyVaultName: keyVault.outputs.name
  }
}

// RBAC. Each assignment is its own module: a role assignment's name and scope must be known
// at deployment start, and the vault / store names and the principal ids are module outputs
// here (Bicep error BCP120 when the assignment is declared inline in this file).

// Key Vault Secrets User: the App Service, Neo4j and the ingest worker read their secrets.
module appKvSecretsUser 'modules/keyVaultRoleAssignment.bicep' = {
  name: 'rbac-kv-app'
  params: {
    keyVaultName: keyVault.outputs.name
    principalId: appService.outputs.principalId
    roleDefinitionId: keyVaultSecretsUserRoleId
  }
}

module neo4jKvSecretsUser 'modules/keyVaultRoleAssignment.bicep' = {
  name: 'rbac-kv-neo4j'
  params: {
    keyVaultName: keyVault.outputs.name
    principalId: neo4j.outputs.principalId
    roleDefinitionId: keyVaultSecretsUserRoleId
  }
}

module ingestKvSecretsUser 'modules/keyVaultRoleAssignment.bicep' = {
  name: 'rbac-kv-ingest'
  params: {
    keyVaultName: keyVault.outputs.name
    principalId: ingestWorker.outputs.principalId
    roleDefinitionId: keyVaultSecretsUserRoleId
  }
}

// Azure Cache for Redis data access: redis.bicep enables Entra ID auth and hands out no
// access key, so the API and its staging slot sign in with their managed identities
// (SmartDocs__Cache__Redis__Authentication = EntraId) and need a data access policy. The
// cache accepts one access-policy operation at a time, hence the explicit ordering.
module appRedisDataContributor 'modules/redisAccessPolicyAssignment.bicep' = {
  name: 'redis-access-app'
  params: {
    redisName: redis.outputs.name
    principalId: appService.outputs.principalId
    principalAlias: 'smartdocs-api'
  }
}

module slotRedisDataContributor 'modules/redisAccessPolicyAssignment.bicep' = {
  name: 'redis-access-slot'
  params: {
    redisName: redis.outputs.name
    principalId: appService.outputs.slotPrincipalId
    principalAlias: 'smartdocs-api-staging'
  }
  dependsOn: [
    appRedisDataContributor
  ]
}

// App Configuration Data Reader: the App Service and its blue-green staging slot read config
// + feature flags at request scope.
module appConfigDataReader 'modules/appConfigRoleAssignment.bicep' = {
  name: 'rbac-appconfig-app'
  params: {
    appConfigName: appConfig.outputs.name
    principalId: appService.outputs.principalId
    roleDefinitionId: appConfigDataReaderRoleId
  }
}

module slotAppConfigDataReader 'modules/appConfigRoleAssignment.bicep' = {
  name: 'rbac-appconfig-slot'
  params: {
    appConfigName: appConfig.outputs.name
    principalId: appService.outputs.slotPrincipalId
    roleDefinitionId: appConfigDataReaderRoleId
  }
}

// Azure AI Search runs with local (key) auth disabled, so its callers need Entra ID roles:
// Search Index Data Reader for the API and its staging slot (queries), Search Index Data
// Contributor for the ingest worker (writes chunks into the index).
module appSearchReader 'modules/searchRoleAssignment.bicep' = if (hybridBackend == 'azure-search') {
  name: 'rbac-search-app'
  params: {
    searchServiceName: azureSearch!.outputs.name
    principalId: appService.outputs.principalId
    roleDefinitionId: searchIndexDataReaderRoleId
  }
}

module slotSearchReader 'modules/searchRoleAssignment.bicep' = if (hybridBackend == 'azure-search') {
  name: 'rbac-search-slot'
  params: {
    searchServiceName: azureSearch!.outputs.name
    principalId: appService.outputs.slotPrincipalId
    roleDefinitionId: searchIndexDataReaderRoleId
  }
}

module ingestSearchContributor 'modules/searchRoleAssignment.bicep' = if (hybridBackend == 'azure-search') {
  name: 'rbac-search-ingest'
  params: {
    searchServiceName: azureSearch!.outputs.name
    principalId: ingestWorker.outputs.principalId
    roleDefinitionId: searchIndexDataContributorRoleId
  }
}

// The scheduled reindex job's own identity creates each generation's index, writes its
// chunks and moves the search alias: Search Service Contributor (indexes, aliases) and
// Search Index Data Contributor (documents). The API's identity stays read-only.
module reindexSearchServiceContributor 'modules/searchRoleAssignment.bicep' = if (hybridBackend == 'azure-search' && enableScheduledReindex) {
  name: 'rbac-search-reindex-service'
  params: {
    searchServiceName: azureSearch!.outputs.name
    principalId: appService.outputs.reindexPrincipalId
    roleDefinitionId: searchServiceContributorRoleId
  }
}

module reindexSearchDataContributor 'modules/searchRoleAssignment.bicep' = if (hybridBackend == 'azure-search' && enableScheduledReindex) {
  name: 'rbac-search-reindex-data'
  params: {
    searchServiceName: azureSearch!.outputs.name
    principalId: appService.outputs.reindexPrincipalId
    roleDefinitionId: searchIndexDataContributorRoleId
  }
}

// Alert rules for the runbooks' triggers (docs/operations/alerts.md). Each rule's description
// names its runbook; each runbook names its rule and threshold on its "Alert" line.
module alerts 'modules/alerts.bicep' = if (enableAlerts) {
  name: 'alerts'
  params: {
    environment: environment
    location: location
    workspaceId: appInsights.outputs.workspaceId
    appInsightsId: appInsights.outputs.appInsightsId
    siteId: appService.outputs.id
    slotId: appService.outputs.slotId
    cosmosId: cosmos.outputs.id
    scheduledReindex: enableScheduledReindex
    pageEmailReceivers: alertPageEmailReceivers
    pageWebhookReceivers: alertPageWebhookReceivers
    notifyEmailReceivers: alertNotifyEmailReceivers
    notifyWebhookReceivers: alertNotifyWebhookReceivers
    errorRatePercentThreshold: alertThresholds.?errorRatePercent ?? 2
    latencyP95MsThreshold: alertThresholds.?latencyP95Ms ?? 3000
    canaryErrorRatePercentThreshold: alertThresholds.?canaryErrorRatePercent ?? 2
    minRequestsPerWindow: alertThresholds.?minRequestsPerWindow ?? 20
    minCanaryRequestsPerWindow: alertThresholds.?minCanaryRequestsPerWindow ?? 10
    cosmosThrottledRequestsThreshold: alertThresholds.?cosmosThrottledRequests ?? 50
    reindexMissedWindow: alertThresholds.?reindexMissedWindow ?? 'P2D'
  }
}

// --- Outputs ---
output apiUrl string = 'https://${appService.outputs.defaultHostName}'
output mcpFqdn string = mcp.outputs.fqdn
output keyVaultUri string = keyVault.outputs.uri
output cosmosEndpoint string = cosmos.outputs.endpoint
output openAiEndpoint string = openai.outputs.endpoint
output redisHost string = redis.outputs.host
output blobEndpoint string = storage.outputs.blobEndpoint
output appConfigEndpoint string = appConfig.outputs.endpoint
output vectorBackend string = hybridBackend
output qdrantHost string = qdrantHost
output searchHost string = searchHost
output searchEndpoint string = searchEndpoint
// deploy-prod.yml reads these to address the site and to install the reindex WebJob.
output appServiceName string = appService.outputs.name
output reindexScheduled bool = enableScheduledReindex
output reindexSchedule string = reindexSchedule
output alertRules array = enableAlerts ? alerts!.outputs.ruleNames : []
