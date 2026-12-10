#Requires -Version 7.4
<#
.SYNOPSIS
    Vigil quality gate: build (warnings as errors), format check, all tests, frontend lint/build/test.
.DESCRIPTION
    Run before every push (scripts/install-hooks.ps1 installs it as a pre-push hook).
    Never calls a real LLM. The end-to-end smoke test starts the AppHost and needs Docker Desktop.
.PARAMETER SkipEndToEnd
    Skip Vigil.EndToEnd.Tests (no Docker needed). The gate is only green when it runs.
.PARAMETER SkipFrontend
    Skip the web/vigil-ui checks.
#>
[CmdletBinding()]
param(
    [switch] $SkipEndToEnd,
    [switch] $SkipFrontend
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $root 'Vigil.slnx'
$ui = Join-Path $root 'web/vigil-ui'
$gate = [Diagnostics.Stopwatch]::StartNew()

function Invoke-Step {
    param([string] $Name, [scriptblock] $Command)
    Write-Host "==> $Name" -ForegroundColor Cyan
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "Step '$Name' failed with exit code $LASTEXITCODE."
    }
    Write-Host ("    ok ({0:mm\:ss})" -f $sw.Elapsed) -ForegroundColor DarkGray
}

Push-Location $root
try {
    # The repository has no CI/CD: GitHub workflows must never be added.
    Write-Host '==> Repository rules' -ForegroundColor Cyan
    if (Test-Path (Join-Path $root '.github/workflows')) {
        throw '.github/workflows exists. Vigil has no CI/CD; gates run locally (CLAUDE.md).'
    }

    Write-Host '==> Free disk space' -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'Assert-FreeSpace.ps1')

    if (-not $SkipEndToEnd) {
        Invoke-Step 'Docker Desktop running' { docker info --format '{{.ServerVersion}} {{.OSType}}' }
    }

    Invoke-Step 'Restore' { dotnet restore $solution }
    Invoke-Step 'Build (warnings as errors)' { dotnet build $solution --no-restore }
    Invoke-Step 'Format check' { dotnet format $solution --verify-no-changes --no-restore }

    $testProjects = Get-ChildItem (Join-Path $root 'tests') -Filter '*.csproj' -Recurse |
        Where-Object { $_.BaseName -ne 'Vigil.Evals' } |
        Where-Object { -not ($SkipEndToEnd -and $_.BaseName -eq 'Vigil.EndToEnd.Tests') } |
        Sort-Object BaseName

    foreach ($project in $testProjects) {
        # Long-running tests (Category=Long) belong to the full gate.
        Invoke-Step "Test $($project.BaseName)" { dotnet test --project $project.FullName --no-build --filter-not-trait "Category=Long" }
    }

    if (-not $SkipFrontend) {
        Push-Location $ui
        try {
            Invoke-Step 'UI install (npm ci)' { npm ci --no-audit --no-fund }
            Invoke-Step 'UI API client up to date' { npm run api:check }
            Invoke-Step 'UI lint' { npm run lint }
            Invoke-Step 'UI build' { npm run build }
            # Unit tests in Node and component tests in Chromium (Vitest browser mode, MSW, axe).
            Invoke-Step 'UI browser (Playwright Chromium)' { npx playwright install chromium }
            Invoke-Step 'UI test' { npm test }
        }
        finally {
            Pop-Location
        }
    }

    $skipped = @()
    if ($SkipEndToEnd) { $skipped += 'end-to-end' }
    if ($SkipFrontend) { $skipped += 'frontend' }
    $note = if ($skipped) { " (skipped: $($skipped -join ', ') - gate NOT complete)" } else { '' }
    Write-Host ("Quality gate passed in {0:mm\:ss}{1}" -f $gate.Elapsed, $note) -ForegroundColor Green
}
finally {
    Pop-Location
}
