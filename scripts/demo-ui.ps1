#Requires -Version 7.4
<#
.SYNOPSIS
    The whole product in a browser. Runs the stack (Temporal dev server, a throwaway PostgreSQL,
    Vigil.Worker, Vigil.Api, the Vite UI) and keeps it up for an analyst: start an investigation, watch the agents,
    approve containment, review the report, then replay it and inspect what each agent was given.
.DESCRIPTION
    Scripted models by default (paced, so the investigation can be watched); real models with -Live (GPT-5 through the
    OpenAI-compatible endpoint given by -Endpoint, key from the variable named by -ApiKeyVariable; costs money). Stops everything after -Minutes, or on Ctrl+C.
.PARAMETER Minutes
    How long the stack stays up.
#>
[CmdletBinding()]
param(
    [switch] $Live,
    [string] $Model = 'gpt-5.4-2026-03-05',
    [string] $Endpoint = 'https://api.openai.com/v1',
    [string] $ApiKeyVariable = 'OPENAI_API_KEY',
    [string] $EmbeddingModel = 'text-embedding-3-large',
    [int] $Minutes = 30,
    [int] $Port = 7249,
    [int] $ApiPort = 5249,
    [int] $UiPort = 5250
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$api = "http://127.0.0.1:$ApiPort"
$ui = "http://127.0.0.1:$UiPort"
$stamp = Get-Date -Format 'HHmmss'
$dbName = "vigil-demo-ui-db-$stamp"
$dbPassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16))

foreach ($tool in 'temporal', 'docker', 'node') { if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool is required on PATH." } }
if ($Live -and -not [Environment]::GetEnvironmentVariable($ApiKeyVariable)) { throw "-Live needs the $ApiKeyVariable environment variable (the provider's API key)." }

function Wait-Http([string] $Url, [string] $What) {
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline) {
        try { if ((Invoke-WebRequest $Url -SkipHttpErrorCheck -TimeoutSec 2).StatusCode -eq 200) { return } } catch { }
        Start-Sleep -Milliseconds 500
    }
    throw "$What did not start."
}

Write-Host '==> Building' -ForegroundColor Cyan
foreach ($project in 'Vigil.MigrationService', 'Vigil.Worker', 'Vigil.Api') {
    dotnet build (Join-Path $root "src/$project/$project.csproj") --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Building $project failed." }
}

$server = Start-Process temporal -ArgumentList 'server', 'start-dev', '--ip', '127.0.0.1', '--port', "$Port", '--ui-port', "$($Port + 1000)", '--log-level', 'error' -PassThru -WindowStyle Hidden
$worker = $null; $apiProcess = $null; $vite = $null
try {
    Write-Host '==> PostgreSQL (throwaway container, loopback only)' -ForegroundColor Cyan
    docker run -d --rm --name $dbName -e POSTGRES_PASSWORD=$dbPassword -e POSTGRES_DB=vigildb -p 127.0.0.1::5432 pgvector/pgvector:0.8.7-pg18 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not start the demo database.' }
    $dbPort = (docker port $dbName 5432/tcp | Select-Object -First 1).Split(':')[-1]
    $env:ConnectionStrings__vigildb = "Host=127.0.0.1;Port=$dbPort;Database=vigildb;Username=postgres;Password=$dbPassword"
    $deadline = (Get-Date).AddSeconds(60)
    while (-not ((docker exec $dbName pg_isready -U postgres -d vigildb 2>$null) -match 'accepting')) {
        if ((Get-Date) -gt $deadline) { throw 'The demo database did not become ready.' }
        Start-Sleep -Milliseconds 500
    }

    $env:TEMPORAL_ADDRESS = "127.0.0.1:$Port"
    $env:Logging__LogLevel__Default = 'Warning'
    if ($Live) {
        $env:Vigil__Models__Mode = 'Live'
        $env:Vigil__Models__RateLimit__CallsPerSecond = '3.9'      # from the OpenAI account's gpt-5.4 limits
        $env:Vigil__Models__RateLimit__MaxConcurrentCalls = '8'
        $env:Vigil__Models__Providers__main__Endpoint = $Endpoint
        $env:Vigil__Models__Providers__main__ApiKeyEnvironmentVariable = $ApiKeyVariable
        foreach ($alias in 'manager', 'specialist', 'subagent') { Set-Item "env:Vigil__Models__Aliases__$alias" "main:$Model" }
        $env:Vigil__Models__Embeddings = "main:$EmbeddingModel"
    }
    else {
        $env:Vigil__Models__Mode = 'Scripted'
        $env:Vigil__Models__Scripted__DelayMs = '600'
    }
    Write-Host '==> Migrations (one-shot job)' -ForegroundColor Cyan
    $migrations = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.MigrationService/bin/Debug/net11.0/Vigil.MigrationService.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.MigrationService/bin/Debug/net11.0') -PassThru -NoNewWindow -Wait
    if ($migrations.ExitCode -ne 0) { throw "Migrating the demo database failed (exit code $($migrations.ExitCode))." }
    Write-Host "==> Worker ($(if ($Live) { "live: $Model" } else { 'scripted models' }))" -ForegroundColor Cyan
    $worker = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.Worker/bin/Debug/net11.0/Vigil.Worker.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.Worker/bin/Debug/net11.0') -PassThru -NoNewWindow

    Write-Host "==> API at $api (development identity)" -ForegroundColor Cyan
    $env:ASPNETCORE_URLS = $api
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:Vigil__Auth__Mode = 'Dev'
    $apiProcess = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.Api/bin/Debug/net11.0/Vigil.Api.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.Api/bin/Debug/net11.0') -PassThru -NoNewWindow
    Wait-Http "$api/alive" 'The API'

    Write-Host "==> UI at $ui" -ForegroundColor Cyan
    $env:API_HTTP = $api
    $uiDir = Join-Path $root 'web/vigil-ui'
    $viteLog = Join-Path ([IO.Path]::GetTempPath()) "vigil-demo-ui-vite-$stamp.log"
    # node + Vite's own entry point: npx is a .cmd shim on Windows, which Start-Process does not run reliably.
    $vite = Start-Process node -ArgumentList (Join-Path $uiDir 'node_modules/vite/bin/vite.js'), '--port', "$UiPort", '--strictPort', '--host', '127.0.0.1' `
        -WorkingDirectory $uiDir -PassThru -WindowStyle Hidden -RedirectStandardOutput $viteLog -RedirectStandardError "$viteLog.err"
    try { Wait-Http "$ui/" 'The UI' } catch { Get-Content $viteLog, "$viteLog.err" -ErrorAction SilentlyContinue | Select-Object -Last 20 | Write-Host; throw }

    Write-Host ''
    Write-Host "Open $ui : New investigation, watch the agents, decide, review; then Replay and the Context tab." -ForegroundColor Green
    Write-Host "The stack stops in $Minutes minutes (or Ctrl+C)." -ForegroundColor DarkGray
    Start-Sleep -Seconds ($Minutes * 60)
}
finally {
    Write-Host '==> Stopping' -ForegroundColor Cyan
    foreach ($process in $vite, $apiProcess, $worker) { if ($process -and -not $process.HasExited) { $process.Kill($true) } }
    docker rm -f $dbName 2>$null | Out-Null
    Stop-Process -Id $server.Id -ErrorAction SilentlyContinue
}
