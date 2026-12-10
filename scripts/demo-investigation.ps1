#Requires -Version 7.4
<#
.SYNOPSIS
    The example incident investigated end to end by the agent hierarchy, ending in a
    structured report, with the agent tree as Temporal records it.
.DESCRIPTION
    Starts a Temporal dev server (Temporal CLI, with UI), runs Vigil.Worker (scripted models by default, real models with
    -Live), submits the concept's example request against the suspicious-laptop scenario and prints the report, the
    investigation state and the tree of agent workflows (the same parent/child tree the Temporal UI shows).
.PARAMETER Live
    Use real models through any OpenAI-compatible endpoint (-Endpoint, default OpenAI at https://api.openai.com/v1; key from the variable named by -ApiKeyVariable). Costs money.
.PARAMETER Model
    Model name for every agent with -Live (as the endpoint names it; default a dated OpenAI snapshot).
.PARAMETER RequestOnly
    Send only the concept's prose request, without the alert's entities (host, user, IP). The specialists then find no
    matching telemetry; the expected outcome is a grounded "inconclusive" report citing the negative query results.
.PARAMETER Keep
    Keep the Temporal server running (for the UI) until Enter is pressed.
#>
[CmdletBinding()]
param(
    [switch] $Live,
    [string] $Model = 'gpt-5.4-2026-03-05',
    [string] $Endpoint = 'https://api.openai.com/v1',
    [string] $ApiKeyVariable = 'OPENAI_API_KEY',
    [string] $EmbeddingModel = 'text-embedding-3-large',
    [int] $Port = 7245,
    [int] $UiPort = 8245,
    [switch] $RequestOnly,
    [switch] $Keep
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$address = "127.0.0.1:$Port"
$taskQueue = 'vigil-investigations'   # Vigil.Contracts.TaskQueues.Investigations
$id = "demo-inv-$(Get-Date -Format 'HHmmss')"
$outDir = Join-Path ([IO.Path]::GetTempPath()) "vigil-$id"
$request = 'Our monitoring system detected suspicious activity on an employee laptop. There were multiple failed login ' +
    'attempts, an unusual PowerShell execution, and an outbound connection to an unknown IP address. Investigate whether ' +
    'this is a security incident and prepare a report.'
# What the monitoring system attached to the alert (Vigil.Simulation SuspiciousLaptopScenario.Alert).
$alertDetails = 'Alert details: EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); ' +
    'outbound HTTPS to 203.0.113.7. Earlier: several failed logins for j.doe.'
if (-not $RequestOnly) { $request = "$request`n`n$alertDetails" }

if (-not (Get-Command temporal -ErrorAction SilentlyContinue)) { throw 'The Temporal CLI (temporal) is required on PATH.' }
if ($Live -and -not [Environment]::GetEnvironmentVariable($ApiKeyVariable)) { throw "-Live needs the $ApiKeyVariable environment variable (the provider's API key)." }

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

    $input = @{ InvestigationId = $id; Scenario = 'suspicious-laptop'; Alert = $request } | ConvertTo-Json -Compress
    Write-Host "==> Investigation $id ($(if ($Live) { "live: $Model" } else { 'scripted models' }))" -ForegroundColor Cyan
    Write-Host "    http://127.0.0.1:$UiPort/namespaces/default/workflows/$id" -ForegroundColor DarkGray
    temporal workflow start --address $address --type InvestigationWorkflow --task-queue $taskQueue --workflow-id $id --input $input | Out-Null
    # The manager proposes containment and the report awaits review: a default analyst approves and accepts.
    & (Join-Path $PSScriptRoot 'Complete-Investigation.ps1') -Address $address -WorkflowId $id
    $resultJson = temporal workflow result --address $address --workflow-id $id --output json
    $outcome = ($resultJson | ConvertFrom-Json).result
    New-Item -ItemType Directory -Force $outDir | Out-Null
    $resultJson | Set-Content (Join-Path $outDir 'outcome.json')

    $report = $outcome.Report
    Write-Host ''
    Write-Host '==> Report' -ForegroundColor Cyan
    if ($report) {
        Write-Host ("    Classification: {0}   Confidence: {1:0.00}" -f $report.Classification, $report.Confidence) -ForegroundColor Green
        Write-Host "    Key evidence:   $($report.KeyEvidence -join ', ')"
        Write-Host ''
        Write-Host $report.Summary
    }
    else {
        Write-Host '    No report was submitted. The manager concluded:' -ForegroundColor Red
        Write-Host $outcome.Summary
    }
    Write-Host ''
    Write-Host '==> Investigation state' -ForegroundColor Cyan
    foreach ($task in $outcome.State.Tasks) { Write-Host ("    {0,-10} {1,-16} {2,-10} {3}" -f $task.Id, $task.Agent, $task.Status, $task.Description) }
    Write-Host ("    findings {0}, conflicts {1}, open questions {2}, tokens left {3}, model calls left {4}" -f
        ($outcome.State.Findings | Measure-Object).Count, ($outcome.State.Conflicts | Measure-Object).Count,
        ($outcome.State.OpenQuestions | Measure-Object).Count,
        $outcome.State.TokensLeft, $outcome.State.ModelCallsLeft)

    # The agent tree: the specialist child workflows the manager started (their sub-agents run inside them).
    Write-Host ''
    Write-Host '==> Agent tree (as in the Temporal UI)' -ForegroundColor Cyan
    Write-Host "    $id  InvestigationWorkflow  soc_manager"
    $history = temporal workflow show --address $address --workflow-id $id --output json | ConvertFrom-Json
    $children = @($history.events | Where-Object { $_.PSObject.Properties.Name -contains 'startChildWorkflowExecutionInitiatedEventAttributes' } |
        ForEach-Object { $_.startChildWorkflowExecutionInitiatedEventAttributes.workflowId })
    foreach ($child in $children) {
        $childHistory = temporal workflow show --address $address --workflow-id $child --output json | ConvertFrom-Json
        $models = @($childHistory.events | Where-Object {
            $_.PSObject.Properties.Name -contains 'activityTaskScheduledEventAttributes' -and
            $_.activityTaskScheduledEventAttributes.activityType.name -eq 'MicrosoftAgentFramework.InvokeModel' }).Count
        $childResult = (temporal workflow result --address $address --workflow-id $child --output json | ConvertFrom-Json).result
        $childResult | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $outDir "$($child.Split('/')[-1]).json")
        $refs = @(@($childResult.Findings.Observations) + @($childResult.Findings.Inferences) | Where-Object { $_ } |
            ForEach-Object { $_.EvidenceRefs } | Where-Object { $_ } | Sort-Object -Unique)
        Write-Host "    └─ $child  SpecialistWorkflow  ($models model calls; cites $($refs -join ', '))"
    }
    Write-Host ''
    Write-Host "    Outcome and specialist results: $outDir" -ForegroundColor DarkGray
    if (-not $report) { exit 1 }
}
finally {
    if ($worker) { $worker.Kill($true) }
    if ($Keep) { Read-Host "Temporal UI at http://127.0.0.1:$UiPort - press Enter to stop" | Out-Null }
    Stop-Process -Id $server.Id -ErrorAction SilentlyContinue
}
