// Microsoft.Authorization/roleAssignments scoped to one App Configuration store.
//
// Own module for the same reason as keyVaultRoleAssignment.bicep: the role assignment's
// `name` and `scope` must be known at deployment start, and here they come from parameters.

@description('Name of the existing App Configuration store the role is granted on.')
param appConfigName string

@description('Object id of the managed identity that receives the role.')
param principalId string

@description('Built-in role definition id (GUID only, not the full resource id).')
param roleDefinitionId string

resource appConfig 'Microsoft.AppConfiguration/configurationStores@2024-05-01' existing = {
  name: appConfigName
}

resource assignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(appConfig.id, principalId, roleDefinitionId)
  scope: appConfig
  properties: {
    principalId: principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleDefinitionId)
    principalType: 'ServicePrincipal'
  }
}
