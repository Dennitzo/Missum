#requires -Version 5.1
<#
.SYNOPSIS
Installs the program that draws Missum's images and videos: the pinned stable-diffusion.cpp build with its CUDA libraries.

.DESCRIPTION
Downloads the release archives named below from GitHub (length and SHA-256 checked, resumable), unpacks them next to
each other and moves the finished folder to <InstallRoot>\versions\<release>. A build that is already there is kept,
so the script can run any number of times. The Missum installer calls it for "Bild- und Videogenerierung"; otherwise the
native supervisor (workers\coding\image_runtime.py) calls it as soon as an image or video model is installed.
The models themselves come from Missum's Model Hub.
#>
[CmdletBinding()]
param(
    [string] $InstallRoot = (Join-Path $env:LOCALAPPDATA 'Missum\NativeRuntime\stable-diffusion.cpp')
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$Release = 'master-1307-0a45f1e'
$DownloadRoot = "https://github.com/leejet/stable-diffusion.cpp/releases/download/$Release"
$Archives = @(
    [pscustomobject]@{ Name = 'sd-master-0a45f1e-bin-win-cuda12-x64.zip'; Length = 450331959L; Sha256 = 'b5af0f0f6ef5e758646ff217bada1ac2a922890c9ffab1871120efcd1a9f51c7' },
    [pscustomobject]@{ Name = 'cudart-sd-bin-win-cu12-x64.zip'; Length = 563452046L; Sha256 = 'fe20366827d357c00797eebb58244dddab7fd9a348d70090c3871004c320f38d' }
)
$RequiredFiles = @('sd-server.exe', 'ggml-cuda.dll', 'cudart64_12.dll')
# Both archives (1.0 GB) and the unpacked build (1.4 GB) exist side by side for a moment.
$RequiredSpace = 2600MB

function Test-Build {
    param([string] $Directory)
    return @($RequiredFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $Directory $_) -PathType Leaf) }).Count -eq 0
}

function Enter-InstallLock {
    # The installer and the supervisor may ask at the same time; the second one finds the finished build.
    $path = Join-Path $InstallRoot 'install.lock'
    $deadline = [DateTimeOffset]::Now.AddMinutes(90)
    while ([DateTimeOffset]::Now -lt $deadline) {
        try { return [IO.File]::Open($path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
        catch [IO.IOException] { Start-Sleep -Milliseconds 500 }
    }
    throw "Eine andere Installation der Laufzeit für Bilder und Videos ist nicht fertig geworden ($path)."
}

function Save-Archive {
    param($Archive, [string] $Path)
    if ((Test-Path -LiteralPath $Path -PathType Leaf) -and (Get-Item -LiteralPath $Path).Length -gt $Archive.Length) {
        Remove-Item -LiteralPath $Path -Force
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf) -or (Get-Item -LiteralPath $Path).Length -lt $Archive.Length) {
        Write-Host "Lade $($Archive.Name) ..." -ForegroundColor Cyan
        & curl.exe --location --fail --silent --show-error --retry 8 --retry-all-errors --retry-delay 5 --connect-timeout 30 `
            --speed-limit 1024 --speed-time 120 --continue-at - --user-agent 'Missum-Installer' --output $Path "$DownloadRoot/$($Archive.Name)"
        if ($LASTEXITCODE -ne 0) { throw "Der Download von $($Archive.Name) ist fehlgeschlagen (curl $LASTEXITCODE)." }
    }
    if ((Get-Item -LiteralPath $Path).Length -ne $Archive.Length -or
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Archive.Sha256) {
        Remove-Item -LiteralPath $Path -Force
        throw "Die geladene Datei $($Archive.Name) ist nicht die erwartete (SHA-256)."
    }
}

$lock = $null
$staging = $null
try {
    $InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
    $target = Join-Path (Join-Path $InstallRoot 'versions') $Release
    if (Test-Build $target) {
        Write-Host "stable-diffusion.cpp $Release ist installiert: $target" -ForegroundColor DarkGray
        exit 0
    }
    New-Item -ItemType Directory -Path $InstallRoot -Force | Out-Null
    $lock = Enter-InstallLock
    if (-not (Test-Build $target)) {
        if (Test-Path -LiteralPath $target) { throw "Unter $target liegt ein unvollständiger Build. Entferne den Ordner und versuche es erneut." }
        $free = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($InstallRoot)).AvailableFreeSpace
        if ($free -lt $RequiredSpace) { throw ('Für die Laufzeit für Bilder und Videos fehlt Speicherplatz: {0:N1} GB frei, {1:N1} GB nötig.' -f ($free / 1GB), ($RequiredSpace / 1GB)) }

        $downloads = Join-Path $InstallRoot 'downloads'
        New-Item -ItemType Directory -Path $downloads -Force | Out-Null
        foreach ($archive in $Archives) { Save-Archive $archive (Join-Path $downloads $archive.Name) }

        $staging = Join-Path $InstallRoot ('staging-' + [Guid]::NewGuid().ToString('N'))
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        foreach ($archive in $Archives) { [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $downloads $archive.Name), $staging) }
        if (-not (Test-Build $staging)) { throw "Das Paket stable-diffusion.cpp $Release ist unvollständig." }
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        Move-Item -LiteralPath $staging -Destination $target
        $staging = $null
        foreach ($archive in $Archives) { Remove-Item -LiteralPath (Join-Path $downloads $archive.Name) -Force -ErrorAction SilentlyContinue }
    }
    Write-Host "stable-diffusion.cpp $Release ist bereit: $target" -ForegroundColor Green
    exit 0
} catch {
    # One line without PowerShell's error frame: the supervisor shows it to the user.
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
} finally {
    if ($staging -and (Test-Path -LiteralPath $staging)) { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue }
    if ($lock) { $lock.Dispose() }
}
