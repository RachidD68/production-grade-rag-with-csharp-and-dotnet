#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Offline checks for deploy/main.bicep: backend default, the dev-only Qdrant guard, and
    image pins. No Azure subscription or login is needed.

.DESCRIPTION
    Runs `bicep snapshot` on each parameter file. A snapshot is evaluated by the ARM template
    engine locally: parameters are bound, conditions and fail() are evaluated, and the
    predicted resources are listed. The script then asserts on that list.

    Cases:
      - prod / staging: deploy Azure AI Search and no Container Instances group.
      - dev: deploys exactly one Container Instances group (Qdrant, pinned image, no
        snapshot sidecar), only because dev.bicepparam sets qdrantOnAciDevOnly = true.
      - tests/prod-qdrant-no-ack.bicepparam: the snapshot must FAIL with the guard message.
      - tests/default-backend.bicepparam (no backend set): Azure AI Search is deployed.
      - Neo4j's Container App image is pinned to an exact tag.
      - prod / staging: every alert rule's description names an existing runbook, the
        site ships its request logs, the reindex schedule is on for the site and off for the
        staging slot. dev: no alert rule and the schedule off.

    Snapshot files are written next to each .bicepparam and deleted afterwards.

.PARAMETER Bicep
    Path to the Bicep CLI. Defaults to `bicep` on PATH, then the copy `az bicep install`
    puts under ~/.azure/bin.

.EXAMPLE
    pwsh deploy/tests/Test-DeployGuards.ps1
