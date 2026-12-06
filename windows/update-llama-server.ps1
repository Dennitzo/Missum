#requires -Version 5.1
[CmdletBinding()]
param(
    [string] $DataRoot,
    [string] $InstallRoot,
    [string] $ProbeModelRoot,
    # Release of unslothai/llama.cpp (e.g. b13019-mix-d3b4684); empty = the latest release.
    [ValidatePattern('^b[0-9]+(-[A-Za-z0-9]+)*$')][string] $ReleaseTag,
    # Build variant (asset suffix such as cuda13-older); 'auto' picks it for the installed NVIDIA GPUs and driver.
    [ValidatePattern('^(auto|[a-z0-9]+(-[A-Za-z0-9]+)*)$')][string] $Variant = 'auto',
    [ValidateRange(1024, 65534)][int] $ProbePort = 18081
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

if (-not $DataRoot) { $DataRoot = $env:ASSISTANT_STACK_DATA_ROOT }
$paths = if ($DataRoot) { Get-MissumAiStackDefaults -DataRoot $DataRoot } else { Get-MissumAiStackDefaults }
if (-not $InstallRoot) { $InstallRoot = $env:ASSISTANT_LLAMA_INSTALL_ROOT }
if (-not $InstallRoot) {
    $InstallRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Missum\NativeRuntime\llama.cpp'
}
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
if (-not $ProbeModelRoot) { $ProbeModelRoot = $paths.NativeModelRoot }
foreach ($scope in @('Process', 'User', 'Machine')) {
    if ([Environment]::GetEnvironmentVariable('ASSISTANT_NATIVE_BINARY_PATH', $scope)) {
        throw "ASSISTANT_NATIVE_BINARY_PATH ($scope) overrides Missum's launcher. Remove the override before running this updater."
    }
}
if (-not (Test-Path -LiteralPath $ProbeModelRoot -PathType Container)) {
    throw "Model folder unavailable for the compatibility check: $ProbeModelRoot"
}

$null = New-Item -ItemType Directory -Path $paths.DataRoot -Force
$lockPath = Join-Path $paths.DataRoot 'native-llama-update.lock'
$updateLock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try {
    Write-Host "Checking Unsloth llama.cpp $(if ($ReleaseTag) { $ReleaseTag } else { '(latest release)' }), build $Variant."
    $probeRoot = Join-Path $InstallRoot ('verification-' + [Guid]::NewGuid().ToString('N'))
    $resolvedPath = Join-Path $probeRoot 'candidate.path'
    $runtimeManager = Join-Path $PSScriptRoot 'manage-coding-llama.ps1'
    $updateArguments = @{ Action = 'Update'; InstallRoot = $InstallRoot; Variant = $Variant; ResolvedPathFile = $resolvedPath; SkipFirewall = $true }
    if ($ReleaseTag) { $updateArguments['ReleaseTag'] = $ReleaseTag }
    & (Join-Path $PSScriptRoot 'manage-llama-server.ps1') @updateArguments
    $binary = [IO.Path]::GetFullPath((Get-Content -LiteralPath $resolvedPath -Raw).Trim())
    $installed = Get-Content -LiteralPath (Join-Path $InstallRoot 'current-release.json') -Raw | ConvertFrom-Json
    # manage-llama-server falls back to the last verified installation when the update fails; that is no Unsloth build.
    if ($null -eq $installed.PSObject.Properties['variant']) {
        throw "The Unsloth update did not complete; the installed runtime is still $($installed.repository) $($installed.releaseTag). See the warning above."
    }
    $installName = "$($installed.releaseTag)-$($installed.variant)"
    $versionRoot = [IO.Path]::GetFullPath((Join-Path $InstallRoot "versions\$installName")).TrimEnd('\') + '\'
    if (-not $binary.StartsWith($versionRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($binary) -ne 'llama-server.exe' -or
        ($ReleaseTag -and [string]$installed.releaseTag -ne $ReleaseTag)) {
        throw "The installer did not resolve the requested build $(if ($ReleaseTag) { $ReleaseTag } else { $installName })."
    }
    Write-Host "Installed build: $installName (upstream $($installed.upstreamTag), $($installed.runtimeLine) $($installed.toolkitVersion))."

    $savedErrorAction = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $version = ((& $binary --version 2>&1 | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine).Trim()
        if ($LASTEXITCODE -ne 0) { throw "llama-server --version failed: $version" }
        $devices = ((& $binary --list-devices 2>&1 | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine).Trim()
        if ($LASTEXITCODE -ne 0 -or ([string]$installed.variant -like 'cuda*' -and $devices -notmatch '(?m)^\s*CUDA[0-9]+:')) {
            throw "The downloaded build did not detect any CUDA devices. $devices"
        }
    } finally { $ErrorActionPreference = $savedErrorAction }
    Write-Host $version
    Write-Host (($devices -split '\r?\n' | Where-Object { $_ -match '^\s*(CUDA|Vulkan)[0-9]+:' }) -join [Environment]::NewLine)

    $ports = @($ProbePort, ($ProbePort + 1))
    if (Get-NetTCPConnection -LocalPort $ports -State Listen -ErrorAction SilentlyContinue) {
        throw "The verification ports $($ports -join ', ') are in use. Choose another -ProbePort."
    }
    try {
        $status = & $runtimeManager -Action Start -ModelRoot $ProbeModelRoot -BinaryPath $binary `
            -StateDirectory $probeRoot -Port $ProbePort -ListenAddress '127.0.0.1'
        if (-not $status.Healthy) { throw 'The Missum model router did not become healthy.' }
        $models = Invoke-RestMethod -Uri "http://127.0.0.1:$ProbePort/v1/models" -TimeoutSec 10
        Write-Host "Missum router health and model listing verified ($(@($models.data | Where-Object { $null -ne $_ }).Count) entries)."
    } finally {
        if (Test-Path -LiteralPath (Join-Path $probeRoot 'supervisor.json') -PathType Leaf) {
            $stopped = & $runtimeManager -Action Stop -StateDirectory $probeRoot -Port $ProbePort -ShutdownTimeoutSeconds 15
            if ($stopped.Running) { throw "Could not stop the isolated verifier. Logs: $probeRoot" }
        }
    }

    # The desktop reads the path file; the stack launcher prefers its environment file. Both are updated
    # together, every unrelated environment setting is kept.
    $previous = & (Join-Path $PSScriptRoot 'manage-llama-server.ps1') -Action Pin -ServerPath $binary -PinDataRoot $paths.DataRoot
    Write-Host "Missum will use $binary the next time its native runtime starts." -ForegroundColor Green
    if ($previous -and -not [string]::Equals($previous, $binary, [StringComparison]::OrdinalIgnoreCase)) { Write-Host "Previous executable: $previous" }
    Write-Host "Verification logs: $probeRoot"
} finally {
    $updateLock.Dispose()
}
