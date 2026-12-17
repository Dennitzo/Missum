#requires -Version 5.1
<#
.SYNOPSIS
Sends the next prompt to a scenario started with run-scenario.ps1 -FollowUps, or ends it with -End.
Without -Run the newest run folder below artifacts\model-bridge\runs is used.
#>
[CmdletBinding()]
param(
    [string] $Prompt,
    [string] $PromptFile,
    [string] $Run,
    [switch] $End
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if ([string]::IsNullOrWhiteSpace($Run)) {
    $Run = (Get-ChildItem -LiteralPath (Join-Path $repository 'artifacts\model-bridge\runs') -Directory | Sort-Object Name | Select-Object -Last 1).FullName
}
if ($End) {
    [IO.File]::WriteAllText((Join-Path $Run 'end'), '')
    Write-Host "End requested: $Run"
    return
}
if (-not [string]::IsNullOrWhiteSpace($PromptFile)) { $Prompt = (Get-Content -LiteralPath $PromptFile -Raw -Encoding UTF8).Trim() }
if ([string]::IsNullOrWhiteSpace($Prompt)) { throw 'A prompt is required (-Prompt or -PromptFile).' }
$turns = @(Get-ChildItem -LiteralPath $Run -Filter 'turn-*.json').Count
if ($turns -eq 0) { throw "No finished run in $Run yet: the first prompt is still being worked on." }
$target = Join-Path $Run ("prompt-{0}.txt" -f ($turns + 1))
if (Test-Path -LiteralPath $target) { throw "The prompt for run $($turns + 1) was already sent." }
# Written under another name and renamed, so the app never reads half a prompt.
$temporary = $target + '.tmp'
[IO.File]::WriteAllText($temporary, $Prompt, (New-Object Text.UTF8Encoding($false)))
Move-Item -LiteralPath $temporary -Destination $target
Write-Host "Prompt $($turns + 1) sent: $target"
