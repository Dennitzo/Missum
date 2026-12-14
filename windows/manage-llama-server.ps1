#requires -Version 5.1
[CmdletBinding()]
param(
    # Update: install the latest (or -ReleaseTag) Unsloth build. Setup (installer): install the build for this PC,
    # check the GPUs and pin it. Pin: make -ServerPath the executable Missum and the stack launcher use.
    [ValidateSet('Start', 'Stop', 'Status', 'Update', 'Setup', 'Pin', 'ConfigureFirewall')]
    [string] $Action = 'Start',

    # Required for -Action Start (one GGUF file); the Missum app uses the router via manage-coding-llama.ps1.
    [string] $ModelPath,

    [string] $InstallRoot = (Join-Path $env:LOCALAPPDATA 'Missum-LlamaServer'),

    [ValidateRange(1, 65535)]
    [int] $Port = 8081,

    [ValidateRange(512, 1048576)]
    [int] $ContextSize = 65536,

    # Build variant of the Unsloth release: 'auto' picks the CUDA bundle for the installed NVIDIA GPUs and driver
    # (from the release's llama-prebuilt-manifest.json); otherwise the asset suffix, e.g. cuda13-older, cuda12-portable, vulkan, cpu.
    [ValidatePattern('^(auto|[a-z0-9]+(-[A-Za-z0-9]+)*)$')]
    [string] $Variant = 'auto',

    # Release of unslothai/llama.cpp, e.g. b13019-mix-d3b4684; empty = the latest release.
    [ValidatePattern('^b[0-9]+(-[A-Za-z0-9]+)*$')]
    [string] $ReleaseTag,

    [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')]
    [string] $Repository = 'unslothai/llama.cpp',

    [string] $TensorSplit = '1,1',

    [string] $ResolvedPathFile,

    # For -Action Pin: the llama-server.exe to use.
    [string] $ServerPath,

    # Data root of the AI stack that holds native-llama-server.path and stack.env (default: ASSISTANT_STACK_DATA_ROOT or %ProgramData%\Missum-AI-Stack).
    [string] $PinDataRoot,

    [string] $GitHubApiBase = 'https://api.github.com',

    [switch] $SkipFirewall,

    [ValidateRange(1, 3600)]
    [int] $StartupTimeoutSeconds = 1200
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

# Missum uses Unsloth's llama.cpp builds (-Repository, default unslothai/llama.cpp): upstream llama.cpp plus
# Unsloth's model support, published as digest-verified prebuilds with a manifest of their CUDA lines and GPU architectures.
$firewallRuleName = "Missum llama.cpp Server $Port (Private LAN)"
$pidPath = Join-Path $InstallRoot 'llama-server.pid'
$statePath = Join-Path $InstallRoot 'server-state.json'
$logDirectory = Join-Path $InstallRoot 'logs'
$updateLock = $null

function Enter-UpdateLock {
    New-Item -ItemType Directory -Path $InstallRoot -Force | Out-Null
    $lockPath = Join-Path $InstallRoot 'update.lock'
    $deadline = [DateTimeOffset]::Now.AddMinutes(2)
    while ([DateTimeOffset]::Now -lt $deadline) {
        try {
            return [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        } catch [IO.IOException] {
            Start-Sleep -Milliseconds 500
        }
    }
    throw "Another llama.cpp update still owns '$lockPath'."
}

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal] $identity
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Invoke-GitHubRequest {
    param([Parameter(Mandatory = $true)] [string] $Uri)

    $headers = @{
        Accept = 'application/vnd.github+json'
        'User-Agent' = 'Missum-llama-server-installer'
        'X-GitHub-Api-Version' = '2022-11-28'
    }
    # Shared CI runners hit the anonymous API rate limit; GitHub Actions provides a token for its own API.
    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN) -and $Uri.StartsWith('https://api.github.com/', [StringComparison]::OrdinalIgnoreCase)) {
        $headers['Authorization'] = 'Bearer ' + $env:GITHUB_TOKEN
    }
    return Invoke-RestMethod -Uri $Uri -Headers $headers -TimeoutSec 60
}

function Get-Utf8ResponseText {
    param([Parameter(Mandatory = $true)] $Response)

    if ($Response.Content -is [byte[]]) {
        return [Text.Encoding]::UTF8.GetString([byte[]] $Response.Content)
    }
    return [string] $Response.Content
}

