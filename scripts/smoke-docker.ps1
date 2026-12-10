#Requires -Version 7.4
<#
.SYNOPSIS
    Full-Docker smoke: `aspire deploy` runs every service as a container in Docker Desktop, with several worker and API
    replicas; the API answers /health with 200, the workers poll their task queue, investigations started through every
    API replica close although a worker container is killed mid-run, and `aspire destroy` leaves no containers behind.
.DESCRIPTION
    Part of scripts/verify-full.ps1. Destroys the deployment even when a check fails.
.PARAMETER WorkerReplicas
    Worker containers (Vigil:Deploy:Replicas:worker). One of them is killed mid-run when there are at least two.
.PARAMETER ApiReplicas
    API containers (Vigil:Deploy:Replicas:api).
.PARAMETER Investigations
    Investigations started across the API replicas for the replica check.
#>
[CmdletBinding()]
param(
    [int] $TimeoutSeconds = 180,
    [int] $WorkerReplicas = 3,
    [int] $ApiReplicas = 2,
    [int] $Investigations = 6
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$taskQueue = 'vigil-investigations'   # Vigil.Contracts.TaskQueues.Investigations
$projectPrefix = 'aspire-vigil-'      # Compose project: Docker Compose environment "vigil" + AppHost path hash

function Get-VigilContainer {
    param([string] $Service, [switch] $Running)
    $filter = if ($Service) { @('--filter', "label=com.docker.compose.service=$Service") } else { @() }
    $all = @(if (-not $Running) { '-a' })
    docker ps @all @filter --format '{{.Names}}|{{.Label "com.docker.compose.project"}}' |
        Where-Object { $_ -and ($_.Split('|')[1]).StartsWith($projectPrefix) } |
        ForEach-Object { $_.Split('|')[0] }
}

function Wait-Until {
    param([string] $What, [scriptblock] $Condition)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (& $Condition) {
            Write-Host "    ok: $What" -ForegroundColor DarkGray
            return
        }
        Start-Sleep -Seconds 2
    }
    throw "Timed out after $TimeoutSeconds s waiting for: $What"
}

function Get-DeployImageTag {
    # Every `aspire deploy` tags the service images as <resource>:aspire-deploy-<timestamp>.
    docker images --format '{{.Repository}}:{{.Tag}}' | Where-Object { $_ -match '^(api|worker|migrations):aspire-deploy-\d+$' }
}

