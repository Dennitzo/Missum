#requires -Version 5.1
<#
.SYNOPSIS
Runs one UI smoke of Missum in an isolated instance and reports its result.

.DESCRIPTION
Starts a build of Missum with its own data, state and instance key under %TEMP%\Missum-Smoke\<id>, so the user's
data, their running Missum and the AI stack stay untouched. The app runs the chosen smoke on start and writes
native-ui-ready.json (passed) or native-ui-failure.json (failed, with every failed part) into its data folder.
Reports, previews (PNG) and diagnostics are copied to artifacts\validation\smoke-part\<name>; the isolated folder is
removed afterwards.

Without -Scenario and -Variable the app runs its whole UI smoke (every part, also after a failure), the same one
windows\smoke.ps1 runs for a build.

.EXAMPLE
windows\smoke-part.ps1 -Scenario memory-notes
.EXAMPLE
windows\smoke-part.ps1 -Variable TOOLMENU=1 -Build
.EXAMPLE
windows\smoke-part.ps1 -Executable 'artifacts\portable\win-x64\Missum Labs.exe'
#>
[CmdletBinding()]
param(
    # Value of MISSUM_SMOKE_UI_RESPONSIVENESS (for example memory-notes, compaction, lazy-load, focused).
    [string] $Scenario,

    # Further switches of the smoke entry point as NAME=value; NAME stands for MISSUM_SMOKE_UI_<NAME>
    # (for example TOOLMENU=1, MODELHUB=1, COMPANY=<empty work folder>).
    [string[]] $Variable = @(),

    # The build to start. Default: the Debug build of src\Missum.App, else the portable build.
    [string] $Executable,

    # Builds src\Missum.App (Debug, x64) first.
    [switch] $Build,

    # Smokes run with Liquid Glass by default (the look the app is used with).
    [switch] $NoLiquidGlass,

    # Also runs the parts that drive the real mouse pointer (needs the foreground window and an idle desk).
    [switch] $PhysicalInput,

    [ValidateRange(30, 1800)]
    [int] $TimeoutSeconds = 420,

    # Keeps the isolated folder (its path is printed) instead of removing it.
    [switch] $KeepData
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$repository = Resolve-MissumRepositoryPath -RelativePath '.'
if ($Build) {
    Push-Location $repository
    try {
        & dotnet build 'src\Missum.App\Missum.App.csproj' -c Debug -p:Platform=x64 --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "The Debug build of Missum failed (exit code $LASTEXITCODE). Fix the build before running a smoke." }
    }
    finally { Pop-Location }
}
if ([string]::IsNullOrWhiteSpace($Executable)) {
    $debug = @(Get-ChildItem -Path (Join-Path $repository 'src\Missum.App\bin\x64\Debug') -Recurse -File -Filter 'Missum Labs.exe' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending)
    $Executable = if ($debug.Count -gt 0) { $debug[0].FullName } else { Join-Path $repository 'artifacts\portable\win-x64\Missum Labs.exe' }
}
elseif (-not [IO.Path]::IsPathRooted($Executable)) { $Executable = Join-Path $repository $Executable }
$Executable = [IO.Path]::GetFullPath($Executable)
if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) {
    throw "No build of Missum at '$Executable'. Run with -Build or windows\build.ps1 first."
}

$name = if (-not [string]::IsNullOrWhiteSpace($Scenario)) { $Scenario }
    elseif ($Variable.Count -gt 0) { ($Variable[0] -split '=', 2)[0].ToLowerInvariant() }
    else { 'full' }
if ($name -notmatch '^[A-Za-z0-9][A-Za-z0-9-]*$') { throw "Unusable smoke name: $name" }

# The paging part of the whole smoke only accepts this layout: %TEMP%\Missum-Smoke\<32 hex digits>\Data.
$smokeBase = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'Missum-Smoke'))
$smokeRoot = Join-Path $smokeBase ([Guid]::NewGuid().ToString('N'))
$smokeData = Join-Path $smokeRoot 'Data'
New-Item -ItemType Directory -Path $smokeData -Force | Out-Null
$settings = if ($NoLiquidGlass) { '{"language":"de-DE"}' } else { '{"language":"de-DE","isLiquidGlassEnabled":true}' }
[IO.File]::WriteAllText((Join-Path $smokeData 'settings.json'), $settings, (New-Object Text.UTF8Encoding($false)))

