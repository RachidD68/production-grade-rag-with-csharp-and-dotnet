#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Snapshots every Qdrant collection over the REST API, downloads and verifies each
    snapshot, and optionally uploads the set to Azure Blob Storage.

.DESCRIPTION
    For each collection (all of them, or those passed with -Collection):
      1. POST /collections/{c}/snapshots?wait=true   create a snapshot on the server
      2. POST /collections/{c}/points/count          record the exact point count
      3. GET  /collections/{c}/snapshots/{name}      download it over HTTP
      4. compare the file's SHA-256 with the checksum Qdrant reported
      5. DELETE /collections/{c}/snapshots/{name}    free the server's disk (unless
                                                    -KeepServerSnapshot)
    A manifest.json next to the files records collection, snapshot name, checksum, size and
    point count; Restore-QdrantSnapshot.ps1 checks the restored count against it.

    Nothing is read from the server's filesystem, so the script works against any Qdrant
    reachable over HTTP. Any failure stops the script with a non-zero exit code; nothing is
    swallowed. Run it from a host inside the VNet (the dev ACI node has a private IP only).

    The point count is read just after the snapshot; if ingest is running, the two can
    differ, and the restore check will then fail. Pause ingest for a backup you want to
    verify exactly. Everything written after a run is lost on restore: how much that is
    depends on how often you run this script and on your ingest rate, so measure it before
    you quote an RPO.

.PARAMETER QdrantUrl
    REST base URL, e.g. http://10.0.3.4:6333.

.PARAMETER ApiKey
    Value for the `api-key` header, when the server sets QDRANT__SERVICE__API_KEY.

.PARAMETER OutputDirectory
    Local folder. Each run writes to a new <UTC timestamp> sub-folder.

.PARAMETER Collection
    Collections to back up. Default: every collection the server lists.

.PARAMETER StorageAccount
    If set, upload the run folder to <StorageAccount>/<Container>/<timestamp>/ with
    `az storage blob upload-batch --auth-mode login` (needs the Azure CLI, a signed-in
    identity and the Storage Blob Data Contributor role). Retention of the uploaded copies
    is the storage account's lifecycle policy (deploy/modules/storage.bicep).

.PARAMETER Container
    Blob container for -StorageAccount. Default: qdrant-snapshots.

.PARAMETER KeepServerSnapshot
    Leave the snapshot on the Qdrant server after download.

.EXAMPLE
    pwsh deploy/scripts/Backup-QdrantSnapshots.ps1 -QdrantUrl http://localhost:6333 -OutputDirectory ./qdrant-backups
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $QdrantUrl,
    [string] $ApiKey,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [string[]] $Collection,
    [string] $StorageAccount,
    [string] $Container = 'qdrant-snapshots',
    [switch] $KeepServerSnapshot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$base = $QdrantUrl.TrimEnd('/')
$headers = @{}
if ($ApiKey) {
    $headers['api-key'] = $ApiKey
}

function Invoke-Qdrant([string] $method, [string] $path, $body) {
    $request = @{ Method = $method; Uri = "$base$path"; Headers = $headers }
    if ($null -ne $body) {
        $request.Body = ($body | ConvertTo-Json -Depth 10 -Compress)
        $request.ContentType = 'application/json'
    }
    $response = Invoke-RestMethod @request
    if ($response.status -ne 'ok') {
        throw "Qdrant $method $path returned status '$($response.status)'."
    }
    $response.result
}

$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')
$runDir = Join-Path $OutputDirectory $stamp
New-Item -ItemType Directory -Force -Path $runDir | Out-Null

if (-not $Collection) {
    $Collection = @((Invoke-Qdrant GET '/collections' $null).collections | ForEach-Object { $_.name })
}
if ($Collection.Count -eq 0) {
    throw "Qdrant at $base lists no collections; nothing to back up."
}

$manifest = [System.Collections.Generic.List[object]]::new()
$watch = [System.Diagnostics.Stopwatch]::StartNew()

foreach ($name in $Collection) {
    $escaped = [Uri]::EscapeDataString($name)
    $snapshot = Invoke-Qdrant POST "/collections/$escaped/snapshots?wait=true" $null
    $count = (Invoke-Qdrant POST "/collections/$escaped/points/count" @{ exact = $true }).count

    $file = Join-Path $runDir "$name.snapshot"
    $snapEscaped = [Uri]::EscapeDataString($snapshot.name)
    Invoke-WebRequest -Uri "$base/collections/$escaped/snapshots/$snapEscaped" -Headers $headers -OutFile $file

    $hash = (Get-FileHash -Algorithm SHA256 -Path $file).Hash.ToLowerInvariant()
    if ($snapshot.checksum -and $hash -ne $snapshot.checksum.ToLowerInvariant()) {
        throw "Checksum mismatch for '$name': server $($snapshot.checksum), downloaded $hash."
    }

    if (-not $KeepServerSnapshot) {
        Invoke-Qdrant DELETE "/collections/$escaped/snapshots/${snapEscaped}?wait=true" $null | Out-Null
    }

    $manifest.Add([pscustomobject]@{
            collection  = $name
            snapshot    = $snapshot.name
            file        = "$name.snapshot"
            sha256      = $hash
            sizeBytes   = (Get-Item $file).Length
            pointsCount = $count
            createdUtc  = $snapshot.creation_time
        })
    Write-Host "snapshot  $name  points=$count  bytes=$((Get-Item $file).Length)"
}

$manifestPath = Join-Path $runDir 'manifest.json'
$manifest | ConvertTo-Json -Depth 5 -AsArray | Set-Content -Path $manifestPath -Encoding utf8
$watch.Stop()
Write-Host "backup    $($manifest.Count) collection(s) in $([math]::Round($watch.Elapsed.TotalSeconds, 2)) s -> $runDir"

if ($StorageAccount) {
    az storage blob upload-batch --account-name $StorageAccount --auth-mode login `
        --destination $Container --destination-path $stamp --source $runDir --only-show-errors | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Upload to $StorageAccount/$Container/$stamp failed (az exit code $LASTEXITCODE)."
    }
    Write-Host "uploaded  $StorageAccount/$Container/$stamp"
}
