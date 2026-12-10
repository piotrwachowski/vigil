#Requires -Version 7.4
<#
.SYNOPSIS
    An investigation driven entirely through the HTTP API, with its events streamed live over SSE.
.DESCRIPTION
    Starts a Temporal dev server, a throwaway PostgreSQL container, Vigil.Worker (scripted models by default, real models
    with -Live) and Vigil.Api (dev identity). Then, as a client would:
      1. POST /api/investigations (twice with the same id: idempotent),
      2. GET /api/investigations/{id}/events: prints each event as it arrives (live SSE),
      3. decides the proposed actions and reviews the report through the API (approve isolation and the IP block, reject
         disabling the account, accept the report),
      4. reconnects with Last-Event-ID to show the stream resumes after the last event it saw,
      5. prints the workspace read model (status, actions, decisions, execution graph).
.PARAMETER Live
    Use real models through any OpenAI-compatible endpoint (-Endpoint, default OpenAI at https://api.openai.com/v1; key from the variable named by -ApiKeyVariable). Costs money.
#>
[CmdletBinding()]
param(
    [switch] $Live,
    [string] $Model = 'gpt-5.4-2026-03-05',
    [string] $Endpoint = 'https://api.openai.com/v1',
    [string] $ApiKeyVariable = 'OPENAI_API_KEY',
    [string] $EmbeddingModel = 'text-embedding-3-large',
    [int] $Port = 7247,
    [int] $ApiPort = 5247,
    [string] $Analyst = 'alice@soc.example'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$address = "127.0.0.1:$Port"
$api = "http://127.0.0.1:$ApiPort"
$id = "demo-api-$(Get-Date -Format 'HHmmss')"
$dbName = "vigil-demo-api-db-$(Get-Date -Format 'HHmmss')"
$dbPassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16))
# The API's dev identity is one configured user (Vigil__Auth__DevUser below); request headers cannot change it.
$headers = @{}