function Get-LatestBinaryRelease {
    $apiBase = $GitHubApiBase.TrimEnd('/')
    if (-not [string]::IsNullOrWhiteSpace($ReleaseTag)) {
        $selectedRelease = Invoke-GitHubRequest -Uri "$apiBase/repos/$repository/releases/tags/$ReleaseTag"
        if (-not [string]::Equals([string]$selectedRelease.tag_name, $ReleaseTag, [StringComparison]::Ordinal)) {
            throw "GitHub returned a different release than the explicitly selected '$ReleaseTag'."
        }
        return $selectedRelease
    }
    $release = Invoke-GitHubRequest -Uri "$apiBase/repos/$repository/releases/latest"
    $pointerAsset = @($release.assets | Where-Object { $_.name -eq 'nightly-tag.txt' } | Select-Object -First 1)
    if ($pointerAsset.Count -eq 0) {
        return $release
    }

    $pointerResponse = Invoke-WebRequest -Uri $pointerAsset[0].browser_download_url -UseBasicParsing -TimeoutSec 60
    $tag = (Get-Utf8ResponseText -Response $pointerResponse).Trim()
    if ([string]::IsNullOrWhiteSpace($tag) -or $tag -notmatch '^[A-Za-z0-9._-]+$') {
        throw "The llama.cpp nightly release pointer returned an invalid tag: '$tag'."
    }

    return Invoke-GitHubRequest -Uri "$apiBase/repos/$repository/releases/tags/$tag"
}

function Get-RequiredAsset {
    param(
        [Parameter(Mandatory = $true)] $Release,
        [Parameter(Mandatory = $true)] [string] $Name
    )

    $asset = @($Release.assets | Where-Object { $_.name -eq $Name } | Select-Object -First 1)
    if ($asset.Count -ne 1) {
        throw "The release '$($Release.tag_name)' does not contain '$Name'."
    }
    return $asset[0]
}

function Assert-AssetDigest {
    param(
        [Parameter(Mandatory = $true)] $Asset,
        [Parameter(Mandatory = $true)] [string] $Path
    )

    $digest = [string] $Asset.digest
    if ([string]::IsNullOrWhiteSpace($digest)) {
        throw "GitHub did not publish a SHA-256 digest for '$($Asset.name)'. Automatic installation was refused."
    }
    if ($digest -notmatch '^sha256:(?<hash>[0-9a-fA-F]{64})$') {
        throw "Unsupported GitHub asset digest: $digest"
    }

    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if (-not [string]::Equals($actual, $Matches.hash, [StringComparison]::OrdinalIgnoreCase)) {
        throw "SHA-256 mismatch for '$Path'. Expected $($Matches.hash), got $actual."
    }
}

function Receive-ReleaseAsset {
    param(
        [Parameter(Mandatory = $true)] $Asset,
        [Parameter(Mandatory = $true)] [string] $Destination
    )

    if (Test-Path -LiteralPath $Destination -PathType Leaf) {
        $existing = Get-Item -LiteralPath $Destination
        if ($existing.Length -eq [long] $Asset.size) {
            Assert-AssetDigest -Asset $Asset -Path $Destination
            Write-Host "Release asset already present: $Destination" -ForegroundColor DarkGray
            return
        }
        throw "An incomplete release asset exists at '$Destination'. Remove it before retrying."
    }

    $partial = "$Destination.part"
    if (-not (Test-Path -LiteralPath $partial -PathType Leaf)) {
        New-Item -ItemType File -Path $partial -Force | Out-Null
    }
    if ((Get-Item -LiteralPath $partial).Length -gt [long] $Asset.size) {
        $quarantine = "$partial.corrupt-" + [DateTimeOffset]::UtcNow.ToString('yyyyMMddHHmmss')
        Move-Item -LiteralPath $partial -Destination $quarantine
        New-Item -ItemType File -Path $partial -Force | Out-Null
        Write-Warning "An oversized partial download was quarantined as '$quarantine'."
    }

    Write-Host "Downloading $($Asset.name) ..." -ForegroundColor Cyan
    & curl.exe @(
        '--location',
        '--fail',
        '--silent',
        '--show-error',
        '--retry', '8',
        '--retry-all-errors',
        '--retry-delay', '5',
        '--connect-timeout', '30',
        '--speed-limit', '1024',
        '--speed-time', '120',
        '--continue-at', '-',
        '--output', $partial,
        [string] $Asset.browser_download_url
    )
    if ($LASTEXITCODE -ne 0) {
        throw "Download failed with curl exit code ${LASTEXITCODE}: $($Asset.name)"
    }
    if ((Get-Item -LiteralPath $partial).Length -ne [long] $Asset.size) {
        throw "Downloaded asset length does not match GitHub metadata: $($Asset.name)"
    }

    Assert-AssetDigest -Asset $Asset -Path $partial
    Move-Item -LiteralPath $partial -Destination $Destination
}

