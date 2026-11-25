// deploy/parameters/dev.bicepparam — dev: Basic SKUs, serverless Cosmos, PAYG OpenAI, Redis Basic, App Service P0V3.
using '../main.bicep'

param environment = 'dev'
// Vector backend: the dev-only Qdrant-on-ACI module, kept here for a cheap inner loop.
// Its Azure Files (SMB) volume is not supported storage for Qdrant: the index is
// disposable and is rebuilt from the source documents when it breaks (no backup).
// The explicit acknowledgement below is required, or main.bicep fails the deployment.
// To run dev on the supported path instead, set hybridBackend = 'azure-search' (and
// searchSku = 'basic' to keep the bill small) and delete qdrantOnAciDevOnly.
param hybridBackend = 'qdrant'
param qdrantOnAciDevOnly = true

// App Service: P0V3 (smallest Premium v3).
param appServicePlanSku = 'P0V3'

// Cosmos: serverless — pay per request, no minimum.
param cosmosServerless = true

// Azure OpenAI: pay-as-you-go (S0).
param openAiSku = 'S0'

// Redis: Basic C0 (250MB), single node.
param redisSkuName = 'Basic'
param redisSkuFamily = 'C'
param redisSkuCapacity = 0

// Storage: locally redundant.
param storageSku = 'Standard_LRS'

// Key Vault stays publicly reachable in dev to keep the loop fast.
param keyVaultPrivateEndpoint = false

// Entra application (client) id of the API: v2.0 access tokens carry it as `aud`
// (ValidAudiences__1). Read from the environment like staging and prod, but with an
// empty default so a dev deployment still runs without it. Left empty, the dev API
// rejects every Entra token (v2.0 tokens fail the audience, v1.0 tokens the issuer):
// export SMARTDOCS_API_CLIENT_ID before deploying dev to call it with real tokens.
param apiClientId = readEnvironmentVariable('SMARTDOCS_API_CLIENT_ID', '')

// Dev: no alert rules and no scheduled reindex, to keep the inner loop cheap and quiet.
param enableAlerts = false
param enableScheduledReindex = false
