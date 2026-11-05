// Deployment-guard fixture: no hybridBackend set. Test-DeployGuards.ps1 expects the
// default backend (managed Azure AI Search) and no Container Instances group.
using '../main.bicep'

param environment = 'staging'
