// Microsoft.ContainerInstance/containerGroups — DEV-ONLY single Qdrant node on Azure Container
// Instances, with an Azure Files share for storage and a private IP in the data subnet.
//
// WARNING: NOT A SUPPORTED PRODUCTION TOPOLOGY. Qdrant requires block-level storage with a
// POSIX-compatible filesystem and does not support network filesystems (Qdrant installation
// docs). ACI can only mount Azure Files, over SMB, and has no block-storage volume, so no
// variant of this module meets that requirement. Expect the index to be lost or corrupted;
// it is disposable and is rebuilt from the source documents (docs/runbooks/reindex-cutover.md).
// main.bicep refuses to deploy this module unless `qdrantOnAciDevOnly = true`.
//
// It is also a single node: no replication, no failover, no cluster.
//
// Supported ways to run Qdrant yourself (not provided by this template): AKS with Qdrant's
// official Helm chart (StatefulSet) on an Azure Disk CSI persistent volume, a VM with a
// managed data disk, or Qdrant Cloud. Production SmartDocs uses the managed
// `azure-search` backend (modules/azureSearch.bicep) instead.
//
// Backups: this module deploys none. The earlier snapshot sidecar never produced a usable
// backup (it read a directory Qdrant did not write to, from another container group, kept
// only one collection name, ignored its cron setting and swallowed every error), so it was
// removed. deploy/scripts/Backup-QdrantSnapshots.ps1 takes snapshots over the Qdrant REST API
// on demand; docs/runbooks/qdrant-restore.md has the procedure and what it does not promise.

@description('Logical environment name (dev, staging, prod). Used as a name suffix.')
param environment string

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Data subnet id — the container group gets a private IP here.')
param dataSubnetId string

// Same minor as the Qdrant.Client package (1.20.0, Directory.Packages.props); ADR 0018
// records the live run of the client against a Qdrant 1.20.0 server.
@description('Qdrant container image tag. Keep it on the same minor as the Qdrant.Client package.')
param image string = 'qdrant/qdrant:v1.20.0'

@description('vCPU for the Qdrant container.')
param cpuCores int = 2

@description('Memory (GiB) for the Qdrant container.')
param memoryGb int = 4

var tags = {
  environment: environment
  app: 'smartdocs'
  supportLevel: 'dev-only'
}

var suffix = uniqueString(resourceGroup().id, environment)
var groupName = 'aci-qdrant-${environment}-${suffix}'
// Backing storage account for the Azure Files share (SMB; see the warning above).
var shareStorageName = take('stqdrant${environment}${suffix}', 24)
var shareName = 'qdrant-storage'

resource shareStorage 'Microsoft.Storage/storageAccounts@2024-01-01' = {
  name: shareStorageName
  location: location
  tags: tags
  sku: {
    name: 'Standard_LRS'
  }
  kind: 'StorageV2'
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
  }
}

resource fileService 'Microsoft.Storage/storageAccounts/fileServices@2024-01-01' = {
  parent: shareStorage
  name: 'default'
}

resource qdrantShare 'Microsoft.Storage/storageAccounts/fileServices/shares@2024-01-01' = {
  parent: fileService
  name: shareName
  properties: {
    shareQuota: 100
  }
}

resource qdrant 'Microsoft.ContainerInstance/containerGroups@2023-05-01' = {
  name: groupName
  location: location
  tags: tags
  properties: {
    osType: 'Linux'
    restartPolicy: 'Always'
    // Private IP in the data subnet. ACI does not guarantee that this IP survives a restart
    // or a re-creation of the group, so re-read the `host` output after either.
    ipAddress: {
      type: 'Private'
      ports: [
        { protocol: 'TCP', port: 6333 }
        { protocol: 'TCP', port: 6334 }
      ]
    }
    subnetIds: [
      {
        id: dataSubnetId
      }
    ]
    containers: [
      {
        name: 'qdrant'
        properties: {
          image: image
          ports: [
            { protocol: 'TCP', port: 6333 }
            { protocol: 'TCP', port: 6334 }
          ]
          resources: {
            requests: {
              cpu: cpuCores
              memoryInGB: memoryGb
            }
          }
          volumeMounts: [
            {
              name: 'qdrant-storage'
              mountPath: '/qdrant/storage'
            }
          ]
        }
      }
    ]
    volumes: [
      {
        name: 'qdrant-storage'
        azureFile: {
          shareName: qdrantShare.name
          storageAccountName: shareStorage.name
          storageAccountKey: shareStorage.listKeys().keys[0].value
        }
      }
    ]
  }
}

output id string = qdrant.id
output name string = qdrant.name
// Private IP — the gRPC host the backend dials (port 6334).
output host string = qdrant.properties.ipAddress.ip
