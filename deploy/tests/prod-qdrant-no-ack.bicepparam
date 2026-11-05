// Deployment-guard fixture: prod asking for the dev-only Qdrant-on-ACI module without the
// qdrantOnAciDevOnly acknowledgement. Test-DeployGuards.ps1 expects `bicep snapshot` to
// FAIL on this file with the guard's message.
using '../main.bicep'

param environment = 'prod'
param hybridBackend = 'qdrant'
