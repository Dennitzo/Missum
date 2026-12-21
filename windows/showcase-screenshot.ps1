#requires -Version 5.1
<#
.SYNOPSIS
Takes a screenshot of the Missum window with prepared example content (for the README and the website).

.DESCRIPTION
Starts a build of Missum in an isolated instance (own data, state and instance key under
%TEMP%\Missum-Smoke\<id>), so the user's data, their running Missum and the AI stack stay untouched. No model is
started. The app reads the content file, creates the project and session from it, shows a run with tool calls,
work plan, subagents, sources, background processes, changes and context use, and saves a picture of its own
window. The script copies it to -Output, closes the instance and removes the isolated folder.

Content file (JSON, see windows\showcase\relativity.json):
  windowWidth, windowHeight   window size in logical pixels (default 1440 x 860)
  scale                       render scale of the picture (1-4, default 1; 2 gives a sharp picture on a 100 % monitor)
  chatMode                    claudescience | coding | general (default claudescience)
  project, title              project folder name (sidebar, outputs) and session title
  prompt                      the user's message
  paragraphs                  the assistant's answer, one string per paragraph (Markdown and $LaTeX$)
  running, minutesRunning     whether the run is still working (stop button, live processes) and for how long
  contextUsed, contextLimit   context indicator in tokens (used / limit = fill level)
  tools                       tool calls: tool, afterParagraph (0 = before the first paragraph), status
                              (completed | running | failed), input, output (as the tool returns it).
                              web.search / web.fetch count as sources; running coding.command as background processes;
                              coding.updatePlan shows a work plan receipt.
  subagents                   title, reply, optional sourceUrl/sourceTitle, running, contextUsed
  subagentAfterParagraph      where the subagent calls appear in the answer
  plan                        work plan steps: title, status (completed | in_progress | pending)
  changes                     changed files: path, added, removed

.EXAMPLE
windows\showcase-screenshot.ps1 -Build
.EXAMPLE
windows\showcase-screenshot.ps1 -Content windows\showcase\my-content.json -Theme Dark -Output artifacts\showcase.png
#>
[CmdletBinding()]
param(
    # Content file (JSON). Relative paths start at the repository.
    [string] $Content = 'windows\showcase\relativity.json',

    # Where the picture goes. Relative paths start at the repository. Overwrites an existing file.
    [string] $Output = 'Missum.png',

    [ValidateSet('Light', 'Dark')]
    [string] $Theme = 'Light',

    # Accent colour as #RRGGBB.
    [ValidatePattern('^#[0-9A-Fa-f]{6}$')]
    [string] $AccentColor = '#4C8DFF',

    [ValidateSet('en-US', 'de-DE')]
    [string] $Language = 'en-US',

    [switch] $NoLiquidGlass,

    # Model shown in the composer. Default: the model selected in the user's own Missum settings (read only).
    [string] $Model,

    # Builds the portable test build into artifacts\portable-smoke\win-x64 first (windows\build.ps1).
    [switch] $Build,

    # The build to start. Default: artifacts\portable-smoke\win-x64\Missum Labs.exe.
    [string] $Executable,

    # Leaves the window open after the picture for a look by hand; close it yourself.
    [switch] $KeepOpen,

    [ValidateRange(30, 1800)]
    [int] $TimeoutSeconds = 300
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$repository = Resolve-MissumRepositoryPath -RelativePath '.'
function Resolve-RepositoryFile([string] $path) {
    if ([IO.Path]::IsPathRooted($path)) { return [IO.Path]::GetFullPath($path) }
    return [IO.Path]::GetFullPath((Join-Path $repository $path))
}
# The window capture can contain the invisible resize border as solid black rows and columns at its edges.
function Save-WithoutBlackEdges([string] $Source, [string] $Destination) {
    Add-Type -AssemblyName System.Drawing
    $image = [Drawing.Bitmap]::FromFile($Source)
    try {
        $width = $image.Width; $height = $image.Height
        $isBlack = { param($x, $y) $pixel = $image.GetPixel($x, $y); $pixel.R -lt 12 -and $pixel.G -lt 12 -and $pixel.B -lt 12 }
        $columnBlack = { param($x) for ($y = 0; $y -lt $height; $y += 3) { if (-not (& $isBlack $x $y)) { return $false } }; $true }
        $rowBlack = { param($y) for ($x = 0; $x -lt $width; $x += 3) { if (-not (& $isBlack $x $y)) { return $false } }; $true }
        $left = 0; while ($left -lt $width / 4 -and (& $columnBlack $left)) { $left++ }
        $right = $width - 1; while ($right -gt $width * 3 / 4 -and (& $columnBlack $right)) { $right-- }
        $top = 0; while ($top -lt $height / 4 -and (& $rowBlack $top)) { $top++ }
        $bottom = $height - 1; while ($bottom -gt $height * 3 / 4 -and (& $rowBlack $bottom)) { $bottom-- }
        $area = New-Object Drawing.Rectangle $left, $top, ($right - $left + 1), ($bottom - $top + 1)
        $cropped = $image.Clone($area, $image.PixelFormat)
        try { $cropped.Save($Destination, [Drawing.Imaging.ImageFormat]::Png) } finally { $cropped.Dispose() }
        if ($area.Width -ne $width -or $area.Height -ne $height) {
            Write-Host "Black window edges removed: $width x $height -> $($area.Width) x $($area.Height)"
        }
    }
    finally { $image.Dispose() }
}

$Content = Resolve-RepositoryFile $Content
$Output = Resolve-RepositoryFile $Output
if (-not (Test-Path -LiteralPath $Content -PathType Leaf)) { throw "No content file at '$Content'." }
Get-Content -LiteralPath $Content -Raw -Encoding UTF8 | ConvertFrom-Json | Out-Null

$smokeOutput = Join-Path $repository 'artifacts\portable-smoke\win-x64'
if ($Build) {
    # A separate output folder: the user's Missum may be running from artifacts\portable\win-x64.
    & (Join-Path $PSScriptRoot 'build.ps1') -PortableOutputDirectory $smokeOutput
    if ($LASTEXITCODE -ne 0) { throw "windows\build.ps1 failed (exit code $LASTEXITCODE)." }
}
$Executable = if ([string]::IsNullOrWhiteSpace($Executable)) { Join-Path $smokeOutput 'Missum Labs.exe' } else { Resolve-RepositoryFile $Executable }
if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) { throw "No build of Missum at '$Executable'. Run with -Build first." }

