// Microsoft.Authorization/roleAssignments scoped to one Key Vault.
//
// Lives in its own module because a role assignment's `name` and `scope` must be known when
// the deployment starts. In main.bicep the vault name and the principal ids are module
// outputs, which are only known at run time (Bicep error BCP120). Inside this module they
// are parameters, which are known when the nested deployment starts.

@description('Name of the existing Key Vault the role is granted on.')
param keyVaultName string

@description('Object id of the managed identity that receives the role.')
param principalId string

@description('Built-in role definition id (GUID only, not the full resource id).')
param roleDefinitionId string

resource keyVault 'Microsoft.KeyVault/vaults@2024-11-01' existing = {
  name: keyVaultName
}

resource assignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(keyVault.id, principalId, roleDefinitionId)
  scope: keyVault
  properties: {
    principalId: principalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleDefinitionId)
    principalType: 'ServicePrincipal'
  }
}
