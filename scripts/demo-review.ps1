#Requires -Version 7.4
<#
.SYNOPSIS
    An analyst approves and rejects proposed containment, sends the report back for more
    investigation, accepts the second report, and the whole investigation is auditable.
.DESCRIPTION
    Starts a Temporal dev server (Temporal CLI, with UI) and Vigil.Worker (scripted models by default, real models with
    -Live), creates the suspicious-laptop investigation with Update-with-Start (twice: the second create attaches), then
    plays the analyst through the workflow's Updates with the Temporal CLI:
      1. the manager proposes isolate_host, disable_account and block_ip: approve isolation and the IP block, reject
         disabling the account (a duplicate decision is shown being rejected by the validator);
      2. the report arrives: request more investigation;
      3. the second report arrives: accept it.
    Prints the report, the actions and the audit trail of human decisions.
.PARAMETER Interactive
    Ask for each decision (approve/reject, reason, review verdict) instead of using the scripted choices.
.PARAMETER Live
    Use real models through any OpenAI-compatible endpoint (-Endpoint, default OpenAI at https://api.openai.com/v1; key from the variable named by -ApiKeyVariable). Costs money.
.PARAMETER Keep
    Keep the Temporal server running (for the UI) until Enter is pressed.
#>
[CmdletBinding()]
param(
    [switch] $Interactive,
    [switch] $Live,
    [string] $Model = 'gpt-5.4-2026-03-05',
    [string] $Endpoint = 'https://api.openai.com/v1',
    [string] $ApiKeyVariable = 'OPENAI_API_KEY',
    [string] $EmbeddingModel = 'text-embedding-3-large',
    [int] $Port = 7246,
    [int] $UiPort = 8246,
    [string] $Analyst = 'alice@soc.example',
    [switch] $Keep
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$address = "127.0.0.1:$Port"
$taskQueue = 'vigil-investigations'   # Vigil.Contracts.TaskQueues.Investigations
$id = "demo-review-$(Get-Date -Format 'HHmmss')"
$alert = 'EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); outbound HTTPS to ' +
    '203.0.113.7. Earlier: several failed logins for j.doe.'

if (-not (Get-Command temporal -ErrorAction SilentlyContinue)) { throw 'The Temporal CLI (temporal) is required on PATH.' }
if ($Live -and -not [Environment]::GetEnvironmentVariable($ApiKeyVariable)) { throw "-Live needs the $ApiKeyVariable environment variable (the provider's API key)." }

function Invoke-Temporal {
    param([string[]] $Arguments)
    $output = & temporal @Arguments --address $address 2>&1
    if ($LASTEXITCODE -ne 0) { throw "temporal $($Arguments[0..2] -join ' ') failed: $output" }
    return $output
}

function Get-HumanTasks {
    $json = Invoke-Temporal @('workflow', 'query', '--workflow-id', $id, '--name', 'GetHumanTasks', '--output', 'json') | Out-String
    return @(($json | ConvertFrom-Json).queryResult | ForEach-Object { $_ } | Where-Object { $null -ne $_ })
}

function Wait-HumanTasks {
    param([string] $Kind, [int] $Count = 1, [string] $Subject)
    $deadline = (Get-Date).AddMinutes(20)
    while ((Get-Date) -lt $deadline) {
        $tasks = @(Get-HumanTasks | Where-Object { $_.Kind -eq $Kind -and (-not $Subject -or $_.Id -eq $Subject) })
        if ($tasks.Count -ge $Count) { return $tasks }
        Start-Sleep -Milliseconds 500
    }
    throw "Timed out waiting for $Count $Kind task(s)."
}

function Send-Update {
    param([string] $Name, [hashtable] $Payload)
    $json = $Payload | ConvertTo-Json -Compress
    return Invoke-Temporal @('workflow', 'update', 'execute', '--workflow-id', $id, '--name', $Name, '--input', $json)
}

function Read-Choice {
    param([string] $Prompt, [string] $Default)
    if (-not $Interactive) { return $Default }
    $answer = Read-Host "$Prompt [$Default]"
    if ([string]::IsNullOrWhiteSpace($answer)) { return $Default } else { return $answer }
}

Write-Host '==> Building the worker' -ForegroundColor Cyan
dotnet build (Join-Path $root 'src/Vigil.Worker/Vigil.Worker.csproj') --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

Write-Host "==> Temporal dev server on $address, UI http://127.0.0.1:$UiPort" -ForegroundColor Cyan
$server = Start-Process temporal -ArgumentList 'server', 'start-dev', '--ip', '127.0.0.1', '--port', "$Port", '--ui-port', "$UiPort", '--log-level', 'error' -PassThru -WindowStyle Hidden
$worker = $null
try {
    Start-Sleep -Seconds 4
    $env:TEMPORAL_ADDRESS = $address
    $env:Vigil__Persistence__Mode = 'InMemory'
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
    }
    $worker = Start-Process dotnet -ArgumentList (Join-Path $root 'src/Vigil.Worker/bin/Debug/net11.0/Vigil.Worker.dll') -WorkingDirectory (Join-Path $root 'src/Vigil.Worker/bin/Debug/net11.0') -PassThru -NoNewWindow
    Start-Sleep -Seconds 4

    # Idempotent create: Update-with-Start, twice. The second call attaches to the running investigation.
    $request = @{ InvestigationId = $id; Scenario = 'suspicious-laptop'; Alert = $alert } | ConvertTo-Json -Compress
    Write-Host "==> Investigation $id ($(if ($Live) { "live: $Model" } else { 'scripted models' }))" -ForegroundColor Cyan
    Write-Host "    http://127.0.0.1:$UiPort/namespaces/default/workflows/$id" -ForegroundColor DarkGray
    foreach ($attempt in 1, 2) {
        $ticket = Invoke-Temporal @('workflow', 'execute-update-with-start', '--update-name', 'Open', '--workflow-id', $id,
            '--type', 'InvestigationWorkflow', '--task-queue', $taskQueue, '--id-conflict-policy', 'UseExisting', '--input', $request)
        Write-Host "    create #${attempt}: $(($ticket | Out-String).Trim() -replace '\s+', ' ')" -ForegroundColor DarkGray
    }

    # 1. Containment proposals.
    Write-Host ''
    Write-Host '==> Proposed containment (waiting for the manager)' -ForegroundColor Cyan
    $approvals = Wait-HumanTasks -Kind 'approval' -Count 1
    Start-Sleep -Seconds 1
    $approvals = @(Get-HumanTasks | Where-Object { $_.Kind -eq 'approval' })
    foreach ($task in $approvals) {
        Write-Host "    $($task.Id): $($task.Summary)  (due $($task.DueAt))"
        $default = if ($task.Summary -like 'disable_account*') { 'reject' } else { 'approve' }
        $decision = Read-Choice "    approve or reject $($task.Id)?" $default
        $reason = Read-Choice '    reason' $(if ($decision -eq 'approve') { 'Confirmed C2 beaconing; contain now.' } else { 'Reset the password and enforce MFA instead; the account is needed for month-end.' })
        $receipt = Send-Update 'DecideAction' @{ ActionId = $task.Id; Decision = $decision; Actor = $Analyst; Reason = $reason }
        Write-Host "      -> $(($receipt | Out-String).Trim() -replace '\s+', ' ')" -ForegroundColor Green
    }

    Write-Host '    A second decision on action-1 (the validator rejects it, nothing is recorded):' -ForegroundColor DarkGray
    try {
        Send-Update 'DecideAction' @{ ActionId = 'action-1'; Decision = 'reject'; Actor = 'mallory@soc.example'; Reason = 'Override.' } | Out-Null
        throw 'The duplicate decision was accepted.'
    }
    catch {
        Write-Host "      -> rejected: $(($_.Exception.Message -split "`n")[0])" -ForegroundColor Yellow
    }

    # 2. First report: send it back.
    Write-Host ''
    Write-Host '==> First report' -ForegroundColor Cyan
    $review = Wait-HumanTasks -Kind 'review' -Subject 'report-1'
    Write-Host "    $($review[0].Summary)"
    $instructions = Read-Choice '    what more to investigate' 'Check whether any other host contacted 203.0.113.7 and whether j.doe''s credentials were reused.'
    $receipt = Send-Update 'SubmitReview' @{ Verdict = 'request_more'; Actor = $Analyst; Reason = 'Scope of the compromise is unclear.'; Instructions = $instructions }
    Write-Host "      -> $(($receipt | Out-String).Trim() -replace '\s+', ' ')" -ForegroundColor Green

    # 3. Second report: accept (or reject, interactively).
    Write-Host ''
    Write-Host '==> Second report' -ForegroundColor Cyan
    $review = Wait-HumanTasks -Kind 'review' -Subject 'report-2'
    Write-Host "    $($review[0].Summary)"
    $verdict = Read-Choice '    accept or reject' 'accept'
    $receipt = Send-Update 'SubmitReview' @{ Verdict = $verdict; Actor = $Analyst; Reason = 'The report is grounded and the scope is now clear.' }
    Write-Host "      -> $(($receipt | Out-String).Trim() -replace '\s+', ' ')" -ForegroundColor Green

    $outcome = (Invoke-Temporal @('workflow', 'result', '--workflow-id', $id, '--output', 'json') | Out-String | ConvertFrom-Json).result
    $state = $outcome.State
    Write-Host ''
    Write-Host '==> Outcome' -ForegroundColor Cyan
    Write-Host ("    {0} / {1}  classification {2} ({3:0.00}), {4} earlier report(s)" -f $state.Status, $state.Disposition,
        $outcome.Report.Classification, $outcome.Report.Confidence, @($state.PreviousReports).Count) -ForegroundColor Green
    Write-Host "    $($outcome.Report.Summary)"
    Write-Host ''
    Write-Host '==> Response actions' -ForegroundColor Cyan
    foreach ($action in $state.Actions) { Write-Host ("    {0,-9} {1,-16} {2,-14} {3}" -f $action.Id, $action.Kind, $action.Target, $action.Status) }
    Write-Host ''
    Write-Host '==> Audit trail (human decisions)' -ForegroundColor Cyan
    foreach ($decision in $state.Decisions) {
        Write-Host ("    {0,-11} {1:u}  {2,-9} {3,-13} by {4}: {5}{6}" -f $decision.Id, [datetimeoffset]$decision.At, $decision.Subject, $decision.Decision,
            $decision.Actor, $decision.Reason, $(if ($decision.Detail) { " [$($decision.Detail)]" } else { '' }))
    }
    Write-Host ''
    Write-Host "    Temporal history (Updates, timers, action activities): temporal workflow show --address $address --workflow-id $id" -ForegroundColor DarkGray
    if ($state.Status -ne 'Closed') { exit 1 }
}
finally {
    if ($worker) { $worker.Kill($true) }
    if ($Keep) { Read-Host "Temporal UI at http://127.0.0.1:$UiPort - press Enter to stop" | Out-Null }
    Stop-Process -Id $server.Id -ErrorAction SilentlyContinue
}
