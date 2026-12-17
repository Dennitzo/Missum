#requires -Version 5.1
<#
.SYNOPSIS
Helper of run-scenario.ps1: saves each screen the scenario smoke announces (browser-N.json holds the
window rectangle) as browser-N.png and acknowledges it with browser-N.done. Ends with the app.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $Run,
    [Parameter(Mandatory = $true)][int] $ProcessId
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Drawing

while ($true) {
    foreach ($announcement in @(Get-ChildItem -LiteralPath $Run -Filter 'browser-*.json' -ErrorAction SilentlyContinue)) {
        if ($announcement.BaseName -notmatch '^browser-\d+$') { continue }
        $done = Join-Path $Run ($announcement.BaseName + '.done')
        if (Test-Path -LiteralPath $done) { continue }
        try {
            $area = Get-Content -LiteralPath $announcement.FullName -Raw | ConvertFrom-Json
            $bitmap = New-Object Drawing.Bitmap ([int]$area.width), ([int]$area.height)
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.CopyFromScreen([int]$area.x, [int]$area.y, 0, 0, $bitmap.Size)
                $bitmap.Save((Join-Path $Run ($announcement.BaseName + '.png')), [Drawing.Imaging.ImageFormat]::Png)
            } finally {
                $graphics.Dispose()
                $bitmap.Dispose()
            }
        } catch {
            # A failed picture must not stop the scenario: the smoke only waits for the acknowledgement.
            [IO.File]::AppendAllText((Join-Path $Run 'capture-errors.txt'), $_.Exception.Message + [Environment]::NewLine)
        }
        [IO.File]::WriteAllText($done, '')
    }
    if ($null -eq (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 250
}