$instance = [Guid]::NewGuid().ToString('N')
$environment = @{
    ASSISTANT_PROFILE = 'stable'
    ASSISTANT_DATA_ROOT = $smokeData
    ASSISTANT_INSTANCE_KEY = $instance
    ASSISTANT_NATIVE_STATE_ROOT = (Join-Path $smokeRoot 'NativeRuntime')
    ASSISTANT_SHARED_DATA_ROOT = (Join-Path $smokeRoot 'Shared')
    ASSISTANT_STACK_DATA_ROOT = (Join-Path $smokeRoot 'Stack')
    ASSISTANT_DISABLE_RUNTIME_AUTOSTART = '1'
    MISSUM_DATA_DIRECTORY = $smokeData
    MISSUM_SMOKE_INSTANCE_KEY = $instance
    MISSUM_SMOKE_PHYSICAL_INPUT = $(if ($PhysicalInput) { '1' } else { '0' })
    DOTNET_BUNDLE_EXTRACT_BASE_DIR = (Join-Path $smokeRoot 'Bundle')
}
if (-not [string]::IsNullOrWhiteSpace($Scenario)) { $environment['MISSUM_SMOKE_UI_RESPONSIVENESS'] = $Scenario }
foreach ($entry in $Variable) {
    $pair = $entry -split '=', 2
    if ($pair.Count -ne 2 -or $pair[0] -notmatch '^[A-Za-z][A-Za-z0-9_]*$') { throw "-Variable expects NAME=value, got: $entry" }
    $environment['MISSUM_SMOKE_UI_' + $pair[0].ToUpperInvariant()] = $pair[1]
}

$evidence = Assert-MissumArtifactPath -Path (Join-Path $repository ('artifacts\validation\smoke-part\' + $name))
if (Test-Path -LiteralPath $evidence) { Remove-Item -LiteralPath $evidence -Recurse -Force }
New-Item -ItemType Directory -Path $evidence -Force | Out-Null

$previous = @{}
$process = $null
$passed = $false
$detail = ''
$watch = [Diagnostics.Stopwatch]::StartNew()
try {
    foreach ($key in $environment.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $environment[$key], 'Process')
    }
    $process = Start-Process -FilePath $Executable -WorkingDirectory (Split-Path -Parent $Executable) -PassThru
    $ready = Join-Path $smokeData 'native-ui-ready.json'
    $failure = Join-Path $smokeData 'native-ui-failure.json'
    while ($watch.Elapsed.TotalSeconds -lt $TimeoutSeconds -and -not $process.HasExited -and
        -not (Test-Path -LiteralPath $ready) -and -not (Test-Path -LiteralPath $failure)) {
        Start-Sleep -Milliseconds 300
    }
    # The writer may still be flushing its report.
    Start-Sleep -Milliseconds 700
    if (Test-Path -LiteralPath $failure) {
        $detail = [string](Get-Content -LiteralPath $failure -Raw | ConvertFrom-Json).error
    }
    elseif (Test-Path -LiteralPath $ready) { $passed = $true }
    elseif ($process.HasExited) { $detail = "Missum ended without a result (exit code $($process.ExitCode)). See crash.log in the evidence folder." }
    else { $detail = "No result after $TimeoutSeconds seconds: the smoke hangs or needs a longer -TimeoutSeconds." }
}
finally {
    if ($null -ne $process -and -not $process.HasExited) {
        try { if (-not $process.CloseMainWindow() -or -not $process.WaitForExit(8000)) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } } catch { }
        try { $process.WaitForExit(5000) | Out-Null } catch { }
    }
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
    foreach ($file in @(Get-ChildItem -LiteralPath $smokeData -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in @('.json', '.png') -and $_.Name -ne 'settings.json' })) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $evidence $file.Name) -Force
    }
    $diagnostics = Join-Path $smokeData 'Diagnostics'
    if (Test-Path -LiteralPath $diagnostics) {
        foreach ($file in @(Get-ChildItem -LiteralPath $diagnostics -File -ErrorAction SilentlyContinue | Where-Object { $_.Length -gt 0 -and $_.Length -lt 4MB })) {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $evidence $file.Name) -Force
        }
    }
    if ($KeepData) { Write-Host "Isolated folder kept: $smokeRoot" }
    else {
        for ($attempt = 1; $attempt -le 20 -and (Test-Path -LiteralPath $smokeRoot); $attempt++) {
            try { Remove-Item -LiteralPath $smokeRoot -Recurse -Force -ErrorAction Stop } catch { Start-Sleep -Milliseconds 250 }
        }
    }
}

$files = @(Get-ChildItem -LiteralPath $evidence -File | Sort-Object Name | ForEach-Object { $_.Name })
Write-Host ("Smoke '{0}': {1} after {2} s ({3})" -f $name, $(if ($passed) { 'PASSED' } else { 'FAILED' }), [int]$watch.Elapsed.TotalSeconds, $Executable)
if (-not $passed) { Write-Host $detail }
Write-Host "Evidence ($($files.Count) files): $evidence"
if ($files.Count -gt 0) { Write-Host ('  ' + ($files -join ', ')) }
if (-not $passed) { exit 1 }