foreach ($tool in 'temporal', 'docker') { if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool is required on PATH." } }
if ($Live -and -not [Environment]::GetEnvironmentVariable($ApiKeyVariable)) { throw "-Live needs the $ApiKeyVariable environment variable (the provider's API key)." }

function Test-Alive {
    try { (Invoke-WebRequest "$api/alive" -SkipHttpErrorCheck -TimeoutSec 2).StatusCode -eq 200 } catch { $false }
}

function Invoke-Api([string] $Method, [string] $Path, $Body = $null) {
    $arguments = @{ Uri = "$api$Path"; Method = $Method; Headers = $headers; SkipHttpErrorCheck = $true; TimeoutSec = 60 }
    if ($null -ne $Body) { $arguments.Body = ($Body | ConvertTo-Json -Depth 5); $arguments.ContentType = 'application/json' }
    $response = Invoke-WebRequest @arguments
    # application/problem+json comes back as bytes (Invoke-WebRequest decodes only text/* and application/json).
    $content = if ($response.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($response.Content) } else { $response.Content }
    [pscustomobject]@{ Status = [int]$response.StatusCode; Body = if ($content) { $content | ConvertFrom-Json } else { $null } }
}

Write-Host '==> Building' -ForegroundColor Cyan
foreach ($project in 'Vigil.MigrationService', 'Vigil.Worker', 'Vigil.Api') {
    dotnet build (Join-Path $root "src/$project/$project.csproj") --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Building $project failed." }
}

$server = Start-Process temporal -ArgumentList 'server', 'start-dev', '--ip', '127.0.0.1', '--port', "$Port", '--ui-port', "$($Port + 1000)", '--log-level', 'error' -PassThru -WindowStyle Hidden
$worker = $null; $apiProcess = $null; $stream = $null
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

    $env:TEMPORAL_ADDRESS = $address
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
        $env:Vigil__Models__Scripted__DelayMs = '150'
    }
    Write-Host '==> Migrations (one-shot job)' -ForegroundColor Cyan
    $migrations = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.MigrationService/bin/Debug/net11.0/Vigil.MigrationService.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.MigrationService/bin/Debug/net11.0') -PassThru -NoNewWindow -Wait
    if ($migrations.ExitCode -ne 0) { throw "Migrating the demo database failed (exit code $($migrations.ExitCode))." }
    Write-Host '==> Worker (publishes the agent catalog)' -ForegroundColor Cyan
    $worker = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.Worker/bin/Debug/net11.0/Vigil.Worker.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.Worker/bin/Debug/net11.0') -PassThru -NoNewWindow
    Start-Sleep -Seconds 6

    Write-Host "==> API at $api (dev identity: $Analyst)" -ForegroundColor Cyan
    $env:ASPNETCORE_URLS = $api
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:Vigil__Auth__Mode = 'Dev'
    $env:Vigil__Auth__DevUser = $Analyst
    $env:Vigil__Auth__DevRoles = 'analyst'
    $apiProcess = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.Api/bin/Debug/net11.0/Vigil.Api.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.Api/bin/Debug/net11.0') -PassThru -NoNewWindow
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Alive)) {
        if ((Get-Date) -gt $deadline) { throw 'The API did not start.' }
        Start-Sleep -Milliseconds 500
    }
    Write-Host "    OpenAPI 3.2 document: $api/openapi/v1.json; agents published: $(@((Invoke-Api GET '/api/agents').Body).Count)" -ForegroundColor DarkGray

    # 1. Idempotent create.
    $body = @{ scenario = 'suspicious-laptop'; id = $id
        alert = 'EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); outbound HTTPS to 203.0.113.7. Earlier: several failed logins for j.doe.' }
    foreach ($attempt in 1, 2) {
        $created = Invoke-Api POST '/api/investigations' $body
        Write-Host "==> POST /api/investigations #${attempt}: $($created.Status) $($created.Body | ConvertTo-Json -Compress)" -ForegroundColor Cyan
    }

    # 2. Live SSE in the background (a curl process prints every event line as it arrives).
    $streamLog = Join-Path ([IO.Path]::GetTempPath()) "$id.sse"
    $stream = Start-Process curl.exe -ArgumentList '-sN', '-H', 'Accept: text/event-stream', "$api/api/investigations/$id/events" `
        -RedirectStandardOutput $streamLog -PassThru -WindowStyle Hidden
    Write-Host "==> Streaming events (live) to $streamLog" -ForegroundColor Cyan

    # 3. Decide and review through the API, printing the stream as it grows.
    $printed = 0
    function Show-Stream {
        # Complete SSE items only (each ends with a blank line); the last chunk may still be arriving.
        $text = (Get-Content $streamLog -Raw -ErrorAction SilentlyContinue) ?? ''
        $items = @($text -replace "`r", '' -split "`n`n")
        for ($i = $script:printed; $i -lt $items.Count - 1; $i++) {
            $fields = @{}
            foreach ($line in $items[$i] -split "`n") { if ($line -match '^(id|event): ?(.*)$') { $fields[$Matches[1]] = $Matches[2] } }
            $type = $fields['event']
            if ($type -and $type -notin 'MODEL_CALL', 'TOOL_CALL_START', 'TOOL_CALL_END', 'CONTEXT_TRANSFERRED', 'ARTIFACT_CREATED', 'heartbeat') {
                Write-Host ("    [{0,5}] {1}" -f $fields['id'], $type) -ForegroundColor DarkGray
            }
        }
        $script:printed = [Math]::Max($script:printed, $items.Count - 1)
    }

    $done = @{}
    $deadline = (Get-Date).AddMinutes(20)
    while ((Get-Date) -lt $deadline) {
        Show-Stream
        $workspace = (Invoke-Api GET "/api/investigations/$id").Body
        if ($workspace -and $workspace.status -in 'closed', 'completed') { break }
        foreach ($task in @($workspace.pending | Where-Object { $_ -and -not $done.ContainsKey($_.id) })) {
            switch ($task.kind) {
                'approval' {
                    $decision = if ($task.summary -like 'disable_account*') { 'reject' } else { 'approve' }
                    $reason = if ($decision -eq 'approve') { 'Contain now.' } else { 'Reset the password and enforce MFA instead.' }
                    $result = Invoke-Api POST "/api/investigations/$id/actions/$($task.id)/decision" @{ decision = $decision; reason = $reason }
                    Write-Host "==> POST .../actions/$($task.id)/decision ($decision): $($result.Status)" -ForegroundColor Green
                }
                'information' {
                    $result = Invoke-Api POST "/api/investigations/$id/questions/$($task.id)/answer" @{ answer = 'No additional context.' }
                    Write-Host "==> POST .../questions/$($task.id)/answer: $($result.Status)" -ForegroundColor Green
                }
                'review' {
                    $result = Invoke-Api POST "/api/investigations/$id/review" @{ verdict = 'accept'; reason = 'Grounded in the evidence.' }
                    Write-Host "==> POST .../review (accept): $($result.Status)" -ForegroundColor Green
                }
            }
            $done[$task.id] = $true
        }
        Start-Sleep -Milliseconds 300
    }
    Start-Sleep -Seconds 1
    Show-Stream
    $duplicate = Invoke-Api POST "/api/investigations/$id/actions/action-1/decision" @{ decision = 'reject'; reason = 'Override.' }
    Write-Host "==> A second decision on action-1: $($duplicate.Status) $($duplicate.Body.title): $($duplicate.Body.detail)" -ForegroundColor Yellow

    # 4. Resume: reconnect after the 10th event.
    $events = @(Get-Content $streamLog | Where-Object { $_ -like 'id: *' }).Count
    $resumed = Invoke-WebRequest "$api/api/investigations/$id/events" -Headers ($headers + @{ Accept = 'text/event-stream'; 'Last-Event-ID' = '10' }) -TimeoutSec 60
    $resumedIds = @($resumed.Content -split "`n" | Where-Object { $_ -like 'id: *' } | ForEach-Object { [long]$_.Substring(4) })
    Write-Host "==> Reconnect with Last-Event-ID: 10 -> $($resumedIds.Count) events, first id $($resumedIds[0]); the live stream had $events" -ForegroundColor Cyan

    # 5. The read model.
    $workspace = (Invoke-Api GET "/api/investigations/$id").Body
    Write-Host ''
    Write-Host ("==> {0}: {1}/{2}, {3} ({4:0.00}), {5} events, {6} model calls" -f $id, $workspace.status, $workspace.disposition,
        $workspace.report.classification, $workspace.report.confidence, $workspace.eventCount, $workspace.counters.modelCalls) -ForegroundColor Green
    foreach ($action in $workspace.actions) { Write-Host ("    {0,-9} {1,-16} {2,-12} {3}" -f $action.id, $action.kind, $action.target, $action.status) }
    foreach ($decision in $workspace.decisions) { Write-Host ("    {0,-11} {1,-9} {2,-12} by {3}: {4}" -f $decision.id, $decision.subject, $decision.decision, $decision.actor, $decision.reason) }
    Write-Host '    Execution graph:'
    foreach ($node in $workspace.graph.nodes) {
        Write-Host ("      {0,-10} {1,-24} {2,-9} {3,3} model calls" -f $node.kind, $node.agent, $node.state, $node.modelCalls)
    }
}
finally {
    foreach ($process in $stream, $apiProcess, $worker) { if ($process -and -not $process.HasExited) { $process.Kill($true) } }
    docker rm -f $dbName 2>$null | Out-Null
    Stop-Process -Id $server.Id -ErrorAction SilentlyContinue
}
