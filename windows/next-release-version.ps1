#requires -Version 5.1
<#
.SYNOPSIS
Prints the next automatic release version (for example 2.0.1) for a green push to main.

.DESCRIPTION
Directory.Build.props holds the base version (Major.Minor.Patch). Each automatic release raises the patch
number of that Major.Minor series by one, based on the existing v<version> tags:
- the series already has tags (v2.0.4 …): highest patch + 1, but never below the base version;
- the series has no tag yet (base raised to 2.1.0 by hand): exactly the base version.
Before the first v tag the releases were published as "build-<n>" with the base version, so the base
version counts as released then and the first automatic version is base + 1.
Prerelease tags (v2.1.0-rc1) are ignored. Used by .github\workflows\ci.yml.
#>
[CmdletBinding()]
param(
    # Tags to consider; defaults to the tags of the local repository (needs a full clone with tags).
    [string[]] $Tags
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path $PSScriptRoot -Parent
[xml] $props = Get-Content -LiteralPath (Join-Path $repositoryRoot 'Directory.Build.props') -Raw
$node = $props.SelectSingleNode('/Project/PropertyGroup/Version')
$base = if ($node) { $node.InnerText.Trim() } else { '' }
if ($base -notmatch '^(\d+)\.(\d+)\.(\d+)$') { throw "Directory.Build.props needs a version of the form 1.2.3, found '$base'." }
$major = [int]$Matches[1]; $minor = [int]$Matches[2]; $basePatch = [int]$Matches[3]

if ($PSBoundParameters.ContainsKey('Tags')) { $allTags = @($Tags) }
else
{
    $allTags = @(git -C $repositoryRoot tag --list)
    if ($LASTEXITCODE -ne 0) { throw 'git tag --list failed.' }
}

$releaseTags = @($allTags | Where-Object { $_ -match '^v\d+\.\d+\.\d+$' })
$seriesPatches = @($releaseTags | ForEach-Object {
        if ($_ -match '^v(\d+)\.(\d+)\.(\d+)$' -and [int]$Matches[1] -eq $major -and [int]$Matches[2] -eq $minor) { [int]$Matches[3] }
    })

if ($seriesPatches.Count -gt 0) { $patch = [Math]::Max(($seriesPatches | Measure-Object -Maximum).Maximum + 1, $basePatch) }
elseif ($releaseTags.Count -eq 0 -and @($allTags | Where-Object { $_ -match '^build-\d+$' }).Count -gt 0) { $patch = $basePatch + 1 }
else { $patch = $basePatch }

'{0}.{1}.{2}' -f $major, $minor, $patch
