#Requires -Version 7.4
<#
.SYNOPSIS
    UI end-to-end tests: Playwright against the whole stack under Aspire (scripted models).
.DESCRIPTION
    Starts the AppHost in the background (isolated), with the scripted models paced so investigations can be watched and
    the worker can be stopped mid-investigation; waits for the API, worker and UI; runs `npx playwright test` in
    web/vigil-ui against the UI's URL; stops the AppHost even when a test fails. Part of scripts/verify-full.ps1.
.PARAMETER DelayMs
    Milliseconds per scripted model call (Vigil:Models:Scripted:DelayMs).
#>
[CmdletBinding()]
param(
    [int] $DelayMs = 800
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot

function Get-ResourceUrl([string] $Name) {
    $json = aspire describe $Name --format Json --non-interactive --nologo 2>$null | Out-String
    $start = $json.IndexOf('{')
    if ($start -lt 0) { return $null }
    $described = $json.Substring($start) | ConvertFrom-Json
    $resources = if ($described.PSObject.Properties.Name -contains 'resources') { @($described.resources) } else { @($described) }
    $resource = $resources | Where-Object { $_.name -eq $Name -or $_.displayName -eq $Name } | Select-Object -First 1
    if (-not $resource) { return $null }
    $urls = @($resource.urls | ForEach-Object { if ($_ -is [string]) { $_ } else { $_.url } }) | Where-Object { $_ -like 'http*' }
    return $urls | Select-Object -First 1
}

Push-Location $root
$started = $false
try {
    Write-Host "==> Aspire (isolated, scripted models at $DelayMs ms per call)" -ForegroundColor Cyan
    $env:Vigil__Models__Scripted__DelayMs = "$DelayMs"
    aspire start --non-interactive --isolated --nologo
    if ($LASTEXITCODE -ne 0) { throw "aspire start failed with exit code $LASTEXITCODE." }
    $started = $true
    foreach ($resource in 'api', 'worker', 'ui') {
        aspire wait $resource --non-interactive --nologo --timeout 300
        if ($LASTEXITCODE -ne 0) { throw "Resource '$resource' did not become healthy." }
    }

    $ui = Get-ResourceUrl 'ui'
    if (-not $ui) { throw 'Could not find the UI URL (aspire describe ui).' }
    Write-Host "==> Playwright against $ui" -ForegroundColor Cyan
    $env:VIGIL_UI_URL = $ui
    Push-Location (Join-Path $root 'web/vigil-ui')
    try {
        npx playwright test
        if ($LASTEXITCODE -ne 0) { throw "UI end-to-end tests failed with exit code $LASTEXITCODE." }
    }
    finally {
        Pop-Location
    }
    Write-Host 'UI end-to-end tests passed.' -ForegroundColor Green
}
finally {
    if ($started) {
        Write-Host '==> aspire stop' -ForegroundColor Cyan
        aspire stop --non-interactive --nologo | Out-Null
    }
    Remove-Item env:Vigil__Models__Scripted__DelayMs -ErrorAction SilentlyContinue
    Pop-Location
}