Push-Location $root
$deployed = $false
$tagsBefore = @(Get-DeployImageTag)
try {
    # Deploy builds two images (~0.5 GB each) inside Docker's disk image.
    & (Join-Path $PSScriptRoot 'Assert-FreeSpace.ps1') -MinimumGB 5

    if (Get-VigilContainer) {
        throw "Vigil containers already exist (run 'aspire destroy --yes' first): $((Get-VigilContainer) -join ', ')"
    }

    Write-Host "==> aspire deploy (Docker Compose; $WorkerReplicas worker and $ApiReplicas API replicas)" -ForegroundColor Cyan
    $deployed = $true
    # AppHost settings for this deployment: replicas, and scripted models slow enough that a worker dies mid-run.
    $env:Vigil__Deploy__Replicas__worker = "$WorkerReplicas"
    $env:Vigil__Deploy__Replicas__api = "$ApiReplicas"
    $env:Vigil__Models__Scripted__DelayMs = '300'
    aspire deploy --non-interactive --nologo
    if ($LASTEXITCODE -ne 0) { throw "aspire deploy failed with exit code $LASTEXITCODE." }

    # Published ports must be loopback-only (AppHost LoopbackPorts): the Temporal UI and the API are unauthenticated.
    $exposed = @(Get-VigilContainer | ForEach-Object { docker port $_ } | Where-Object { $_ -and $_ -notmatch '-> 127\.0\.0\.1:\d+$' })
    if ($exposed.Count -gt 0) { throw "Ports published beyond loopback: $($exposed -join ', ')" }
    Write-Host '    ok: all published ports bound to 127.0.0.1' -ForegroundColor DarkGray

    $api = Get-VigilContainer -Service 'api' | Select-Object -First 1
    $temporal = Get-VigilContainer -Service 'temporal' | Select-Object -First 1
    if (-not $api -or -not $temporal) { throw 'api or temporal container not found after deploy.' }
    # Temporal (gRPC and its unauthenticated Web UI) is not published at all by default.
    $temporalPorts = @(docker port $temporal | Where-Object { $_ })
    if ($temporalPorts.Count -gt 0) { throw "Temporal publishes ports: $($temporalPorts -join ', ')" }
    Write-Host '    ok: Temporal publishes no port (headless)' -ForegroundColor DarkGray
    # The dashboard is the released image at the pinned Aspire version, not the mutable nightly tag.
    $dashboard = Get-VigilContainer -Service 'vigil-dashboard' | Select-Object -First 1
    $dashboardImage = if ($dashboard) { docker inspect --format '{{.Config.Image}}' $dashboard } else { '<no dashboard container>' }
    if ($dashboardImage -ne 'mcr.microsoft.com/aspire/dashboard:17.0.0') { throw "The dashboard runs '$dashboardImage', not mcr.microsoft.com/aspire/dashboard:17.0.0." }
    Write-Host "    ok: dashboard image $dashboardImage" -ForegroundColor DarkGray

    # Compose starts the migration job once PostgreSQL is healthy, and the worker and API only after the job completed.
    foreach ($service in 'postgres', 'temporal') {
        $container = Get-VigilContainer -Service $service | Select-Object -First 1
        Wait-Until "$service reports healthy" { (docker inspect --format '{{.State.Health.Status}}' $container) -eq 'healthy' }
    }
    $migrations = Get-VigilContainer -Service 'migrations' | Select-Object -First 1
    if (-not $migrations) { throw 'migrations container not found after deploy.' }
    Wait-Until 'the migration job exited' { (docker inspect --format '{{.State.Status}}' $migrations) -eq 'exited' }
    $job = docker inspect --format '{{.State.ExitCode}} {{.RestartCount}} {{.HostConfig.RestartPolicy.Name}}' $migrations
    if ($job -notmatch '^0 0 (no)?$') { throw "The migration job did not run once and succeed (exit code, restarts, restart policy): $job" }
    Write-Host '    ok: the migration job ran once and exited 0' -ForegroundColor DarkGray

    # IPv4 loopback on purpose: 'localhost' resolves to ::1 first and Docker Desktop's IPv6 forward can hang.
    $apiPort = (docker port $api 8080/tcp | Select-Object -First 1).Split(':')[-1]
    $apiUrl = "http://127.0.0.1:$apiPort"
    Write-Host "==> API at $apiUrl" -ForegroundColor Cyan

    Wait-Until 'API /health returns 200' {
        try { (Invoke-WebRequest "$apiUrl/health" -SkipHttpErrorCheck -TimeoutSec 5).StatusCode -eq 200 } catch { $false }
    }

    Wait-Until 'API serves the built UI at /' {
        try { (Invoke-WebRequest "$apiUrl/" -SkipHttpErrorCheck -TimeoutSec 5).Content -match '<title>Vigil</title>' } catch { $false }
    }

    Wait-Until "worker polls task queue '$taskQueue'" {
        $json = docker exec $temporal temporal task-queue describe --task-queue $taskQueue --task-queue-type activity --output json 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $json) { return $false }
        $description = ($json | Out-String) | ConvertFrom-Json
        $null -ne $description.pollers -and @($description.pollers).Count -gt 0
    }

    # Browser security headers and host filtering on the deployed API.
    $page = Invoke-WebRequest "$apiUrl/" -SkipHttpErrorCheck -TimeoutSec 5
    foreach ($header in 'Content-Security-Policy', 'X-Content-Type-Options', 'Referrer-Policy') {
        if (-not $page.Headers[$header]) { throw "The API does not send $header." }
    }
    $rebound = Invoke-WebRequest "$apiUrl/health" -Headers @{ Host = 'attacker.example' } -SkipHttpErrorCheck -TimeoutSec 5
    if ($rebound.StatusCode -ne 400) { throw "A request for another host name returned $($rebound.StatusCode), not 400." }
    Write-Host '    ok: security headers sent; a foreign Host header is refused (400)' -ForegroundColor DarkGray

    # End to end through the containerized API (one fixed local identity): create, review, follow the read model, replay
    # the event stream. Outside development a report always waits for the analyst, so the smoke test accepts it.
    $id = "smoke-$(Get-Date -Format 'HHmmss')"
    $create = @{ scenario = 'benign-admin-script'; id = $id
        alert = 'EDR: powershell.exe with an encoded command on WS-ADMIN-3 (user it.admin); outbound HTTPS to 192.0.2.80.' } | ConvertTo-Json
    $created = Invoke-WebRequest "$apiUrl/api/investigations" -Method Post -Body $create -ContentType 'application/json' -SkipHttpErrorCheck -TimeoutSec 60
    if ($created.StatusCode -ne 201) { throw "Creating an investigation returned $($created.StatusCode): $($created.Content)" }
    Write-Host "    ok: created $id (201)" -ForegroundColor DarkGray

    Wait-Until "investigation $id awaits the analyst's review (read model)" {
        try { (Invoke-RestMethod "$apiUrl/api/investigations/$id" -TimeoutSec 5).status -eq 'awaiting_review' } catch { $false }
    }
    $review = @{ verdict = 'accept'; reason = 'Smoke test: the report stands.' } | ConvertTo-Json
    $reviewed = Invoke-WebRequest "$apiUrl/api/investigations/$id/review" -Method Post -Body $review -ContentType 'application/json' `
        -Headers @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() } -SkipHttpErrorCheck -TimeoutSec 60
    if ($reviewed.StatusCode -ne 200) { throw "Accepting the report returned $($reviewed.StatusCode): $($reviewed.Content)" }
    Wait-Until "investigation $id closes (read model)" {
        try { (Invoke-RestMethod "$apiUrl/api/investigations/$id" -TimeoutSec 5).status -eq 'closed' } catch { $false }
    }

    $stream = Invoke-WebRequest "$apiUrl/api/investigations/$id/events?fromSeq=0" -Headers @{ Accept = 'text/event-stream' } -TimeoutSec 60
    $types = @($stream.Content -split "`n" | Where-Object { $_ -like 'event: *' } | ForEach-Object { $_.Substring(7).Trim() })
    if ($types.Count -lt 10 -or $types[0] -ne 'INVESTIGATION_STARTED' -or $types[-1] -ne 'INVESTIGATION_COMPLETED') {
        throw "The event stream replay is incomplete: $($types.Count) events, first '$($types | Select-Object -First 1)', last '$($types | Select-Object -Last 1)'."
    }
    Write-Host "    ok: SSE replay of $($types.Count) events, INVESTIGATION_STARTED … INVESTIGATION_COMPLETED" -ForegroundColor DarkGray

    # Replicas: identical worker and API containers share the work; losing a worker mid-run loses nothing.
    Write-Host "==> Replicas ($WorkerReplicas workers, $ApiReplicas APIs)" -ForegroundColor Cyan
    $workers = @(Get-VigilContainer -Service 'worker' -Running)
    $apis = @(Get-VigilContainer -Service 'api' -Running)
    if ($workers.Count -ne $WorkerReplicas -or $apis.Count -ne $ApiReplicas) {
        throw "Expected $WorkerReplicas worker and $ApiReplicas API containers, found $($workers.Count) and $($apis.Count)."
    }
    $identityOf = @{}
    foreach ($worker in $workers) { $identityOf[$worker] = "@$(docker inspect --format '{{.Config.Hostname}}' $worker)" }
    Wait-Until "all $WorkerReplicas workers poll '$taskQueue'" {
        $json = docker exec $temporal temporal task-queue describe --task-queue $taskQueue --task-queue-type workflow --output json 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $json) { return $false }
        $pollers = @((($json | Out-String) | ConvertFrom-Json).pollers | Where-Object { $_ } | ForEach-Object { $_.identity })
        @($identityOf.Values | Where-Object { $suffix = $_; -not ($pollers | Where-Object { $_.EndsWith($suffix) }) }).Count -eq 0
    }
    $urls = @($apis | ForEach-Object { "http://127.0.0.1:$((docker port $_ 8080/tcp | Select-Object -First 1).Split(':')[-1])" })
    foreach ($url in $urls) {
        Wait-Until "API replica $url answers /health" { try { (Invoke-WebRequest "$url/health" -SkipHttpErrorCheck -TimeoutSec 5).StatusCode -eq 200 } catch { $false } }
    }

    # Investigation i is started on API replica i and reviewed and replayed on the next one.
    $stamp = Get-Date -Format 'HHmmss'
    $runs = @(0..($Investigations - 1) | ForEach-Object {
            [pscustomobject]@{ Id = "smoke-r$stamp-$_"; Start = $urls[$_ % $urls.Count]; Other = $urls[($_ + 1) % $urls.Count] }
        })
    foreach ($run in $runs) {
        $body = @{ scenario = 'benign-admin-script'; id = $run.Id
            alert = 'EDR: powershell.exe with an encoded command on WS-ADMIN-3 (user it.admin); outbound HTTPS to 192.0.2.80.' } | ConvertTo-Json
        $started = Invoke-WebRequest "$($run.Start)/api/investigations" -Method Post -Body $body -ContentType 'application/json' -SkipHttpErrorCheck -TimeoutSec 60
        if ($started.StatusCode -ne 201) { throw "Creating $($run.Id) on $($run.Start) returned $($started.StatusCode): $($started.Content)" }
    }
    Write-Host "    ok: started $Investigations investigations across $($urls.Count) API replicas" -ForegroundColor DarkGray

    $victim = $null
    if ($workers.Count -ge 2) {
        Wait-Until 'the investigations are under way (model calls on the read model)' {
            $calls = 0
            foreach ($run in $runs) { try { $calls += (Invoke-RestMethod "$($run.Other)/api/investigations/$($run.Id)" -TimeoutSec 5).counters.modelCalls } catch { } }
            $calls -ge 3 * $Investigations
        }
        $victim = $workers[0]
        docker kill $victim | Out-Null
        $open = @($runs | Where-Object { (Invoke-RestMethod "$($_.Other)/api/investigations/$($_.Id)" -TimeoutSec 5).status -notin 'awaiting_review', 'closed' }).Count
        if ($open -eq 0) { throw 'Every investigation was already done when the worker was killed; the kill proves nothing.' }
        Write-Host "    ok: killed worker $victim with $open of $Investigations investigations still running" -ForegroundColor DarkGray
    }

    foreach ($run in $runs) {
        Wait-Until "$($run.Id) awaits the review (on $($run.Other))" {
            try { (Invoke-RestMethod "$($run.Other)/api/investigations/$($run.Id)" -TimeoutSec 5).status -eq 'awaiting_review' } catch { $false }
        }
        $accept = @{ verdict = 'accept'; reason = 'Smoke test: the report stands.' } | ConvertTo-Json
        $accepted = Invoke-WebRequest "$($run.Other)/api/investigations/$($run.Id)/review" -Method Post -Body $accept -ContentType 'application/json' `
            -Headers @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() } -SkipHttpErrorCheck -TimeoutSec 60
        if ($accepted.StatusCode -ne 200) { throw "Accepting $($run.Id) returned $($accepted.StatusCode): $($accepted.Content)" }
    }
    foreach ($run in $runs) {
        Wait-Until "$($run.Id) closes accepted (on $($run.Start))" {
            try { $p = Invoke-RestMethod "$($run.Start)/api/investigations/$($run.Id)" -TimeoutSec 5; $p.status -eq 'closed' -and $p.disposition -eq 'Accepted' } catch { $false }
        }
        $replay = Invoke-WebRequest "$($run.Other)/api/investigations/$($run.Id)/events?fromSeq=0" -Headers @{ Accept = 'text/event-stream' } -TimeoutSec 60
        $events = @($replay.Content -split "`n" | Where-Object { $_ -like 'event: *' } | ForEach-Object { $_.Substring(7).Trim() })
        if ($events.Count -lt 10 -or $events[0] -ne 'INVESTIGATION_STARTED' -or $events[-1] -ne 'INVESTIGATION_COMPLETED' -or
            @($events | Where-Object { $_ -eq 'INVESTIGATION_COMPLETED' }).Count -ne 1) {
            throw "The event stream replay of $($run.Id) is incomplete or repeats the completion."
        }
    }
    Write-Host "    ok: all $Investigations investigations closed accepted and replay from the other API replica" -ForegroundColor DarkGray

    # Which workers ran the investigations and their specialists, from the Temporal histories.
    $identities = [System.Collections.Generic.HashSet[string]]::new()
    $read = [System.Collections.Generic.HashSet[string]]::new()
    foreach ($run in $runs) {
        $pending = [System.Collections.Generic.Queue[string]]::new(); $pending.Enqueue($run.Id)
        while ($pending.Count -gt 0) {
            $workflowId = $pending.Dequeue()
            if (-not $read.Add($workflowId)) { continue }
            $history = (docker exec $temporal temporal workflow show --workflow-id $workflowId --output json) | Out-String
            if ($LASTEXITCODE -ne 0) { throw "Could not read the history of $workflowId." }
            foreach ($m in [regex]::Matches($history, '"identity":\s*"([^"]+)"')) { [void]$identities.Add($m.Groups[1].Value) }
            foreach ($m in [regex]::Matches($history, '"workflowId":\s*"(' + [regex]::Escape($run.Id) + '/[^"]+)"')) {
                if ($m.Groups[1].Value -ne $workflowId) { $pending.Enqueue($m.Groups[1].Value) }
            }
        }
    }
    $took = @($identityOf.Keys | Where-Object { $suffix = $identityOf[$_]; @($identities | Where-Object { $_.EndsWith($suffix) }).Count -gt 0 })
    if ($took.Count -lt [Math]::Min(2, $workers.Count)) { throw "The investigations ran on $($took.Count) worker container(s): $($identities -join ', ')" }
    if ($victim -and $victim -notin $took) { throw "The killed worker $victim had done no recorded work, so the kill proves nothing." }
    Write-Host "    ok: $($took.Count) of $($workers.Count) worker containers ran tasks$(if ($victim) { ', the killed one included' })" -ForegroundColor DarkGray
    if ($victim) {
        $state = docker inspect --format '{{.State.Status}} {{.RestartCount}}' $victim
        if ($state -ne 'exited 0') { throw "The killed worker came back ($state); the survivors must have finished on their own." }
    }

    Write-Host 'Full-Docker smoke checks passed.' -ForegroundColor Green
}
finally {
    Remove-Item env:Vigil__Deploy__Replicas__worker, env:Vigil__Deploy__Replicas__api, env:Vigil__Models__Scripted__DelayMs -ErrorAction SilentlyContinue
    if ($deployed) {
        Write-Host '==> aspire destroy' -ForegroundColor Cyan
        aspire destroy --non-interactive --yes --nologo
        $destroyExit = $LASTEXITCODE
        $leftovers = @(Get-VigilContainer)

        # Remove only the image tags this run created; `latest` stays as the build cache anchor.
        $newTags = @(Get-DeployImageTag | Where-Object { $_ -notin $tagsBefore })
        if ($newTags.Count -gt 0) {
            docker rmi $newTags | Out-Null
            Write-Host "    ok: removed $($newTags.Count) deploy image tag(s)" -ForegroundColor DarkGray
        }

        Pop-Location
        if ($destroyExit -ne 0) { throw "aspire destroy failed with exit code $destroyExit." }
        if ($leftovers.Count -gt 0) { throw "Containers left after aspire destroy: $($leftovers -join ', ')" }
        Write-Host '    ok: no Vigil containers left' -ForegroundColor DarkGray
    }
    else {
        Pop-Location
    }
}