function Get-NvidiaEnvironment {
    # Compute capabilities of all NVIDIA GPUs and the highest CUDA version the driver supports.
    $smi = Get-Command 'nvidia-smi.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $smi) {
        # The installer's process may run without the driver folder on its PATH.
        $system = Join-Path $env:SystemRoot 'System32\nvidia-smi.exe'
        if (Test-Path -LiteralPath $system -PathType Leaf) { $smi = Get-Command $system -ErrorAction SilentlyContinue }
    }
    if ($null -eq $smi) { return $null }
    $savedErrorAction = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $capabilities = @(& $smi.Source '--query-gpu=compute_cap' '--format=csv,noheader' 2>$null | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_ -match '^[0-9]+\.[0-9]+$' })
        $header = ((& $smi.Source 2>$null) | Out-String)
    } finally { $ErrorActionPreference = $savedErrorAction }
    if ($capabilities.Count -eq 0) { return $null }
    # Drivers up to 5xx print "CUDA Version: 12.9", newer ones "CUDA UMD Version: 13.5".
    $driverCuda = if ($header -match 'CUDA(?:\s+UMD)?\s+Version:\s*(?<major>[0-9]+)\.(?<minor>[0-9]+)') { [int]$Matches.major } else { 0 }
    return [pscustomobject]@{
        Sms = @($capabilities | ForEach-Object { $_.Replace('.', '') } | Select-Object -Unique)
        DriverCudaMajor = $driverCuda
    }
}