#>
[CmdletBinding()]
param(
    [string] $Bicep
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$deployDir = Split-Path -Parent $PSScriptRoot
$expectedQdrantImage = 'qdrant/qdrant:v1.20.0'
$expectedNeo4jImage = 'neo4j:5.26.32-community'

if (-not $Bicep) {
    $onPath = Get-Command bicep -ErrorAction SilentlyContinue
    if ($onPath) {
        $Bicep = $onPath.Source
    }
    else {
        $exe = if ($IsWindows) { 'bicep.exe' } else { 'bicep' }
        $Bicep = Join-Path $HOME ".azure/bin/$exe"
    }
}
if (-not (Test-Path $Bicep)) {
    throw "Bicep CLI not found at '$Bicep'. Install it with 'az bicep install' or pass -Bicep."
}

$failures = [System.Collections.Generic.List[string]]::new()
$passes = 0

function Invoke-Snapshot([string] $paramFile) {
    $output = & $Bicep snapshot $paramFile `
        --subscription-id 00000000-0000-0000-0000-000000000000 `
        --resource-group rg-smartdocs-test `
        --location westeurope 2>&1 | Out-String
    $exitCode = $LASTEXITCODE
    $snapshotFile = [System.IO.Path]::ChangeExtension($paramFile, '.snapshot.json')
    $resources = @()
    if ($exitCode -eq 0 -and (Test-Path $snapshotFile)) {
        $resources = @((Get-Content $snapshotFile -Raw | ConvertFrom-Json).predictedResources)
    }
    if (Test-Path $snapshotFile) {
        Remove-Item $snapshotFile
    }
    [pscustomobject]@{ ExitCode = $exitCode; Output = $output; Resources = $resources }
}

function Assert-That([string] $name, [bool] $condition, [string] $detail = '') {
    if ($condition) {
        $script:passes++
        Write-Host "PASS  $name"
    }
    else {
        $script:failures.Add($name)
        Write-Host "FAIL  $name $detail"
    }
}

function Get-OfType($snapshot, [string] $type) {
    return , @($snapshot.Resources | Where-Object { $_.type -eq $type })
}

function Get-ContainerImages($resource) {
    return , @($resource.properties.containers | ForEach-Object { $_.properties.image })
}

function Get-ContainerAppImages($resource) {
    return , @($resource.properties.template.containers | ForEach-Object { $_.image })
}

function Get-AppSetting($resource, [string] $name) {
    return ($resource.properties.siteConfig.appSettings | Where-Object { $_.name -eq $name } | Select-Object -First 1).value
}

# prod/staging.bicepparam read the API's Entra client id from the pipeline with no default;
# a placeholder GUID stands in for the repository variable here.
if (-not $env:SMARTDOCS_API_CLIENT_ID) {
    $env:SMARTDOCS_API_CLIENT_ID = '00000000-0000-0000-0000-0000000000a1'
}

foreach ($envName in 'prod', 'staging') {
    $snap = Invoke-Snapshot (Join-Path $deployDir "parameters/$envName.bicepparam")
    Assert-That "$envName snapshot succeeds" ($snap.ExitCode -eq 0) $snap.Output
    Assert-That "$envName deploys Azure AI Search" ((Get-OfType $snap 'Microsoft.Search/searchServices').Count -eq 1)
    Assert-That "$envName deploys no Container Instances group" ((Get-OfType $snap 'Microsoft.ContainerInstance/containerGroups').Count -eq 0)
    $neo4j = @(Get-OfType $snap 'Microsoft.App/containerApps' | Where-Object { $_.name -like 'ca-neo4j-*' })
    Assert-That "$envName pins Neo4j to $expectedNeo4jImage" ($neo4j.Count -eq 1 -and (Get-ContainerAppImages $neo4j[0]) -contains $expectedNeo4jImage)

    $queryRules = Get-OfType $snap 'Microsoft.Insights/scheduledQueryRules'
    $metricRules = Get-OfType $snap 'Microsoft.Insights/metricAlerts'
    $rules = @($queryRules) + @($metricRules)
    Assert-That "$envName deploys the six alert rules" ($rules.Count -eq 6) "found $($rules.Count)"
    foreach ($rule in $rules) {
        $runbook = [regex]::Match($rule.properties.description, 'docs/runbooks/[a-z0-9-]+\.md').Value
        $exists = $runbook -and (Test-Path (Join-Path (Split-Path -Parent $deployDir) $runbook))
        Assert-That "$envName $($rule.name) names an existing runbook" $exists "description: $($rule.properties.description)"
    }
    Assert-That "$envName ships the site and slot request logs" ((Get-OfType $snap 'Microsoft.Insights/diagnosticSettings').Count -eq 2)
    $site = @(Get-OfType $snap 'Microsoft.Web/sites')
    $slot = @(Get-OfType $snap 'Microsoft.Web/sites/slots')
    Assert-That "$envName site runs the reindex schedule" ((Get-AppSetting $site[0] 'WEBJOBS_DISABLE_SCHEDULE') -eq '0')
    Assert-That "$envName staging slot never runs the reindex schedule" ((Get-AppSetting $slot[0] 'WEBJOBS_DISABLE_SCHEDULE') -eq '1')
}

$dev = Invoke-Snapshot (Join-Path $deployDir 'parameters/dev.bicepparam')
Assert-That 'dev snapshot succeeds (qdrantOnAciDevOnly = true)' ($dev.ExitCode -eq 0) $dev.Output
$groups = Get-OfType $dev 'Microsoft.ContainerInstance/containerGroups'
Assert-That 'dev deploys exactly one Container Instances group (no snapshot sidecar)' ($groups.Count -eq 1) "found $($groups.Count)"
if ($groups.Count -ge 1) {
    $images = Get-ContainerImages $groups[0]
    Assert-That "dev Qdrant image is $expectedQdrantImage" ($images -contains $expectedQdrantImage) "found $($images -join ', ')"
}
Assert-That 'dev deploys no Azure AI Search' ((Get-OfType $dev 'Microsoft.Search/searchServices').Count -eq 0)
Assert-That 'dev deploys no alert rule' (((Get-OfType $dev 'Microsoft.Insights/scheduledQueryRules').Count + (Get-OfType $dev 'Microsoft.Insights/metricAlerts').Count) -eq 0)
Assert-That 'dev keeps the reindex schedule off' ((Get-AppSetting @(Get-OfType $dev 'Microsoft.Web/sites')[0] 'WEBJOBS_DISABLE_SCHEDULE') -eq '1')

$noAck = Invoke-Snapshot (Join-Path $PSScriptRoot 'prod-qdrant-no-ack.bicepparam')
Assert-That 'prod + qdrant without the dev-only acknowledgement fails' ($noAck.ExitCode -ne 0)
Assert-That 'the failure names the qdrantOnAciDevOnly flag' ($noAck.Output -match 'qdrantOnAciDevOnly')
Assert-That 'no resources predicted for the refused deployment' ($noAck.Resources.Count -eq 0)

$default = Invoke-Snapshot (Join-Path $PSScriptRoot 'default-backend.bicepparam')
Assert-That 'default backend snapshot succeeds' ($default.ExitCode -eq 0) $default.Output
Assert-That 'default backend is Azure AI Search' ((Get-OfType $default 'Microsoft.Search/searchServices').Count -eq 1)
Assert-That 'default backend deploys no Container Instances group' ((Get-OfType $default 'Microsoft.ContainerInstance/containerGroups').Count -eq 0)

Write-Host ''
Write-Host "$passes passed, $($failures.Count) failed"
if ($failures.Count -gt 0) {
    exit 1
}
