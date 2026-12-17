#requires -Version 5.1
<#
.SYNOPSIS
Starts the model bridge and the second Missum gateway that uses it as its model runtime.

.DESCRIPTION
The installed Missum AI stack (gateway on 8080, llama.cpp on 8081/8082) is not touched: this
stack has its own compose project (missum-ai-bridge), ports, image tag and data folder.

  -Rebuild   builds the gateway image again from the working tree (after gateway or skill changes)
  -Fresh     empties the bridge's request/response folders first (the gateway data stays)

Afterwards the gateway answers on http://127.0.0.1:<GatewayPort> and every model request waits in
<Root>\state\requests until tools\model-bridge\ctl.py answers it. See docs\MODEL-BRIDGE.md.
#>
[CmdletBinding()]
param(
    [int] $GatewayPort = 18090,
    [int] $RuntimePort = 18191,
    [string] $Root,
    [switch] $Rebuild,
    [switch] $Fresh
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'windows\common.ps1')

$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if ([string]::IsNullOrWhiteSpace($Root)) { $Root = Join-Path $repository 'artifacts\model-bridge' }
$Root = [IO.Path]::GetFullPath($Root)
# The installed stack owns these ports; a bridge on them would take over the user's own gateway.
foreach ($port in @($GatewayPort, $RuntimePort, ($RuntimePort + 1))) {
    if ($port -in 8080, 8081, 8082) { throw "Port $port belongs to the installed Missum AI stack. Choose another one." }
}

$state = Join-Path $Root 'state'
foreach ($folder in @('data\database', 'data\uploads', 'data\artifacts\worker', 'data\logs', 'state')) {
    New-Item -ItemType Directory -Path (Join-Path $Root $folder) -Force | Out-Null
}

function Test-Port([int] $Port) {
    $client = New-Object Net.Sockets.TcpClient
    try { $client.Connect('127.0.0.1', $Port); return $true } catch { return $false } finally { $client.Dispose() }
}

# --- model bridge (host process) ---------------------------------------------------------------
$pidFile = Join-Path $state 'bridge.pid'
$bridgeRuns = $false
if (Test-Path -LiteralPath $pidFile) {
    $bridgePid = [int](Get-Content -LiteralPath $pidFile -Raw).Trim()
    $process = Get-CimInstance Win32_Process -Filter "ProcessId=$bridgePid" -ErrorAction SilentlyContinue
    $bridgeRuns = $null -ne $process -and $process.CommandLine -like '*model-bridge*bridge.py*'
}
if ($bridgeRuns -and $Fresh) {
    Stop-Process -Id $bridgePid -Confirm:$false
    Start-Sleep -Milliseconds 500
    $bridgeRuns = $false
}
if ($Fresh) {
    foreach ($folder in @('requests', 'responses', 'images')) {
        $target = Join-Path $state $folder
        if (Test-Path -LiteralPath $target) { Get-ChildItem -LiteralPath $target -File | Remove-Item -Confirm:$false }
    }
}
if (-not $bridgeRuns) {
    if (Test-Port $RuntimePort) { throw "Port $RuntimePort is already in use by another program." }
    $python = (Get-Command python -ErrorAction Stop).Source
    # Created through WMI: the bridge inherits no handles and no job of this script, so it keeps
    # running after the script (and the terminal or agent that called it) has ended. It writes its own log.
    $commandLine = '"{0}" -X utf8 "{1}" --state "{2}" --port {3}' -f $python, (Join-Path $PSScriptRoot 'bridge.py'), $state, $RuntimePort
    $hidden = New-CimInstance -ClassName Win32_ProcessStartup -ClientOnly -Property @{ ShowWindow = [uint16]0 }
    $created = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
        CommandLine = $commandLine; CurrentDirectory = $repository; ProcessStartupInformation = $hidden }
    if ($created.ReturnValue -ne 0) { throw "The model bridge process could not be created (code $($created.ReturnValue))." }
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (-not (Test-Port $RuntimePort)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "The model bridge did not start. See $state\bridge.log" }
        Start-Sleep -Milliseconds 200
    }
}
Write-Host "Model bridge: 127.0.0.1:$RuntimePort (control :$($RuntimePort + 1)), state $state"

# --- second gateway (Docker) -------------------------------------------------------------------
$docker = Resolve-MissumDockerCommand
$env:MISSUM_BRIDGE_DATA_ROOT = $Root.Replace('\', '/')
$env:MISSUM_BRIDGE_GATEWAY_PORT = [string]$GatewayPort
$env:MISSUM_BRIDGE_RUNTIME_PORT = [string]$RuntimePort
$compose = @('compose', '--project-name', 'missum-ai-bridge', '--file', (Join-Path $PSScriptRoot 'compose.yaml'))
# Docker reports progress on stderr; with redirected output PowerShell 5.1 would treat it as fatal.
$ErrorActionPreference = 'Continue'
try {
    $image = & $docker image ls --quiet 'missum-ai/gateway-bridge:dev'
    if ($Rebuild -or [string]::IsNullOrWhiteSpace($image)) {
        & $docker @compose build gateway
        if ($LASTEXITCODE -ne 0) { throw "The bridge gateway image could not be built (exit code $LASTEXITCODE)." }
    }
    & $docker @compose up --detach
    if ($LASTEXITCODE -ne 0) { throw "The bridge gateway could not be started (exit code $LASTEXITCODE)." }
} finally {
    $ErrorActionPreference = 'Stop'
}

$deadline = [DateTime]::UtcNow.AddSeconds(90)
$health = $null
while ($null -eq $health) {
    try { $health = Invoke-RestMethod -Uri "http://127.0.0.1:$GatewayPort/v1/health/ready" -TimeoutSec 5 }
    catch {
        if ([DateTime]::UtcNow -gt $deadline) { throw "The bridge gateway is not ready on port $GatewayPort : $($_.Exception.Message)" }
        Start-Sleep -Milliseconds 500
    }
}
Write-Host "Bridge gateway: http://127.0.0.1:$GatewayPort ($($health.status), protocol $($health.protocolVersion))" -ForegroundColor Green
