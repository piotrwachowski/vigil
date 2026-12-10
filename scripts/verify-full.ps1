#Requires -Version 7.4
<#
.SYNOPSIS
    Vigil full gate: the quality gate plus long chaos tests, the UI end to end and the full-Docker smoke.
.PARAMETER Evals
    Also run the real-model evaluations in tests/Vigil.Evals (needs configured LLM credentials; costs money).
.PARAMETER RedTeam
    Also run the adaptive red team in tests/Vigil.Evals (real models; costs money up to Vigil:RedTeam:MaxCostUsd).
#>
[CmdletBinding()]
param(
    [switch] $Evals,
    [switch] $RedTeam
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot

& (Join-Path $PSScriptRoot 'verify.ps1')

# Long tests (Category=Long): the crash/resume proof for every k (worker killed after each completed activity), the
# replica tests on worker processes (one of three killed mid-run, the migration job then four workers at once, the rate
# limit across workers) and the load test of 100 investigations at once (its report is written to the test output and
# load-test-report.json).
Write-Host '==> Long tests (Category=Long)' -ForegroundColor Cyan
dotnet test --project (Join-Path $root 'tests/Vigil.Orchestration.Tests/Vigil.Orchestration.Tests.csproj') --no-build --filter-trait 'Category=Long'
if ($LASTEXITCODE -ne 0) { throw "Long tests failed with exit code $LASTEXITCODE." }

# UI end to end: Playwright against the stack under Aspire, including the worker-restart resilience test.
& (Join-Path $PSScriptRoot 'e2e-ui.ps1')

& (Join-Path $PSScriptRoot 'smoke-docker.ps1')

if ($Evals) {
    $evalsProject = Join-Path $root 'tests/Vigil.Evals/Vigil.Evals.csproj'
    if (-not (Test-Path $evalsProject)) {
        throw 'Real-model evaluations were requested, but tests/Vigil.Evals does not exist yet (first suite: Stage 1).'
    }
    Write-Host '==> Real-model evaluations (Vigil.Evals)' -ForegroundColor Cyan
    dotnet test --project $evalsProject --filter-not-trait 'Category=RedTeam'
    if ($LASTEXITCODE -ne 0) { throw "Vigil.Evals failed with exit code $LASTEXITCODE." }
}

if ($RedTeam) {
    Write-Host '==> Adaptive red team (Vigil.Evals, Category=RedTeam)' -ForegroundColor Cyan
    dotnet test --project (Join-Path $root 'tests/Vigil.Evals/Vigil.Evals.csproj') --filter-trait 'Category=RedTeam'
    if ($LASTEXITCODE -ne 0) { throw "The adaptive red team failed with exit code $LASTEXITCODE." }
}

Write-Host 'Full gate passed.' -ForegroundColor Green
