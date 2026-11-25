# Runbook: Qdrant restore from snapshot (dev-only `qdrant` backend)

**Alert:** none deployed (`dev.bicepparam` turns alerts off). Trigger: Qdrant data loss / corruption / collection missing in an environment that runs the `qdrant` backend. Production runs `azure-search`, so this is a dev or test incident, never a prod page.

## Scope: read this first

`deploy/modules/qdrant.bicep` runs a **single Qdrant node on Azure Container Instances** with its storage on an **Azure Files share (SMB)**. Qdrant requires block-level storage with a POSIX-compatible filesystem and does not support network filesystems, and ACI has no block-storage volume. That module is therefore **dev-only**: `main.bicep` refuses it unless `qdrantOnAciDevOnly = true`, and `prod.bicepparam` / `staging.bicepparam` use `azure-search`.

What that means here:

- **No cluster, no replica, no failover.** One node; when it is down, retrieval is down.
- **No scheduled backup is deployed.** Nothing snapshots this node unless someone runs `deploy/scripts/Backup-QdrantSnapshots.ps1` (by hand, or from a job you schedule yourself).
- **No RPO or RTO is promised.** The data loss window is "everything ingested since the last backup you actually ran", and the restore time depends on collection size, network and disk. Measure both on your own data before you quote numbers. For scale: a local drill against Qdrant 1.20.0 on Windows (three collections, 5,250 points of 64 dimensions, about 965 MB of snapshot files) took 211 s to back up and 189 s to restore. That is a toy figure, not an Azure RTO.
- **The index is derived data.** The source documents in Blob Storage are the system of record. When no usable snapshot exists, rebuild the collection from them (`reindex-cutover.md`, backfill into a fresh collection). For a dev environment that is often the quickest path anyway.

If you need durable self-hosted Qdrant, deploy it on supported storage instead of this module: AKS with Qdrant's official Helm chart on an Azure Disk CSI volume, a VM with a managed data disk, or Qdrant Cloud. Write and test a backup/restore procedure for that topology before relying on it.

## What the scripts do

`deploy/scripts/Backup-QdrantSnapshots.ps1` works only over the Qdrant REST API, so it needs no access to the node's filesystem:

1. lists the collections (`GET /collections`, all names) or takes `-Collection`;
2. creates a snapshot per collection (`POST /collections/{c}/snapshots?wait=true`) and records the exact point count (`POST /collections/{c}/points/count`, `exact: true`);
3. downloads each snapshot over HTTP, checks its SHA-256 against the checksum Qdrant reports, then deletes the server copy so snapshots do not fill the share;
4. writes `manifest.json` (collection, snapshot name, checksum, size, point count);
5. with `-StorageAccount`, uploads the run folder to the `qdrant-snapshots` blob container (`az storage blob upload-batch --auth-mode login`). A lifecycle rule in `deploy/modules/storage.bicep` deletes those blobs after `qdrantSnapshotRetentionDays` (default 14).

Any error stops the script with exit code 1. `deploy/scripts/Restore-QdrantSnapshot.ps1` checks each file's checksum, restores it with `POST /collections/{c}/snapshots/upload?priority=snapshot`, and fails unless the exact restored point count equals the manifest.

Both scripts need PowerShell 7 and network access to the node's private IP (port 6333). Run them from a host or job inside the VNet. Pass `-ApiKey` if the server sets `QDRANT__SERVICE__API_KEY`.

## Symptoms

- `ask` returns "no results" or off-topic citations across all tenants.
- Qdrant calls fail, or a collection's point count reads 0 or far below expected.
- The container group restarted and the collection is empty or will not load.

## Diagnostic queries

```bash
# Exact point count of a collection
curl -s -X POST "http://<qdrant-host>:6333/collections/smartdocs/points/count" \
  -H "Content-Type: application/json" -d '{"exact":true}'

# Container state
az container show -g <resource-group> -n <aci-qdrant-name> \
  --query "containers[0].instanceView.currentState" -o json

# Snapshot runs available in blob (one folder per UTC timestamp)
az storage blob list --account-name <storage-account> --auth-mode login \
  -c qdrant-snapshots --query "[?ends_with(name, 'manifest.json')].name" -o tsv | sort
```

## Procedure

### 1. Stop ingest

Pause the ingest worker so nothing writes during the restore.

```bash
az containerapp update -g <resource-group> -n <ingest-container-app> \
  --min-replicas 0 --max-replicas 0
```

### 2. Get a backup run

Pick the newest run whose `manifest.json` lists every collection you need, and download it.

```bash
RUN=<timestamp folder, e.g. 20261105T120807Z>
az storage blob download-batch --account-name <storage-account> --auth-mode login \
  -s qdrant-snapshots --pattern "$RUN/*" -d ./restore
```

### 3. Restore and verify

```bash
pwsh deploy/scripts/Restore-QdrantSnapshot.ps1 \
  -QdrantUrl http://<qdrant-host>:6333 -BackupDirectory ./restore/$RUN
```

Exit code 0 means every listed collection was restored and its exact point count matches the manifest. A non-zero exit names the collection and the mismatch.

If the container cannot start on its share at all, delete and redeploy the container group (dev only; the share content is not trustworthy after corruption), then restore into the empty node. Re-read the `host` output afterwards: ACI does not guarantee the private IP survives a re-creation.

### 4. Smoke a known query

```bash
curl -s -X POST https://<app-host>/api/ask \
  -H "Content-Type: application/json" \
  -d '{"question":"<known-good question with a known citation>"}'
```

### 5. Resume ingest and close the gap

Re-enable the ingest worker, then re-ingest every document added after the backup's timestamp. Without that step those documents stay missing.

```bash
az containerapp update -g <resource-group> -n <ingest-container-app> \
  --min-replicas 0 --max-replicas 5
```

## Rollback

A restore has no rollback. If the chosen run is bad (the restore script fails, or queries are wrong), repeat with the next-older run. If none verifies, rebuild from the source documents.

## Escalation

- No usable backup run exists: rebuild the collection from source via `reindex-cutover.md` (backfill into a fresh collection).
- The restore verifies but documents are missing: they were ingested after the backup. Re-ingest that window.
- This keeps happening: the storage is the cause. Move the environment to `azure-search`, or to Qdrant on supported block storage.
