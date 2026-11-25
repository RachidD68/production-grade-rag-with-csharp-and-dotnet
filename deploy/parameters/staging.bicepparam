// deploy/parameters/staging.bicepparam — staging: mid SKUs between dev and prod.
using '../main.bicep'

param environment = 'staging'
// Vector backend: managed Azure AI Search, the same backend as prod.
param hybridBackend = 'azure-search'
param searchSku = 'standard'
param searchReplicaCount = 1
param searchPartitionCount = 1

// App Service: P1V3 — one step up from dev.
param appServicePlanSku = 'P1V3'

// Cosmos: provisioned but modest throughput.
param cosmosServerless = false
param cosmosThroughput = 4000

// Azure OpenAI: still PAYG for staging.
param openAiSku = 'S0'

// Redis: Standard C1 (1GB) with the replica HA of the Standard tier.
param redisSkuName = 'Standard'
param redisSkuFamily = 'C'
param redisSkuCapacity = 1

// Storage: zone-redundant.
param storageSku = 'Standard_ZRS'

// Private endpoint on, matching prod's network posture.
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