function Get-Field {
    # Manifest entries differ by kind (ROCm builds have no CUDA line); strict mode must not trip over that.
    param($Object, [string] $Name)
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Select-ReleaseArtifact {
    param(
        [Parameter(Mandatory = $true)] $Manifest,
        [Parameter(Mandatory = $true)] [string] $Tag
    )
    $artifacts = @($Manifest.artifacts | Where-Object { ([string](Get-Field $_ 'asset_name')) -like "app-$Tag-windows-x64-*.zip" } | ForEach-Object {
            [pscustomobject]@{
                asset_name = [string](Get-Field $_ 'asset_name')
                install_kind = [string](Get-Field $_ 'install_kind')
                runtime_line = [string](Get-Field $_ 'runtime_line')
                coverage_class = [string](Get-Field $_ 'coverage_class')
                supported_sms = @(Get-Field $_ 'supported_sms' | Where-Object { $null -ne $_ } | ForEach-Object { [string]$_ })
                rank = [int](Get-Field $_ 'rank')
                toolkit_version = [string](Get-Field $_ 'toolkit_version')
            }
        })
    if ($Variant -ne 'auto') {
        $chosen = @($artifacts | Where-Object { [string]$_.asset_name -eq "app-$Tag-windows-x64-$Variant.zip" } | Select-Object -First 1)
        if ($chosen.Count -ne 1) { throw "The release '$Tag' has no Windows x64 build '$Variant'." }
        return [pscustomobject]@{ Artifact = $chosen[0]; Variant = $Variant }
    }
    $nvidia = Get-NvidiaEnvironment
    if ($null -eq $nvidia) {
        throw 'No NVIDIA GPU was found. Choose a build explicitly with -Variant (e.g. vulkan or cpu).'
    }
    $candidates = @($artifacts | Where-Object {
            $artifact = $_
            $runtime = [string]$artifact.runtime_line
            $artifact.install_kind -eq 'windows-cuda' -and $runtime -match '^cuda(?<major>[0-9]+)$' -and
                [int]$Matches.major -le $nvidia.DriverCudaMajor -and
                @($nvidia.Sms | Where-Object { @($artifact.supported_sms) -notcontains $_ }).Count -eq 0
        })
    if ($candidates.Count -eq 0) {
        throw "No CUDA build of '$Tag' supports these GPUs (sm $($nvidia.Sms -join ', '), driver CUDA $($nvidia.DriverCudaMajor)). Choose one with -Variant."
    }
    # Newest CUDA line the driver runs, then the bundle built for exactly these architectures (smaller than portable), then Unsloth's rank.
    $chosen = $candidates | Sort-Object `
        @{ Expression = { [int]([string]$_.runtime_line).Substring(4) }; Descending = $true }, `
        @{ Expression = { [string]$_.coverage_class -eq 'portable' }; Descending = $false }, `
        @{ Expression = { [int]$_.rank }; Descending = $true } | Select-Object -First 1
    $suffix = ([string]$chosen.asset_name).Substring("app-$Tag-windows-x64-".Length)
    return [pscustomobject]@{ Artifact = $chosen; Variant = $suffix.Substring(0, $suffix.Length - '.zip'.Length) }
}

function Install-LatestLlamaServer {
    New-Item -ItemType Directory -Path $InstallRoot -Force | Out-Null
    $release = Get-LatestBinaryRelease
    $tag = [string] $release.tag_name
    if ($tag -notmatch '^[A-Za-z0-9._-]+$') {
        throw "The release contains an invalid tag: '$tag'."
    }

    $downloadDirectory = Join-Path $InstallRoot 'downloads'
    New-Item -ItemType Directory -Path $downloadDirectory -Force | Out-Null
    # The release manifest names every build with its CUDA line and GPU architectures; it is digest-verified like every asset.
    $manifestAsset = Get-RequiredAsset -Release $release -Name 'llama-prebuilt-manifest.json'
    $manifestFile = Join-Path $downloadDirectory "$tag-llama-prebuilt-manifest.json"
    Receive-ReleaseAsset -Asset $manifestAsset -Destination $manifestFile
    $manifest = Get-Content -LiteralPath $manifestFile -Raw -Encoding UTF8 | ConvertFrom-Json
    if ([string]$manifest.resolved_source_ref -ne $tag) {
        throw "The release manifest describes '$($manifest.resolved_source_ref)', not '$tag'."
    }
    $selection = Select-ReleaseArtifact -Manifest $manifest -Tag $tag
    $variantName = [string] $selection.Variant
    $binaryName = [string] $selection.Artifact.asset_name
    $binaryAsset = Get-RequiredAsset -Release $release -Name $binaryName
    $installName = "$tag-$variantName"
    $versionDirectory = Join-Path (Join-Path $InstallRoot 'versions') $installName
    $binaryZip = Join-Path $downloadDirectory $binaryName
    Write-Host "Unsloth llama.cpp $tag (upstream $($manifest.upstream_tag)), build $variantName." -ForegroundColor Cyan

    $installedServer = Get-ChildItem -LiteralPath $versionDirectory -Filter 'llama-server.exe' -File -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $installedServer) {
        if (Test-Path -LiteralPath $versionDirectory) {
            throw "An incomplete version directory exists: $versionDirectory"
        }

        Receive-ReleaseAsset -Asset $binaryAsset -Destination $binaryZip
        $staging = Join-Path (Join-Path $InstallRoot 'staging') ("$installName-" + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $staging -Force | Out-Null
        Expand-Archive -LiteralPath $binaryZip -DestinationPath $staging -Force
        $stagedServer = Get-ChildItem -LiteralPath $staging -Filter 'llama-server.exe' -File -Recurse | Select-Object -First 1
        if ($null -eq $stagedServer) {
            throw "The Unsloth build archive did not contain llama-server.exe."
        }
        if ($variantName -like 'cuda*' -and
            @(Get-ChildItem -LiteralPath $stagedServer.Directory.FullName -Filter 'ggml-cuda*.dll' -File).Count -eq 0) {
            throw "The CUDA build archive '$binaryName' has no ggml-cuda library next to llama-server.exe."
        }

        New-Item -ItemType Directory -Path (Split-Path $versionDirectory -Parent) -Force | Out-Null
        Move-Item -LiteralPath $staging -Destination $versionDirectory
        $installedServer = Get-ChildItem -LiteralPath $versionDirectory -Filter 'llama-server.exe' -File -Recurse | Select-Object -First 1
    }

    $serverSha256 = (Get-FileHash -LiteralPath $installedServer.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $previousManifestPath = Join-Path $InstallRoot 'current-release.json'
    $previousManifest = if (Test-Path -LiteralPath $previousManifestPath -PathType Leaf) {
        try { Get-Content -LiteralPath $previousManifestPath -Raw | ConvertFrom-Json } catch { $null }
    } else { $null }
    $previousServerHash = if ($null -ne $previousManifest -and
        $null -ne $previousManifest.PSObject.Properties['serverSha256']) { [string]$previousManifest.serverSha256 } else { '' }
    $previousVariant = if ($null -ne $previousManifest -and
        $null -ne $previousManifest.PSObject.Properties['variant']) { [string]$previousManifest.variant } else { '' }
    if ($null -ne $previousManifest -and [string]$previousManifest.releaseTag -eq $tag -and $previousVariant -eq $variantName -and
        -not [string]::IsNullOrWhiteSpace($previousServerHash)) {
        if (-not [string]::Equals($serverSha256, $previousServerHash, [StringComparison]::OrdinalIgnoreCase)) {
            throw "The installed llama-server.exe differs from the verified manifest for '$installName'."
        }
    } else {
        if (-not (Test-Path -LiteralPath $binaryZip -PathType Leaf)) {
            throw "The installed llama.cpp version '$installName' has no verifiable manifest or release archive."
        }
        Assert-AssetDigest -Asset $binaryAsset -Path $binaryZip
    }

    $metadata = [ordered]@{
        repository = $repository
        releaseTag = $tag
        variant = $variantName
        upstreamTag = [string] $manifest.upstream_tag
        sourceCommit = [string] $manifest.source_commit
        releaseUrl = [string] $release.html_url
        publishedAt = [string] $release.published_at
        runtimeLine = [string] $selection.Artifact.runtime_line
        toolkitVersion = [string] $selection.Artifact.toolkit_version
        supportedSms = @($selection.Artifact.supported_sms)
        serverPath = $installedServer.FullName
        serverSha256 = $serverSha256
        binaryAsset = $binaryName
        binaryAssetDigest = [string] $binaryAsset.digest
        manifestAssetDigest = [string] $manifestAsset.digest
        installedAt = [DateTimeOffset]::Now.ToString('O')
    }
    $metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $InstallRoot 'current-release.json') -Encoding UTF8
    Write-Host "Unsloth llama.cpp $installName is ready: $($installedServer.FullName)" -ForegroundColor Green
    return $installedServer.FullName
}

function Get-InstalledLlamaServer {
    param([string] $ExpectedReleaseTag)
    $manifestPath = Join-Path $InstallRoot 'current-release.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { return $null }
    try {
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        if (-not [string]::IsNullOrWhiteSpace($ExpectedReleaseTag) -and
            -not [string]::Equals([string]$manifest.releaseTag, $ExpectedReleaseTag, [StringComparison]::Ordinal)) { return $null }
        $candidate = [string] $manifest.serverPath
        $expectedHash = [string] $manifest.serverSha256
        if ([string]::IsNullOrWhiteSpace($candidate) -or -not [IO.Path]::IsPathRooted($candidate) -or
            -not (Test-Path -LiteralPath $candidate -PathType Leaf) -or
            [IO.Path]::GetFileName($candidate) -ne 'llama-server.exe' -or
            $expectedHash -notmatch '^[0-9a-fA-F]{64}$') { return $null }
        $root = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') + '\'
        $resolved = [IO.Path]::GetFullPath($candidate)
        if (-not $resolved.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { return $null }
        $actualHash = (Get-FileHash -LiteralPath $resolved -Algorithm SHA256).Hash
        if (-not [string]::Equals($actualHash, $expectedHash, [StringComparison]::OrdinalIgnoreCase)) { return $null }
        return $resolved
    } catch { return $null }
}

function Write-AtomicText {
    param([string] $Path, [string] $Text)
    $temporary = $Path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($temporary, $Text, [Text.UTF8Encoding]::new($false))
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temporary, $Path, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $Path) }
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

function Get-PinDataRoot {
    if (-not [string]::IsNullOrWhiteSpace($PinDataRoot)) { return [IO.Path]::GetFullPath($PinDataRoot) }
    if (-not [string]::IsNullOrWhiteSpace($env:ASSISTANT_STACK_DATA_ROOT)) { return [IO.Path]::GetFullPath($env:ASSISTANT_STACK_DATA_ROOT) }
    return Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)) 'Missum-AI-Stack'
}

function Get-PinnedServer {
    $pointerPath = Join-Path (Get-PinDataRoot) 'native-llama-server.path'
    if (-not [IO.File]::Exists($pointerPath)) { return '' }
    return [IO.File]::ReadAllText($pointerPath).Trim()
}

function Set-NativeBinaryPin {
    # The desktop reads native-llama-server.path; the stack launcher prefers MISSUM_AI_NATIVE_BINARY_PATH in stack.env.
    # Both change together (the pointer is restored if stack.env cannot be written); other settings stay untouched.
    param([Parameter(Mandatory = $true)] [string] $Binary)
    $binary = [IO.Path]::GetFullPath($Binary)
    if ([IO.Path]::GetFileName($binary) -ne 'llama-server.exe' -or -not [IO.File]::Exists($binary)) {
        throw "Not a llama-server.exe: $binary"
    }
    $dataRoot = Get-PinDataRoot
    New-Item -ItemType Directory -Path $dataRoot -Force | Out-Null
    $pointerPath = Join-Path $dataRoot 'native-llama-server.path'
    $environmentFile = Join-Path $dataRoot 'stack.env'
    $hadPointer = [IO.File]::Exists($pointerPath)
    $oldPointer = if ($hadPointer) { [IO.File]::ReadAllText($pointerPath) } else { '' }
    $oldEnv = if ([IO.File]::Exists($environmentFile)) { [IO.File]::ReadAllText($environmentFile) } else { '' }
    $newEntry = 'MISSUM_AI_NATIVE_BINARY_PATH=' + $binary.Replace('\', '/')
    $envEntry = '(?im)^[ \t]*MISSUM_AI_NATIVE_BINARY_PATH=[^\r\n]*'
    $newEnv = if ($oldEnv -match $envEntry) {
        [regex]::Replace($oldEnv, $envEntry, [System.Text.RegularExpressions.MatchEvaluator]{ param($match) $newEntry })
    } else {
        $separator = if ($oldEnv.Length -gt 0 -and -not $oldEnv.EndsWith("`n")) { [Environment]::NewLine } else { '' }
        $oldEnv + $separator + $newEntry + [Environment]::NewLine
    }
    $pointerChanged = -not [string]::Equals($oldPointer.Trim(), $binary, [StringComparison]::OrdinalIgnoreCase)
    if ($pointerChanged) { Write-AtomicText -Path $pointerPath -Text ($binary + [Environment]::NewLine) }
    try {
        if ($newEnv -cne $oldEnv) { Write-AtomicText -Path $environmentFile -Text $newEnv }
    } catch {
        if ($pointerChanged) {
            if ($hadPointer) { Write-AtomicText -Path $pointerPath -Text $oldPointer }
            else { [IO.File]::Delete($pointerPath) }
        }
        throw
    }
    return $oldPointer.Trim()
}