if ([string]::IsNullOrWhiteSpace($Model)) {
    $userSettings = Join-Path $env:LOCALAPPDATA 'Missum\settings.json'
    if (Test-Path -LiteralPath $userSettings) {
        try { $Model = [string](Get-Content -LiteralPath $userSettings -Raw -Encoding UTF8 | ConvertFrom-Json).selectedModel } catch { $Model = '' }
    }
}

# The isolated layout the smoke entry point accepts: %TEMP%\Missum-Smoke\<32 hex digits>\Data.
$smokeBase = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'Missum-Smoke'))
$smokeRoot = Join-Path $smokeBase ([Guid]::NewGuid().ToString('N'))
$smokeData = Join-Path $smokeRoot 'Data'
New-Item -ItemType Directory -Path $smokeData -Force | Out-Null
$settings = [ordered]@{
    language = $Language
    theme = $Theme.ToLowerInvariant()
    accentColor = $AccentColor
    isLiquidGlassEnabled = -not $NoLiquidGlass
    assistantOutputsVisible = $true
}
if (-not [string]::IsNullOrWhiteSpace($Model)) { $settings['selectedModel'] = $Model }
[IO.File]::WriteAllText((Join-Path $smokeData 'settings.json'), ($settings | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))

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
    MISSUM_SMOKE_PHYSICAL_INPUT = '0'
    MISSUM_SMOKE_UI_SHOWCASE = $Content
    DOTNET_BUNDLE_EXTRACT_BASE_DIR = (Join-Path $smokeRoot 'Bundle')
}

$previous = @{}
$process = $null
$detail = ''
$picture = Join-Path $smokeData 'showcase.png'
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
    Start-Sleep -Milliseconds 700
    if (Test-Path -LiteralPath $failure) { $detail = [string](Get-Content -LiteralPath $failure -Raw | ConvertFrom-Json).error }
    elseif (-not (Test-Path -LiteralPath $picture)) {
        $detail = if ($process.HasExited) { "Missum ended without a picture (exit code $($process.ExitCode))." }
            else { "No picture after $TimeoutSeconds seconds." }
    }
    else {
        New-Item -ItemType Directory -Path (Split-Path -Parent $Output) -Force | Out-Null
        Save-WithoutBlackEdges -Source $picture -Destination $Output
        $report = Join-Path $smokeData 'native-showcase.json'
        if (Test-Path -LiteralPath $report) { Write-Host (Get-Content -LiteralPath $report -Raw) }
    }
}
finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
    if ($KeepOpen -and $null -ne $process -and -not $process.HasExited -and -not $detail) {
        Write-Host "Window left open (process $($process.Id)). Isolated folder to remove afterwards: $smokeRoot"
    }
    else {
        # Only the instance this script started, never the user's own Missum.
        if ($null -ne $process -and -not $process.HasExited) {
            try { if (-not $process.CloseMainWindow() -or -not $process.WaitForExit(8000)) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } } catch { }
            try { $process.WaitForExit(5000) | Out-Null } catch { }
        }
        for ($attempt = 1; $attempt -le 20 -and (Test-Path -LiteralPath $smokeRoot); $attempt++) {
            try { Remove-Item -LiteralPath $smokeRoot -Recurse -Force -ErrorAction Stop } catch { Start-Sleep -Milliseconds 250 }
        }
    }
}

if ($detail) { Write-Host "Showcase FAILED after $([int]$watch.Elapsed.TotalSeconds) s: $detail"; exit 1 }
Write-Host "Showcase written to $Output ($([int]$watch.Elapsed.TotalSeconds) s, $Executable)"
