#Requires -Version 7
<#
.SYNOPSIS
    Rolls out a Vigil worker build with Temporal Worker Versioning.

.DESCRIPTION
    Workers run as a version of a Worker Deployment when Vigil:Worker:Deployment:BuildId is set (environment variable
    Vigil__Worker__Deployment__BuildId; the deployment name defaults to "vigil"). Investigations are pinned to the build
    they started on; a new build takes new investigations once it is current, and an investigation moves to it only where
    it continues as new.

    Rollout: start the new build's worker (it polls next to the old one), then run this script with -BuildId to make it
    current. Keep the old build running until its investigations are drained: -Status shows each version's drainage.

.EXAMPLE
    pwsh scripts/worker-version.ps1 -BuildId 2026-12-05-1
    pwsh scripts/worker-version.ps1 -Status
    pwsh scripts/worker-version.ps1 -Status -BuildId 2026-12-05-1
#>
[CmdletBinding(DefaultParameterSetName = 'Current')]
param(
    # The build to make current (with -Status: the build to describe).
    [Parameter(ParameterSetName = 'Current', Mandatory)]
    [Parameter(ParameterSetName = 'Status')]
    [string] $BuildId,

    # Shows the deployment (or, with -BuildId, one version) instead of changing anything.
    [Parameter(ParameterSetName = 'Status', Mandatory)]
    [switch] $Status,

    [string] $Deployment = 'vigil',
    [string] $Address = 'localhost:7233',
    [string] $Namespace = 'default'
)

$ErrorActionPreference = 'Stop'
$common = @('--address', $Address, '--namespace', $Namespace)

if ($Status) {
    if ($BuildId) {
        temporal worker deployment describe-version --deployment-name $Deployment --build-id $BuildId @common
    }
    else {
        temporal worker deployment describe --name $Deployment @common
    }
}
else {
    # Fails if the build does not poll every task queue of the current version (workflows and models): start its worker first.
    temporal worker deployment set-current-version --deployment-name $Deployment --build-id $BuildId --yes @common
    if ($LASTEXITCODE -eq 0) {
        temporal worker deployment describe --name $Deployment @common
    }
}

exit $LASTEXITCODE
