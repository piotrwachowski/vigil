#Requires -Version 7.4
<#
.SYNOPSIS
    Fails fast when the repository's drive is low on space. Docker Desktop keeps its disk image on the same
    machine and hangs when the host disk fills up, which turns a gate run into an unexplained timeout.
.PARAMETER MinimumGB
    Minimum free space required, in GB.
#>
[CmdletBinding()]
param(
    [double] $MinimumGB = 5
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$drive = Get-PSDrive -Name ((Get-Item $PSScriptRoot).PSDrive.Name)
$freeGB = [math]::Round($drive.Free / 1GB, 2)
if ($freeGB -lt $MinimumGB) {
    throw "Only $freeGB GB free on $($drive.Name): (need at least $MinimumGB GB). Docker Desktop stalls on a full disk; free space first (e.g. 'docker image prune', 'docker builder prune')."
}
Write-Host "    ok: $freeGB GB free on $($drive.Name):" -ForegroundColor DarkGray
