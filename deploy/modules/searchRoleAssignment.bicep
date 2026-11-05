// Microsoft.Authorization/roleAssignments scoped to one Azure AI Search service.
//
// azureSearch.bicep sets `disableLocalAuth: true`, so admin and query keys are off and every
// caller needs an Entra ID role on the service. Own module for the same reason as
// keyVaultRoleAssignment.bicep: `name` and `scope` must be known at deployment start.

@description('Name of the existing Azure AI Search service the role is granted on.')
param searchServiceName string

@description('Object id of the managed identity that receives the role.')
param principalId string

@description('Built-in role definition id (GUID only), e.g. Search Index Data Reader or Contributor.')
param roleDefinitionId string

resource search 'Microsoft.Search/searchServices@2024-06-01-preview' existing = {
  name: searchServiceName
}

resource assignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(search.id, principalId, roleDefinitionId)
  scope: search
  properties: {
    principalId: principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleDefinitionId)
    principalType: 'ServicePrincipal'
  }
}
