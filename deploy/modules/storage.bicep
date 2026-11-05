// Microsoft.Storage/storageAccounts — blob storage for documents, the immutable audit archive, and backups.

@description('Logical environment name (dev, staging, prod). Used as a name suffix.')
param environment string

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Storage SKU. Standard_LRS in dev, Standard_GZRS in prod.')
param skuName string = 'Standard_LRS'

@description('Days a Qdrant snapshot blob is kept in the qdrant-snapshots container before the lifecycle policy deletes it.')
@minValue(1)
param qdrantSnapshotRetentionDays int = 14

var tags = {
  environment: environment
  app: 'smartdocs'
}

var suffix = uniqueString(resourceGroup().id, environment)
// Storage account names are globally unique, 3-24 chars, lowercase alphanumeric only.
var storageName = take('stsd${environment}${suffix}', 24)

resource storage 'Microsoft.Storage/storageAccounts@2024-01-01' = {
  name: storageName
  location: location
  tags: tags
  sku: {
    name: skuName
  }
  kind: 'StorageV2'
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: true
    supportsHttpsTrafficOnly: true
    networkAcls: {
      bypass: 'AzureServices'
      defaultAction: 'Allow'
    }
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2024-01-01' = {
  parent: storage
  name: 'default'
  properties: {
    deleteRetentionPolicy: {
      enabled: true
      days: 30
    }
  }
}

// Ingested source documents.
resource documentsContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2024-01-01' = {
  parent: blobService
  name: 'documents'
  properties: {
    publicAccess: 'None'
  }
}

// Immutable audit archive — WORM via an immutability policy.
resource auditContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2024-01-01' = {
  parent: blobService
  name: 'audit-archive'
  properties: {
    publicAccess: 'None'
  }
}

resource auditImmutability 'Microsoft.Storage/storageAccounts/blobServices/containers/immutabilityPolicies@2024-01-01' = {
  parent: auditContainer
  name: 'default'
  properties: {
    immutabilityPeriodSinceCreationInDays: 2555
    allowProtectedAppendWrites: true
  }
}

// Backups.
resource backupContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2024-01-01' = {
  parent: blobService
  name: 'backup'
  properties: {
    publicAccess: 'None'
  }
}

// Qdrant snapshots (dev-only qdrant backend). Nothing writes here on a schedule:
// deploy/scripts/Backup-QdrantSnapshots.ps1 uploads the snapshots it downloads from the
// Qdrant REST API when an operator (or a job you schedule) runs it, and
// docs/runbooks/qdrant-restore.md restores from them. The managed 'azure-search' backend
// does not use this container.
resource qdrantSnapshotsContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2024-01-01' = {
  parent: blobService
  name: 'qdrant-snapshots'
  properties: {
    publicAccess: 'None'
  }
}

// Retention for the snapshot copies: the lifecycle policy deletes blobs under
// qdrant-snapshots/ once they are older than qdrantSnapshotRetentionDays, so repeated
// backups do not grow the container without bound.
resource lifecycle 'Microsoft.Storage/storageAccounts/managementPolicies@2024-01-01' = {
  parent: storage
  name: 'default'
  properties: {
    policy: {
      rules: [
        {
          name: 'expire-qdrant-snapshots'
          enabled: true
          type: 'Lifecycle'
          definition: {
            filters: {
              blobTypes: [
                'blockBlob'
              ]
              prefixMatch: [
                '${qdrantSnapshotsContainer.name}/'
              ]
            }
            actions: {
              baseBlob: {
                delete: {
                  daysAfterModificationGreaterThan: qdrantSnapshotRetentionDays
                }
              }
            }
          }
        }
      ]
    }
  }
}

output id string = storage.id
output name string = storage.name
output blobEndpoint string = storage.properties.primaryEndpoints.blob
// Container Backup-QdrantSnapshots.ps1 uploads to (and the restore runbook reads from).
output qdrantSnapshotsContainer string = qdrantSnapshotsContainer.name
