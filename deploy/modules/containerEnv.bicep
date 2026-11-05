// Microsoft.App/managedEnvironments — the shared Container Apps environment hosting Neo4j, the MCP server, and the ingest worker; joined to the backend subnet and Log Analytics.

@description('Logical environment name (dev, staging, prod). Used as a name suffix.')
param environment string

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Backend subnet id — the Container Apps environment is VNet-injected here.')
param infrastructureSubnetId string

// The workspace is looked up by name here rather than receiving its key from main.bicep:
// listKeys() needs a resource id known at deployment start, and in main.bicep the workspace
// id is a module output (Bicep error BCP181). Inside this module the name is a parameter.
@description('Name of the existing Log Analytics workspace (appInsights.bicep output workspaceName).')
param logAnalyticsWorkspaceName string

var tags = {
  environment: environment
  app: 'smartdocs'
}

var suffix = uniqueString(resourceGroup().id, environment)
var envName = 'cae-smartdocs-${environment}-${suffix}'

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: logAnalyticsWorkspaceName
}

resource managedEnv 'Microsoft.App/managedEnvironments@2024-10-02-preview' = {
  name: envName
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalytics.properties.customerId
        sharedKey: logAnalytics.listKeys().primarySharedKey
      }
    }
    vnetConfiguration: {
      infrastructureSubnetId: infrastructureSubnetId
      internal: true
    }
    zoneRedundant: false
  }
}

output id string = managedEnv.id
output name string = managedEnv.name
output defaultDomain string = managedEnv.properties.defaultDomain
