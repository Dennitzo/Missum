#requires -Version 5.1
<#
.SYNOPSIS
Stops the second gateway (compose project missum-ai-bridge) and the model bridge process.
The installed Missum AI stack is not touched. -RemoveData also deletes the bridge's data folder.
#>
[CmdletBinding()]
param(
    [string] $Root,
    [switch] $RemoveData
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'windows\common.ps1')

$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if ([string]::IsNullOrWhiteSpace($Root)) { $Root = Join-Path $repository 'artifacts\model-bridge' }
$Root = [IO.Path]::GetFullPath($Root)

$docker = Resolve-MissumDockerCommand
$env:MISSUM_BRIDGE_DATA_ROOT = $Root.Replace('\', '/')
$ErrorActionPreference = 'Continue'
try {
    & $docker compose --project-name missum-ai-bridge --file (Join-Path $PSScriptRoot 'compose.yaml') down
} finally {
    $ErrorActionPreference = 'Stop'
}

$pidFile = Join-Path $Root 'state\bridge.pid'
if (Test-Path -LiteralPath $pidFile) {
    $bridgePid = [int](Get-Content -LiteralPath $pidFile -Raw).Trim()
    $process = Get-CimInstance Win32_Process -Filter "ProcessId=$bridgePid" -ErrorAction SilentlyContinue
    # Only the bridge itself: a reused process id of another program is left alone.
    if ($null -ne $process -and $process.CommandLine -like '*model-bridge*bridge.py*') {
        Stop-Process -Id $bridgePid -Confirm:$false
        Write-Host "Model bridge stopped (process $bridgePid)."
    }
    Remove-Item -LiteralPath $pidFile -Confirm:$false -ErrorAction SilentlyContinue
}

if ($RemoveData) {
    $expected = [IO.Path]::GetFullPath((Join-Path $repository 'artifacts\model-bridge'))
    if (-not [string]::Equals($Root, $expected, [StringComparison]::OrdinalIgnoreCase)) {
        throw "-RemoveData only deletes the default folder $expected."
    }
    if (Test-Path -LiteralPath $Root) { Remove-Item -LiteralPath $Root -Recurse -Force -Confirm:$false }
    Write-Host "Bridge data removed: $Root"
}
