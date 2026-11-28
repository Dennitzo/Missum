#requires -Version 5.1
<#
.SYNOPSIS
Builds the only release asset of one Missum version: artifacts\release\<Version>\Missum-Setup-<Version>.exe.

.DESCRIPTION
Run after windows\build.ps1 -Version <Version>. Packages the AI stack sources
(windows\package-ai-stack.ps1) and compiles the installer, which sets up Missum and the complete local
AI stack on the user's PC. Used locally and by .github\workflows\ci.yml / release.yml.
#>
[CmdletBinding()]
param(
    [ValidatePattern('^$|^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$')]
    [string] $Version,

    [string] $InnoSetupCompiler
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$repositoryRoot = Resolve-MissumRepositoryPath -RelativePath '.'
[xml] $props = Get-Content -LiteralPath (Join-Path $repositoryRoot 'Directory.Build.props') -Raw
$node = $props.SelectSingleNode('/Project/PropertyGroup/Version')
$defaultVersion = if ($node) { $node.InnerText.Trim() } else { '' }
if ([string]::IsNullOrWhiteSpace($Version)) { $Version = $defaultVersion }
$imageVersion = ($Version -split '-', 2)[0]
if ($imageVersion -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version: $Version" }

$portableDirectory = Resolve-MissumRepositoryPath -RelativePath 'artifacts\portable\win-x64'
$portableManifest = $portableDirectory + '.manifest.json'
if (-not (Test-Path -LiteralPath $portableManifest -PathType Leaf)) { throw "Portable build missing. Run windows\build.ps1 -Version $Version first." }
$manifest = Get-Content -LiteralPath $portableManifest -Raw | ConvertFrom-Json
# A build without -Version carries the Directory.Build.props version; any mismatch means a stale build.
$builtVersion = if ($manifest.PSObject.Properties['version'] -and $manifest.version) { [string]$manifest.version } else { $defaultVersion }
if ($builtVersion -ne $Version) { throw "Portable build is version $builtVersion, expected $Version. Run windows\build.ps1 -Version $Version first." }

$releaseDirectory = Assert-MissumArtifactPath -Path (Join-Path $repositoryRoot ("artifacts\release\{0}" -f $Version))
if (Test-Path -LiteralPath $releaseDirectory) { Remove-Item -LiteralPath $releaseDirectory -Recurse -Force }
New-Item -ItemType Directory -Path $releaseDirectory -Force | Out-Null

& (Join-Path $PSScriptRoot 'package-ai-stack.ps1') -Version $imageVersion

$installerArguments = @{ Version = $Version }
if ($InnoSetupCompiler) { $installerArguments.InnoSetupCompiler = $InnoSetupCompiler }
& (Join-Path $PSScriptRoot 'build-installer.ps1') @installerArguments
$installer = Resolve-MissumRepositoryPath -RelativePath ("artifacts\installer\Missum-Setup-{0}.exe" -f $Version)
Copy-Item -LiteralPath $installer -Destination $releaseDirectory

Write-Host ("Release {0}: {1}" -f $Version, $releaseDirectory) -ForegroundColor Green
Get-ChildItem -LiteralPath $releaseDirectory -File | ForEach-Object {
    Write-Host ("  {0} ({1:N1} MB, SHA-256 {2})" -f $_.Name, ($_.Length / 1MB), (Get-MissumFileSha256 -LiteralPath $_.FullName))
}
