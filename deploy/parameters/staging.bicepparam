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
