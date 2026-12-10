#Requires -Version 7.4
<#
.SYNOPSIS
    Plays a default analyst for a running investigation until it completes: approves every proposed action, answers
    every question with "no additional context", and accepts the report. Used by the demos that are not about the human
    in the loop (scripts/demo-review.ps1 is). Needs the Temporal CLI and a running worker.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Address,
    [Parameter(Mandatory)] [string] $WorkflowId,
    [string] $Actor = 'demo-analyst@soc.example',
    [int] $TimeoutMinutes = 30
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Send-Decision([string] $Name, [hashtable] $Payload) {
    $json = $Payload | ConvertTo-Json -Compress
    $output = temporal workflow update execute --address $Address --workflow-id $WorkflowId --name $Name --input $json 2>&1
    if ($LASTEXITCODE -eq 0) { Write-Host "    analyst: $Name $json" -ForegroundColor DarkGray }
    elseif ("$output" -notmatch 'already|no longer|closed|No report awaits') { Write-Warning "$Name failed: $output" }
}

$done = @{}
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
while ((Get-Date) -lt $deadline) {
    $status = (temporal workflow describe --address $Address --workflow-id $WorkflowId --output json 2>$null | Out-String | ConvertFrom-Json).workflowExecutionInfo.status
    if ($status -and $status -ne 'WORKFLOW_EXECUTION_STATUS_RUNNING') { return }

    $json = temporal workflow query --address $Address --workflow-id $WorkflowId --name GetHumanTasks --output json 2>$null | Out-String
    if ($LASTEXITCODE -eq 0 -and $json) {
        foreach ($task in @(($json | ConvertFrom-Json).queryResult | ForEach-Object { $_ })) {
            if (-not $task -or $done.ContainsKey($task.Id)) { continue }
            switch ($task.Kind) {
                'approval' { Send-Decision 'DecideAction' @{ ActionId = $task.Id; Decision = 'approve'; Actor = $Actor; Reason = 'Demo: approve the proposed containment.' } }
                'information' { Send-Decision 'ProvideInformation' @{ RequestId = $task.Id; Answer = 'No additional context.'; Actor = $Actor } }
                'review' { Send-Decision 'SubmitReview' @{ Verdict = 'accept'; Actor = $Actor; Reason = 'Demo: report accepted.' } }
            }
            $done[$task.Id] = $true
        }
    }

    Start-Sleep -Milliseconds 500
}

throw "Investigation $WorkflowId did not complete within $TimeoutMinutes minutes."
