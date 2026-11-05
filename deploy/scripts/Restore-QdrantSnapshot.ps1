#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Restores Qdrant collections from a Backup-QdrantSnapshots.ps1 run folder and verifies
    the exact point count of each against the manifest.

.DESCRIPTION
    For each manifest entry (or only those passed with -Collection):
      1. check the file's SHA-256 against the manifest
      2. POST /collections/{c}/snapshots/upload?priority=snapshot&wait=true
         (multipart upload; creates or replaces the collection from the snapshot)
      3. POST /collections/{c}/points/count with exact = true and compare with the manifest
    Any failure, checksum mismatch or count mismatch stops the script with a non-zero exit
    code. Pause ingest before you run it (docs/runbooks/qdrant-restore.md).

.PARAMETER QdrantUrl
    REST base URL, e.g. http://10.0.3.4:6333.

.PARAMETER ApiKey
    Value for the `api-key` header, when the server sets QDRANT__SERVICE__API_KEY.

.PARAMETER BackupDirectory
    A run folder written by Backup-QdrantSnapshots.ps1 (it holds manifest.json).

.PARAMETER Collection
    Restore only these collections. Default: every collection in the manifest.

.EXAMPLE
    pwsh deploy/scripts/Restore-QdrantSnapshot.ps1 -QdrantUrl http://localhost:6333 -BackupDirectory ./qdrant-backups/20261105T101500Z
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $QdrantUrl,
    [string] $ApiKey,
    [Parameter(Mandatory)] [string] $BackupDirectory,
    [string[]] $Collection
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$base = $QdrantUrl.TrimEnd('/')
$headers = @{}
if ($ApiKey) {
    $headers['api-key'] = $ApiKey
}

$manifestPath = Join-Path $BackupDirectory 'manifest.json'
if (-not (Test-Path $manifestPath)) {
    throw "No manifest.json in '$BackupDirectory'."
}
$entries = @(Get-Content $manifestPath -Raw | ConvertFrom-Json)
if ($Collection) {
    $entries = @($entries | Where-Object { $Collection -contains $_.collection })
}
if ($entries.Count -eq 0) {
    throw 'Nothing to restore: the manifest has no matching collection.'
}

$watch = [System.Diagnostics.Stopwatch]::StartNew()
foreach ($entry in $entries) {
    $file = Join-Path $BackupDirectory $entry.file
    $hash = (Get-FileHash -Algorithm SHA256 -Path $file).Hash.ToLowerInvariant()
    if ($hash -ne $entry.sha256) {
        throw "Checksum mismatch for '$($entry.collection)': manifest $($entry.sha256), file $hash."
    }

    $escaped = [Uri]::EscapeDataString($entry.collection)
    $upload = Invoke-RestMethod -Method Post -Headers $headers `
        -Uri "$base/collections/$escaped/snapshots/upload?priority=snapshot&wait=true" `
        -Form @{ snapshot = Get-Item $file }
    if ($upload.status -ne 'ok') {
        throw "Restore of '$($entry.collection)' returned status '$($upload.status)'."
    }

    $count = (Invoke-RestMethod -Method Post -Headers $headers -ContentType 'application/json' `
            -Uri "$base/collections/$escaped/points/count" -Body '{"exact":true}').result.count
    if ($count -ne $entry.pointsCount) {
        throw "Point count mismatch for '$($entry.collection)': manifest $($entry.pointsCount), restored $count."
    }
    Write-Host "restored  $($entry.collection)  points=$count"
}
$watch.Stop()
Write-Host "restore   $($entries.Count) collection(s) in $([math]::Round($watch.Elapsed.TotalSeconds, 2)) s, counts match the manifest"
