#requires -Version 5.1
<#
.SYNOPSIS
Starts an isolated Missum instance that is connected to the bridge gateway and sends one prompt
with a tool from the "+" menu selected (the real-scenario smoke of the app).

.DESCRIPTION
The instance has its own data profile below <Root>\profile, never starts or stops the installed AI
stack or llama.cpp, and talks only to the bridge gateway. Every model request of the run waits in
<Root>\state\requests until tools\model-bridge\ctl.py answers it.

  -Workspace   existing project folder (for Unreal: the folder with the .uproject). Without it the
               app creates an empty scratch project inside the run folder.
  -Tool        menu entry to select: "Unreal Engine", "Blender", "Computer-Use", "Browser-Use" or "none"
  -FollowUps   keeps the session open: after run N write prompt-(N+1).txt into the run folder
               (send-prompt.ps1 does it); a file named "end" closes the app
  -InstallUnreal  packs extensions\unreal from the working tree, signs it and puts it into the profile

The script returns as soon as the app has started. The run folder holds browser-progress.txt,
turn-N.json (with -FollowUps), tool-steps.json and browser-report.json at the end.
#>
[CmdletBinding()]
param(
    [string] $Prompt,
    [string] $PromptFile,
    [string] $Workspace,
    [string] $Tool = 'Unreal Engine',
    [string] $ActionId,
    [int] $Minutes = 240,
    [int] $GatewayPort = 18090,
    [int] $RuntimePort = 18191,
    [string] $Executable,
    [string] $Root,
    [switch] $FollowUps,
    [switch] $InstallUnreal
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if ([string]::IsNullOrWhiteSpace($Root)) { $Root = Join-Path $repository 'artifacts\model-bridge' }
$Root = [IO.Path]::GetFullPath($Root)
if ([string]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $repository 'artifacts\portable-smoke\win-x64\Missum Labs.exe' }
if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) { throw "Missum executable is missing: $Executable (build with windows\build.ps1 -PortableOutputDirectory ...\artifacts\portable-smoke\win-x64)." }
if (-not [string]::IsNullOrWhiteSpace($PromptFile)) { $Prompt = (Get-Content -LiteralPath $PromptFile -Raw -Encoding UTF8).Trim() }
if ([string]::IsNullOrWhiteSpace($Prompt)) { throw 'A prompt is required (-Prompt or -PromptFile).' }

$live = Invoke-RestMethod -Uri "http://127.0.0.1:$GatewayPort/v1/health/live" -TimeoutSec 10
if ($live.protocolVersion -ne '1.0') { throw "Unexpected gateway protocol on port $GatewayPort : $($live.protocolVersion)" }

$profileRoot = Join-Path $Root 'profile'
$data = Join-Path $profileRoot 'Data'
$run = Join-Path $Root ('runs\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Force -Path $data, $run | Out-Null
$settings = Join-Path $data 'settings.json'
if (-not (Test-Path -LiteralPath $settings)) {
    # Liquid Glass on: the smoke then renders what the user sees. The model is the one the bridge announces.
    [IO.File]::WriteAllText($settings, '{"language":"de-DE","isLiquidGlassEnabled":true,"selectedModel":"coding/Agent-Bridge~external"}',
        (New-Object Text.UTF8Encoding($false)))
}

if ($InstallUnreal) {
    # Same package and signature as a real installation, only into the isolated profile.
    & (Join-Path $repository 'windows\package-unreal-integration.ps1') -Install -DataDirectory $data
}

$key = [Guid]::NewGuid().ToString('N')
$environment = @{
    ASSISTANT_PROFILE = 'stable'
    ASSISTANT_DATA_ROOT = $data
    MISSUM_DATA_DIRECTORY = $data
    ASSISTANT_INSTANCE_KEY = $key
    # Both switches keep the instance from starting or stopping the installed AI stack and llama.cpp.
    MISSUM_SMOKE_INSTANCE_KEY = $key
    ASSISTANT_DISABLE_RUNTIME_AUTOSTART = '1'
    ASSISTANT_GATEWAY_URL = "http://127.0.0.1:$GatewayPort"
    # Anything that addresses "the native runtime" reaches the bridge, never the user's llama.cpp.
    ASSISTANT_NATIVE_PORT = [string]$RuntimePort
    ASSISTANT_NATIVE_STATE_ROOT = (Join-Path $profileRoot 'NativeRuntime')
    ASSISTANT_STACK_DATA_ROOT = (Join-Path $profileRoot 'Stack')
    ASSISTANT_SHARED_DATA_ROOT = (Join-Path $profileRoot 'Shared')
    DOTNET_BUNDLE_EXTRACT_BASE_DIR = (Join-Path $profileRoot 'Bundle')
    MISSUM_SMOKE_UI_COMPUTERUSE = $run
    MISSUM_SMOKE_UI_COMPUTERUSE_TOOL = $Tool
    MISSUM_SMOKE_UI_COMPUTERUSE_PROMPT = $Prompt
    MISSUM_SMOKE_UI_COMPUTERUSE_MINUTES = [string]$Minutes
    MISSUM_SMOKE_UI_COMPUTERUSE_ALLSTEPS = '1'
}
# The action behind a program integration's menu entry; the app looks it up itself when none is given.
if ([string]::IsNullOrWhiteSpace($ActionId) -and $Tool -eq 'Unreal Engine') { $ActionId = 'com.missum.unreal/edit' }
if (-not [string]::IsNullOrWhiteSpace($ActionId)) { $environment.MISSUM_SMOKE_UI_COMPUTERUSE_ACTION = $ActionId }
if (-not [string]::IsNullOrWhiteSpace($Workspace)) { $environment.MISSUM_SMOKE_UI_COMPUTERUSE_WORKSPACE = [IO.Path]::GetFullPath($Workspace) }
if ($FollowUps) { $environment.MISSUM_SMOKE_UI_COMPUTERUSE_FOLLOWUPS = '1' }
foreach ($name in $environment.Keys) { Set-Item -Path ("Env:" + $name) -Value $environment[$name] }

$process = Start-Process -FilePath $Executable -PassThru
[IO.File]::WriteAllText((Join-Path $run 'app.pid'), [string]$process.Id)

# The smoke announces each screen as browser-N.json and waits for browser-N.done: this helper saves the
# announced window area as browser-N.png. It ends with the app.
$watcher = Join-Path $PSScriptRoot 'scenario-capture.ps1'
Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -ArgumentList @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"{0}"' -f $watcher), '-Run', ('"{0}"' -f $run), '-ProcessId', $process.Id) | Out-Null

Write-Host "Missum (process $($process.Id)) is connected to http://127.0.0.1:$GatewayPort"
Write-Host "Run folder: $run"
Write-Host "Model requests: python tools\model-bridge\ctl.py wait"