function Get-BuildNumber {
    param([string] $Text)
    if ($Text -match '(?:^|[\\/])b(?<number>[0-9]+)(?:-[^\\/]*)?[\\/]') { return [int]$Matches.number }
    if ($Text -match '^b(?<number>[0-9]+)(?:-|$)') { return [int]$Matches.number }
    return $null
}

function Install-LlamaServerForThisPc {
    # Used by the installer: the newest Unsloth build for this PC's GPUs and CUDA driver is downloaded (digest
    # verified), checked against the GPUs and pinned for Missum and the stack launcher. A newer build pinned earlier
    # stays. Without a CUDA device nothing is pinned; Missum then loads a build when its runtime first starts.
    $server = Install-LatestLlamaServer
    $release = Get-Content -LiteralPath (Join-Path $InstallRoot 'current-release.json') -Raw | ConvertFrom-Json
    if ([string]$release.variant -like 'cuda*') {
        $savedErrorAction = $ErrorActionPreference
        try {
            $ErrorActionPreference = 'Continue'
            $devices = ((& $server --list-devices 2>&1 | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine)
        } finally { $ErrorActionPreference = $savedErrorAction }
        if ($devices -notmatch '(?m)^\s*CUDA[0-9]+:') {
            throw "The build $($release.releaseTag)-$($release.variant) found no CUDA device. Update the NVIDIA driver and run the installer again."
        }
    }
    $pinned = Get-PinnedServer
    $pinnedBuild = Get-BuildNumber -Text $pinned
    $installedBuild = Get-BuildNumber -Text ([string]$release.releaseTag)
    if ($pinned -and (Test-Path -LiteralPath $pinned -PathType Leaf) -and $null -ne $pinnedBuild -and $null -ne $installedBuild -and $pinnedBuild -gt $installedBuild) {
        Write-Host "Missum keeps its newer llama.cpp build b$pinnedBuild ($pinned)." -ForegroundColor DarkGray
        return
    }
    $previous = Set-NativeBinaryPin -Binary $server
    Write-Host "Missum uses Unsloth llama.cpp $($release.releaseTag)-$($release.variant): $server" -ForegroundColor Green
    if ($previous -and -not [string]::Equals($previous, $server, [StringComparison]::OrdinalIgnoreCase)) { Write-Host "Previous executable: $previous" }
}

function Write-ResolvedServerPath {
    param([Parameter(Mandatory = $true)] [string] $ServerPath)
    if ([string]::IsNullOrWhiteSpace($ResolvedPathFile)) { return }
    $target = [IO.Path]::GetFullPath($ResolvedPathFile)
    $directory = Split-Path $target -Parent
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $temporary = $target + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($temporary, [IO.Path]::GetFullPath($ServerPath), [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $temporary -Destination $target -Force
}

function Set-LanFirewallRule {
    if (-not (Test-IsAdministrator)) {
        throw 'Administrator rights are required to configure the Windows firewall.'
    }

    Get-NetFirewallRule -DisplayName $firewallRuleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule `
        -DisplayName $firewallRuleName `
        -Direction Inbound `
        -Action Allow `
        -Protocol TCP `
        -LocalPort $Port `
        -Profile Private `
        -RemoteAddress LocalSubnet | Out-Null
    Write-Host "Firewall rule created: $firewallRuleName" -ForegroundColor Green
}

function Ensure-LanFirewallRule {
    if ($SkipFirewall) {
        Write-Warning 'Firewall configuration was skipped. LAN clients may not be able to connect.'
        return
    }
    if (Get-NetFirewallRule -DisplayName $firewallRuleName -ErrorAction SilentlyContinue) {
        Write-Host "Firewall rule is present: $firewallRuleName" -ForegroundColor DarkGray
        return
    }
    if (Test-IsAdministrator) {
        Set-LanFirewallRule
        return
    }

    Write-Host 'Windows will request administrator approval for the Private/LocalSubnet firewall rule.' -ForegroundColor Yellow
    $arguments = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', ('"' + $PSCommandPath + '"'),
        '-Action', 'ConfigureFirewall',
        '-Port', [string] $Port,
        '-InstallRoot', ('"' + $InstallRoot + '"')
    )
    $elevated = Start-Process -FilePath 'powershell.exe' -ArgumentList $arguments -Verb RunAs -Wait -PassThru
    if ($elevated.ExitCode -ne 0 -or -not (Get-NetFirewallRule -DisplayName $firewallRuleName -ErrorAction SilentlyContinue)) {
        throw 'The LAN firewall rule was not created. Approve the UAC prompt and retry.'
    }
}

function Get-ServerProcess {
    if (-not (Test-Path -LiteralPath $pidPath -PathType Leaf)) {
        return $null
    }
    $storedPid = 0
    if (-not [int]::TryParse((Get-Content -LiteralPath $pidPath -Raw).Trim(), [ref] $storedPid)) {
        return $null
    }
    return Get-Process -Id $storedPid -ErrorAction SilentlyContinue
}

function Get-LanAddress {
    $route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
        Sort-Object RouteMetric, InterfaceMetric |
        Select-Object -First 1
    if ($null -eq $route) {
        return $null
    }
    return Get-NetIPAddress -InterfaceIndex $route.InterfaceIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -notlike '169.254.*' } |
        Select-Object -ExpandProperty IPAddress -First 1
}

function Show-ServerStatus {
    $process = Get-ServerProcess
    $healthy = $false
    try {
        $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 3
        $healthy = $null -ne $health
    } catch {
        $healthy = $false
    }
    $lanAddress = Get-LanAddress
    [pscustomobject]@{
        Running = $null -ne $process
        ProcessId = if ($null -ne $process) { $process.Id } else { $null }
        Healthy = $healthy
        LocalUrl = "http://127.0.0.1:$Port"
        LanUrl = if ($lanAddress) { "http://${lanAddress}:$Port" } else { $null }
        StateFile = $statePath
    } | Format-List
}

function Stop-LlamaServer {
    $process = Get-ServerProcess
    if ($null -ne $process) {
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit()
        Write-Host "Stopped llama-server process $($process.Id)." -ForegroundColor Green
    } else {
        Write-Host 'No managed llama-server process is running.' -ForegroundColor DarkGray
    }
    if (Test-Path -LiteralPath $pidPath) {
        Remove-Item -LiteralPath $pidPath -Force
    }
}

function Start-LlamaServer {
    if ([string]::IsNullOrWhiteSpace($ModelPath) -or -not (Test-Path -LiteralPath $ModelPath -PathType Leaf)) {
        throw "GGUF model not found: $ModelPath"
    }
    if (Get-ServerProcess) {
        Write-Host 'The managed llama-server is already running.' -ForegroundColor Yellow
        Show-ServerStatus
        return
    }
    $listener = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($listener) {
        throw "Port $Port is already used by process $($listener.OwningProcess)."
    }

    $serverPath = Install-LatestLlamaServer
    Ensure-LanFirewallRule
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $stdoutPath = Join-Path $logDirectory "$stamp-stdout.log"
    $stderrPath = Join-Path $logDirectory "$stamp-stderr.log"
    $arguments = @(
        '--model', ('"' + [IO.Path]::GetFullPath($ModelPath) + '"'),
        '--host', '0.0.0.0',
        '--port', [string] $Port,
        '--ctx-size', [string] $ContextSize,
        '--n-gpu-layers', '999',
        '--split-mode', 'layer',
        '--tensor-split', $TensorSplit,
        '--main-gpu', '0',
        '--flash-attn', 'on',
        '--parallel', '1',
        '--cont-batching',
        '--jinja',
        '--metrics'
    )

    $process = Start-Process `
        -FilePath $serverPath `
        -ArgumentList $arguments `
        -WorkingDirectory (Split-Path $serverPath -Parent) `
        -RedirectStandardOutput $stdoutPath `
        -RedirectStandardError $stderrPath `
        -WindowStyle Hidden `
        -PassThru
    Set-Content -LiteralPath $pidPath -Value $process.Id -Encoding ASCII

    $state = [ordered]@{
        processId = $process.Id
        modelPath = [IO.Path]::GetFullPath($ModelPath)
        port = $Port
        contextSize = $ContextSize
        tensorSplit = $TensorSplit
        startedAt = [DateTimeOffset]::Now.ToString('O')
        stdout = $stdoutPath
        stderr = $stderrPath
    }
    $state | ConvertTo-Json | Set-Content -LiteralPath $statePath -Encoding UTF8

    Write-Host "llama-server process $($process.Id) is loading the model..." -ForegroundColor Cyan
    $deadline = [DateTimeOffset]::Now.AddSeconds($StartupTimeoutSeconds)
    $lastReport = [DateTimeOffset]::MinValue
    while ([DateTimeOffset]::Now -lt $deadline) {
        if ($process.HasExited) {
            $tail = if (Test-Path -LiteralPath $stderrPath) { Get-Content -LiteralPath $stderrPath -Tail 80 | Out-String } else { '' }
            throw "llama-server exited with code $($process.ExitCode).`n$tail"
        }
        try {
            $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 3
            if ($null -ne $health) {
                $lanAddress = Get-LanAddress
                Write-Host "llama-server is ready locally: http://127.0.0.1:$Port" -ForegroundColor Green
                if ($lanAddress) {
                    Write-Host "llama-server is available on the private LAN: http://${lanAddress}:$Port" -ForegroundColor Green
                }
                return
            }
        } catch {
            # Loading is expected to return connection errors or HTTP 503.
        }
        if (([DateTimeOffset]::Now - $lastReport).TotalSeconds -ge 15) {
            Write-Host "Still loading; logs: $stderrPath" -ForegroundColor DarkGray
            $lastReport = [DateTimeOffset]::Now
        }
        Start-Sleep -Seconds 3
    }
    throw "llama-server did not become healthy within $StartupTimeoutSeconds seconds. Inspect '$stderrPath'."
}

switch ($Action) {
    'ConfigureFirewall' {
        Set-LanFirewallRule
    }
    'Update' {
        $updateLock = Enter-UpdateLock
        try {
            try {
                $resolvedServer = Install-LatestLlamaServer
            } catch {
                $resolvedServer = Get-InstalledLlamaServer -ExpectedReleaseTag $ReleaseTag
                if ($null -eq $resolvedServer) { throw }
                Write-Warning "GitHub update check failed; continuing with the last verified llama.cpp installation. $($_.Exception.Message)"
            }
            Write-ResolvedServerPath -ServerPath $resolvedServer
        } finally {
            if ($null -ne $updateLock) { $updateLock.Dispose() }
        }
    }
    'Setup' {
        $updateLock = Enter-UpdateLock
        try { Install-LlamaServerForThisPc }
        finally { if ($null -ne $updateLock) { $updateLock.Dispose() } }
    }
    'Pin' {
        if ([string]::IsNullOrWhiteSpace($ServerPath)) { throw '-ServerPath is required for -Action Pin.' }
        Set-NativeBinaryPin -Binary $ServerPath
    }
    'Start' {
        Start-LlamaServer
    }
    'Stop' {
        Stop-LlamaServer
    }
    'Status' {
        Show-ServerStatus
    }
}
