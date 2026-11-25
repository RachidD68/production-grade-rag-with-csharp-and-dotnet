// deploy/parameters/prod.bicepparam — prod: App Service P2V3, Cosmos 20K RU, OpenAI (note PTU), Redis Standard 6GB.
using '../main.bicep'

param environment = 'prod'
// Vector backend: managed Azure AI Search. The dev-only Qdrant-on-ACI module is refused
// here: main.bicep fails a qdrant deployment unless qdrantOnAciDevOnly = true, and that
// flag must never be set for prod. Two replicas spread queries over two copies of the
// index; size replicas/partitions from measured load and index size, and check the
// current Azure AI Search SLA for the replica count your availability target needs.
param hybridBackend = 'azure-search'
param searchSku = 'standard'
param searchReplicaCount = 2
param searchPartitionCount = 1

// App Service: P2V3 (vs P0V3 in dev).
param appServicePlanSku = 'P2V3'

// Autoscale: 2–10 instances (vs 1–2 in dev). Min 2 keeps the plan always-warm for HA and
// zero-downtime slot swaps; max 10 P2V3 instances carries the ~120K queries/day
// enterprise breakpoint with headroom (Ch 25 §3.6).
param appServiceAutoscaleMin = 2
param appServiceAutoscaleMax = 10

// Cosmos: provisioned throughput, 20,000 RU/s (vs serverless in dev).
param cosmosServerless = false
param cosmosThroughput = 20000

// Azure OpenAI: S0 here for portability. NOTE for prod scale: move to a
// provisioned-throughput (PTU) commitment — set openAiSku to a provisioned SKU
// and size chat/embedding capacity to your committed PTUs in openai.bicep.
param openAiSku = 'S0'

// Redis: Standard C3 (6GB) with replica HA (vs Basic 1GB in dev).
param redisSkuName = 'Standard'
param redisSkuFamily = 'C'
param redisSkuCapacity = 3

// Storage: geo-zone-redundant for the audit archive durability requirement.
param storageSku = 'Standard_GZRS'

// Private endpoint on; vault is not publicly reachable in prod.
param keyVaultPrivateEndpoint = true

// Entra ID: the application (client) id of the SmartDocs API registration. v2.0 access
// tokens carry it as aud, and the v2.0 authority's issuer refuses v1.0 tokens, so without
// it every token is rejected. deploy-prod.yml sets it from the repository variable
// SMARTDOCS_API_CLIENT_ID; with no default, a missing variable fails the deployment.
param apiClientId = readEnvironmentVariable('SMARTDOCS_API_CLIENT_ID')

// Alerts (modules/alerts.bicep; thresholds and tuning in docs/operations/alerts.md).
// Receivers are empty on purpose: add your on-call e-mail or webhook here, e.g.
//   param alertPageWebhookReceivers = [ { name: 'oncall', serviceUri: '<your on-call tool URL>' } ]
// With no receiver the rules still fire in Azure Monitor > Alerts but notify nobody.
param enableAlerts = true
param alertPageEmailReceivers = []
param alertPageWebhookReceivers = []
param alertNotifyEmailReceivers = []
param alertNotifyWebhookReceivers = []

// Scheduled reindex: a triggered WebJob on the API site (docs/runbooks/reindex-cutover.md,
// "Scheduled runs"). NCRONTAB, six fields, UTC. maintain = status + collect expired generations;
// rebuild also discovers, builds and validates a new generation from reindexSourceDirectory.
param enableScheduledReindex = true
param reindexSchedule = '0 0 2 * * *'
param reindexMode = 'maintain'
param reindexAutoPublish = false
