#Requires -Version 7.4
<#
.SYNOPSIS
    Live demo of the durable-agent proof: start an investigation, kill the worker mid-run, restart it, and show that the
    investigation finishes without repeating a single model call.
.DESCRIPTION
    Starts a Temporal dev server (Temporal CLI, with UI) and a throwaway PostgreSQL container (the worker's stores must
    outlive the killed process, as in production), runs Vigil.Worker with the scripted model slowed down so the
    audience can follow it in the Temporal UI, kills the worker process tree partway through the specialists' work,
    waits (Enter, or -NoPause), restarts the worker and prints the result plus which worker process made which model calls.
.PARAMETER KillAfterSeconds
    When to kill the worker after the investigation starts (default: mid-way through the threat_intel specialist).
.PARAMETER NoPause
    Do not wait for Enter before restarting the worker.
#>
[CmdletBinding()]
param(
    [int] $KillAfterSeconds = 9,
    [int] $ModelDelayMs = 2000,
    [int] $Port = 7244,
    [int] $UiPort = 8244,
    [switch] $NoPause
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$address = "localhost:$Port"
$taskQueue = 'vigil-investigations'
$id = "demo-$(Get-Date -Format 'HHmmss')"
$spyFile = Join-Path ([IO.Path]::GetTempPath()) "vigil-demo-$id.jsonl"

if (-not (Get-Command temporal -ErrorAction SilentlyContinue)) {
    throw 'The Temporal CLI (temporal) is required on PATH for this demo.'
}
if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    throw 'Docker (Docker Desktop) is required for the demo database.'
}
$dbName = "vigil-demo-db-$id"
$dbPassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16))

function Start-Worker {
    $env:TEMPORAL_ADDRESS = $address
    $env:Vigil__Models__Mode = 'Scripted'
    $env:ConnectionStrings__vigildb = $connectionString
    $env:Vigil__Models__Scripted__DelayMs = "$ModelDelayMs"
    $env:Vigil__Models__Scripted__SpyFile = $spyFile
    $env:Logging__LogLevel__Default = 'Warning'
    $process = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.Worker/bin/Debug/net11.0/Vigil.Worker.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.Worker/bin/Debug/net11.0') -PassThru -NoNewWindow
    Write-Host "    worker started (pid $($process.Id))" -ForegroundColor DarkGray
    return $process
}

Write-Host '==> Building the migration job and the worker' -ForegroundColor Cyan
foreach ($project in 'Vigil.MigrationService', 'Vigil.Worker') {
    dotnet build (Join-Path $root "src/$project/$project.csproj") --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Building $project failed." }
}

Write-Host "==> Temporal dev server on $address, UI http://localhost:$UiPort" -ForegroundColor Cyan
$server = Start-Process temporal -ArgumentList 'server', 'start-dev', '--port', "$Port", '--ui-port', "$UiPort", '--log-level', 'error' -PassThru -WindowStyle Hidden
$worker = $null
try {
    Write-Host '==> PostgreSQL (throwaway container, loopback only)' -ForegroundColor Cyan
    docker run -d --rm --name $dbName -e POSTGRES_PASSWORD=$dbPassword -e POSTGRES_DB=vigildb -p 127.0.0.1::5432 pgvector/pgvector:0.8.7-pg18 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not start the demo database.' }
    $dbPort = (docker port $dbName 5432/tcp | Select-Object -First 1).Split(':')[-1]
    $connectionString = "Host=127.0.0.1;Port=$dbPort;Database=vigildb;Username=postgres;Password=$dbPassword"
    $deadline = (Get-Date).AddSeconds(60)
    while (-not ((docker exec $dbName pg_isready -U postgres -d vigildb 2>$null) -match 'accepting')) {
        if ((Get-Date) -gt $deadline) { throw 'The demo database did not become ready.' }
        Start-Sleep -Milliseconds 500
    }
    Write-Host '==> Migrations (one-shot job)' -ForegroundColor Cyan
    $env:ConnectionStrings__vigildb = $connectionString
    $migrations = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.MigrationService/bin/Debug/net11.0/Vigil.MigrationService.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.MigrationService/bin/Debug/net11.0') -PassThru -NoNewWindow -Wait
    if ($migrations.ExitCode -ne 0) { throw "Migrating the demo database failed (exit code $($migrations.ExitCode))." }
    $worker = Start-Worker
    Start-Sleep -Seconds 4

    $input = @{
        InvestigationId = $id
        Scenario = 'suspicious-laptop'
        Alert = 'EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7; outbound connection to 203.0.113.7.'
    } | ConvertTo-Json -Compress
    Write-Host "==> Starting investigation $id (watch it at http://localhost:$UiPort/namespaces/default/workflows/$id)" -ForegroundColor Cyan
    temporal workflow start --address $address --type InvestigationWorkflow --task-queue $taskQueue --workflow-id $id --input $input | Out-Null

    Start-Sleep -Seconds $KillAfterSeconds
    Write-Host "==> Killing the worker (pid $($worker.Id)) mid-investigation" -ForegroundColor Red
    $worker.Kill($true)
    $worker.WaitForExit()
    $firstPid = $worker.Id
    $worker = $null

    Write-Host '    No worker is running. The investigation is paused in Temporal: nothing is lost.' -ForegroundColor Yellow
    if (-not $NoPause) { Read-Host 'Press Enter to start a new worker' | Out-Null }

    $worker = Start-Worker
    Write-Host '==> Waiting for the result' -ForegroundColor Cyan
    # The manager proposes containment and the report awaits review: a default analyst approves and accepts.
    & (Join-Path $PSScriptRoot 'Complete-Investigation.ps1') -Address $address -WorkflowId $id
    $result = temporal workflow result --address $address --workflow-id $id --output json | ConvertFrom-Json
    Write-Host ''
    $report = $result.result.Report
    if ($report) {
        Write-Host ("Report: {0} (confidence {1:0.00}), key evidence {2}" -f $report.Classification, $report.Confidence, ($report.KeyEvidence -join ', ')) -ForegroundColor Green
        Write-Host $report.Summary
    }
    else {
        Write-Host "No report was submitted: $($result.result.Summary)" -ForegroundColor Red
    }

    $calls = Get-Content $spyFile | ConvertFrom-Json
    Write-Host ''
    Write-Host '==> Model calls by worker process' -ForegroundColor Cyan
    $calls | Group-Object ProcessId | ForEach-Object {
        $label = if ([int]$_.Name -eq $firstPid) { 'killed worker   ' } else { 'restarted worker' }
        Write-Host ("    {0} (pid {1}): {2} call(s): {3}" -f $label, $_.Name, $_.Count, (($_.Group | ForEach-Object { "$($_.Agent)#$($_.Turn)" }) -join ', '))
    }
    $duplicates = @($calls | Group-Object WorkflowId, ActivityId | Where-Object { $_.Count -gt 1 })
    Write-Host ("    total: {0} model calls, {1} repeated" -f @($calls).Count, $duplicates.Count) -ForegroundColor $(if ($duplicates.Count -eq 0) { 'Green' } else { 'Red' })
}
finally {
    if ($worker) { $worker.Kill($true) }
    Stop-Process -Id $server.Id -ErrorAction SilentlyContinue
    docker rm -f $dbName 2>$null | Out-Null
    Remove-Item $spyFile -ErrorAction SilentlyContinue
}
