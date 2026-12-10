#Requires -Version 7.4
<#
.SYNOPSIS
    Installs a git pre-push hook that runs the local quality gate (scripts/verify.ps1).
    Optional: Vigil has no CI/CD, so this hook is the only automatic guard before a push.
.PARAMETER Uninstall
    Removes the hook if this script installed it.
#>
[CmdletBinding()]
param(
    [switch] $Uninstall
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$hooksDir = (git -C $root rev-parse --git-path hooks).Trim()
if (-not [IO.Path]::IsPathRooted($hooksDir)) { $hooksDir = Join-Path $root $hooksDir }
$hook = Join-Path $hooksDir 'pre-push'
$marker = '# vigil: quality gate'

if ($Uninstall) {
    if ((Test-Path $hook) -and (Select-String -Path $hook -Pattern $marker -SimpleMatch -Quiet)) {
        Remove-Item $hook
        Write-Host "Removed $hook"
    }
    return
}

if ((Test-Path $hook) -and -not (Select-String -Path $hook -Pattern $marker -SimpleMatch -Quiet)) {
    throw "A different pre-push hook already exists at $hook. Merge it by hand."
}

New-Item -ItemType Directory -Force $hooksDir | Out-Null
$content = @"
#!/bin/sh
$marker
exec pwsh -NoProfile -File scripts/verify.ps1
"@
# Git for Windows runs hooks with sh: LF line endings, no BOM.
[IO.File]::WriteAllText($hook, ($content -replace "`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
if (-not $IsWindows) { chmod +x $hook }
Write-Host "Installed pre-push hook: $hook"
