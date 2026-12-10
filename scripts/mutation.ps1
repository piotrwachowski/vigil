#Requires -Version 7.4
<#
.SYNOPSIS
    Mutation testing (Stryker.NET, MTP runner) on the projects configured with a stryker-config.json in their test
    project. Reports go to artifacts/stryker/<project> (HTML and JSON).
.DESCRIPTION
    The score is computed from the JSON report, not taken from Stryker's exit code alone (a run that produced no score
    must fail the gate): killed and timed-out mutants over all mutants that compiled (survived and not covered count
    against the score). Fails when a report is missing or a score is below the project's agreed threshold
    (MinimumScore below). The domain property test runs 200 sequences per mutant instead of 2,000 (VIGIL_PROPERTY_ITER).
    Mutants in static initializers are untestable with the MTP runner (the initializer runs once per reused
    test host), so those initializers carry a `// Stryker disable once all` comment; the script warns about any
    static mutant that was tested anyway.
.PARAMETER Project
    Only these projects (default: all configured).
.PARAMETER Since
    Mutate only what changed since this commit (for example `main` on a feature branch). The score is partial and is not
    compared with the threshold; a full run is due before a stage closes.
.PARAMETER LogToFile
    Stryker's trace log in the report folder (diagnosing a failed run).
#>
[CmdletBinding()]
param(
    [string[]] $Project,
    [string] $Since,
    [switch] $LogToFile
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot

# Thresholds: enforced here from the JSON report and natively
# (stryker-config.json thresholds.break), because Stryker exits 0 when it finds no test project or produces no score.
# A project without a MinimumScore is report-only.
$configured = [ordered]@{
    'Vigil.Domain' = @{ Tests = 'tests/Vigil.Domain.Tests'; MinimumScore = 85 }
    'Vigil.Orchestration' = @{ Tests = 'tests/Vigil.Orchestration.Tests'; MinimumScore = 90 }
}

$selected = if ($Project) { $Project } else { @($configured.Keys) }
$env:VIGIL_PROPERTY_ITER = '200'
dotnet tool restore | Out-Null
$failures = @()

foreach ($name in $selected) {
    if (-not $configured.Contains($name)) { throw "No mutation configuration for '$name'. Configured: $($configured.Keys -join ', ')." }
    $settings = $configured[$name]
    $output = Join-Path $root "artifacts/stryker/$name"
    Remove-Item $output -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host "==> Mutation testing $name" -ForegroundColor Cyan
    $started = Get-Date
    Push-Location (Join-Path $root $settings.Tests)
    $arguments = @('--output', $output)
    if ($Since) { $arguments += "--since:$Since" }
    if ($LogToFile) { $arguments += '--log-to-file' }
    try { dotnet dotnet-stryker @arguments } finally { Pop-Location }
    $strykerExit = $LASTEXITCODE

    $report = Get-ChildItem $output -Recurse -Filter 'mutation-report.json' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $report) {
        $failures += "$name produced no mutation report (Stryker exit code $strykerExit)."
        continue
    }

    $mutants = (Get-Content $report.FullName -Raw | ConvertFrom-Json -AsHashtable).files.Values | ForEach-Object { $_.mutants }
    $count = @{}
    foreach ($mutant in $mutants) { $count[$mutant.status] = 1 + ($count[$mutant.status] ?? 0) }
    $detected = ($count['Killed'] ?? 0) + ($count['Timeout'] ?? 0)
    $undetected = ($count['Survived'] ?? 0) + ($count['NoCoverage'] ?? 0)
    if ($detected + $undetected -eq 0) {
        $failures += "$name has no mutants that compiled; no score."
        continue
    }

    $score = [math]::Round(100 * $detected / ($detected + $undetected), 1)
    $summary = ($count.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.Value)" }) -join ', '
    Write-Host ("    {0}: score {1}% ({2}); {3:hh\:mm\:ss}; report {4}" -f $name, $score, $summary, ((Get-Date) - $started), (Split-Path $report.FullName)) -ForegroundColor Green
    $static = @($mutants | Where-Object { $_['static'] -eq $true -and $_.status -in 'Killed', 'Timeout', 'Survived', 'NoCoverage' })
    if ($static.Count -gt 0) {
        Write-Host "    $($static.Count) mutant(s) in static initializers were tested; the MTP runner cannot test them reliably (stryker-net#4018). Mark the initializer with // Stryker disable once all." -ForegroundColor Yellow
    }
    if ($Since) {
        Write-Host "    Partial run (changes since $Since): not compared with the threshold." -ForegroundColor Yellow
    }
    elseif ($null -eq $settings.MinimumScore) {
        Write-Host "    Report only: no threshold agreed for $name yet." -ForegroundColor Yellow
    }
    elseif ($score -lt $settings.MinimumScore) {
        $failures += "$name mutation score $score% is below the agreed $($settings.MinimumScore)%."
    }
}

if ($failures) {
    $failures | ForEach-Object { Write-Host $_ -ForegroundColor Red }
    throw 'Mutation testing failed.'
}
Write-Host 'Mutation testing passed.' -ForegroundColor Green
