// Microsoft.Cache/redis/accessPolicyAssignments — Entra ID data access to one Azure Cache for Redis.
//
// redis.bicep runs the cache with 'aad-enabled' and hands out no access key, so a caller
// signs in with its managed identity (SmartDocs:Cache:Redis:Authentication = EntraId) and
// needs a data access policy on the cache. Lives in its own module for the same reason as
// keyVaultRoleAssignment.bicep: the principal ids are module outputs in main.bicep (BCP120).

@description('Name of the existing Azure Cache for Redis the policy is granted on.')
param redisName string

@description('Object id of the managed identity that receives the policy.')
param principalId string

@description('Alias shown for the identity on the cache (the Redis user name list).')
param principalAlias string

@description('Built-in access policy: Data Owner | Data Contributor | Data Reader. The response cache and the conversation store write, so Data Contributor.')
@allowed([
  'Data Owner'
  'Data Contributor'
  'Data Reader'
])
param accessPolicyName string = 'Data Contributor'

resource redis 'Microsoft.Cache/redis@2024-11-01' existing = {
  name: redisName
}

resource assignment 'Microsoft.Cache/redis/accessPolicyAssignments@2024-11-01' = {
  parent: redis
  name: take(replace(principalAlias, '_', '-'), 63)
  properties: {
    accessPolicyName: accessPolicyName
    objectId: principalId
    objectIdAlias: principalAlias
  }
}
