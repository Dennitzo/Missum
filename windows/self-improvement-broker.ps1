#requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory = $true)][string] $RequestPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$request = Get-Content -LiteralPath $RequestPath -Encoding UTF8 -Raw | ConvertFrom-Json
$job = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($RequestPath))
if ($request.candidateId -cnotmatch '^[0-9A-F]{32}$' -or [IO.Path]::GetFileName($job) -cne $request.candidateId) {
    throw 'Ungültiger Build-Auftrag.'
}
$source = [IO.Path]::GetFullPath($request.workspace).TrimEnd('\')
$snapshot = Join-Path $job 'source'
$report = Join-Path $job 'report.json'
$steps = [Collections.Generic.List[object]]::new()
$phase = 'snapshot'
$lock = $null

function Publish-Report([string] $Status, [string] $Detail = '', $Artifacts = $null) {
    $result = [ordered]@{
        candidateId = $request.candidateId
        status = $Status
        phase = $phase
        detail = $Detail
        steps = $steps.ToArray()
        reportPath = $report
        artifacts = $Artifacts
        workerPid = $PID
        workerStartedAt = (Get-Process -Id $PID).StartTime.ToUniversalTime().ToString('O')
        updatedAt = [DateTimeOffset]::UtcNow.ToString('O')
    }
    $pending = $report + '.pending'
    [IO.File]::WriteAllText($pending, ($result | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
    if ([IO.File]::Exists($report)) { [IO.File]::Replace($pending, $report, [NullString]::Value) }
    else { [IO.File]::Move($pending, $report) }
}

function Read-GitOutput([string] $Directory, [string] $Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = (Get-Command git.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $start.Arguments = $Arguments
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    foreach ($name in @('GIT_DIR', 'GIT_COMMON_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE')) {
        $start.EnvironmentVariables.Remove($name)
    }
    $git = [Diagnostics.Process]::Start($start)
    try {
        $output = $git.StandardOutput.ReadToEnd()
        $git.WaitForExit()
        if ($git.ExitCode -ne 0) { throw "Git fehlgeschlagen ($Arguments)." }
        return $output
    } finally { $git.Dispose() }
}

function Copy-Snapshot {
    if ($job.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Der Speicherort der Build-Aufträge liegt innerhalb des Quell-Workspace.'
    }
    $worktrees = (Read-GitOutput $request.repository 'worktree list --porcelain -z').Split([char]0)
    $registered = @($worktrees | Where-Object { $_.StartsWith('worktree ', [StringComparison]::Ordinal) } |
        ForEach-Object { [IO.Path]::GetFullPath($_.Substring(9)).TrimEnd('\') })
    if ($source -notin $registered) { throw 'Der Workspace ist im zugeordneten Repository nicht als Worktree registriert.' }
    $entries = [Collections.Generic.List[object]]::new()
    $paths = (Read-GitOutput $source 'ls-files --cached --others --exclude-standard -z').Split([char]0)
    foreach ($relative in ($paths | Where-Object { $_ } | Sort-Object -Unique)) {
        $file = [IO.Path]::GetFullPath((Join-Path $source $relative))
        if (-not $file.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Git-Pfad liegt außerhalb des Workspace: $relative"
        }
        $item = Get-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
        if ($null -eq $item) { continue }
        $cursor = $item
        while ($null -ne $cursor) {
            if (($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Der Build-Workspace enthält einen Dateisystemverweis: $relative"
            }
            if ($cursor.FullName -eq $source) { break }
            if ($cursor -is [IO.FileInfo]) { $cursor = $cursor.Directory } else { $cursor = $cursor.Parent }
        }
        if ($item.PSIsContainer) { throw "Verschachteltes Git-Repository kann nicht isoliert kopiert werden: $relative" }
        $destination = Join-Path $snapshot $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        [IO.File]::Copy($file, $destination, $false)
        $digest = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -cne $digest) {
            throw "Quelldatei änderte sich während der Kopie: $relative"
        }
        $entries.Add([ordered]@{ path = $relative; sha256 = $digest })
    }
    $manifest = Join-Path $job 'source-manifest.json'
    [IO.File]::WriteAllText($manifest, (ConvertTo-Json -InputObject $entries.ToArray() -Depth 3), [Text.UTF8Encoding]::new($false))
    return $manifest
}

# Checks that do not depend on each other run side by side. A started check writes into its own log; the phase of
# the report names every check that is running.
$running = [Collections.Generic.List[string]]::new()

function Start-Check([string] $Name, [string] $Executable, [string[]] $Arguments, [string] $LogName = $Name) {
    $command = (Get-Command $Executable -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $log = Join-Path $job ($LogName + '.log')
    $quoted = @($Arguments | ForEach-Object { if ($_ -match '[\s"|&<>^]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } })
    $process = Start-Process -FilePath $command -ArgumentList $quoted -WorkingDirectory $snapshot -NoNewWindow -PassThru `
        -RedirectStandardOutput $log -RedirectStandardError ($log + '.err')
    # The handle keeps the exit code readable after the process has ended.
    $null = $process.Handle
    if (-not $running.Contains($Name)) { $running.Add($Name) }
    $script:phase = $running -join '+'
    Publish-Report 'running'
    return [pscustomobject]@{ Name = $Name; Log = $log; Process = $process; Started = [Diagnostics.Stopwatch]::StartNew() }
}

# Waits for the parts of one check (a check may run as several processes) and records it as one step.
function Complete-Check([string] $Name, [object[]] $Parts) {
    $exit = 0
    $log = Join-Path $job ($Name + '.log')
    $seconds = 0
    $text = [Text.StringBuilder]::new()
    foreach ($part in $Parts) {
        $part.Process.WaitForExit()
        if ($part.Process.ExitCode -ne 0) { $exit = $part.Process.ExitCode }
        if ($Parts.Count -gt 1) { $null = $text.AppendLine('===== ' + [IO.Path]::GetFileNameWithoutExtension($part.Log) + ' =====') }
        foreach ($file in @($part.Log, ($part.Log + '.err'))) {
            if (-not (Test-Path -LiteralPath $file)) { continue }
            $content = Read-ProcessOutput $file
            if ($content.Length -gt 0) { $null = $text.Append($content); if (-not $content.EndsWith("`n")) { $null = $text.AppendLine() } }
            Remove-Item -LiteralPath $file -Force
        }
    }
    $seconds = [int]$Parts[0].Started.Elapsed.TotalSeconds
    # One log per step in UTF-8 with BOM: the status tool and this script read it the same way.
    [IO.File]::WriteAllText($log, $text.ToString(), [Text.UTF8Encoding]::new($true))
    $null = $running.Remove($Name)
    $script:phase = if ($running.Count -gt 0) { $running -join '+' } else { $Name }
    return Add-Step $Name $exit $log $seconds
}

# Output of a child process as text: UTF-8 when it is valid UTF-8, else the console code page the tools write in.
function Read-ProcessOutput([string] $Path) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -eq 0) { return '' }
    try { return [Text.UTF8Encoding]::new($false, $true).GetString($bytes) }
    catch { return [Text.Encoding]::GetEncoding([Globalization.CultureInfo]::CurrentCulture.TextInfo.OEMCodePage).GetString($bytes) }
}

function Invoke-Step([string] $Name, [string] $Executable, [string[]] $Arguments) {
    return Complete-Check $Name @(Start-Check $Name $Executable $Arguments)
}

function Add-Step([string] $Name, [int] $exit, [string] $log, [int] $seconds) {
    $errors = @()
    if ($exit -ne 0) {
        # What failed is rarely at the end of a long log: the lines that name a failed test or a compiler error come
        # first, then the tail. The whole log stays readable by step and line offset.
        $all = @(Get-Content -LiteralPath $log | ForEach-Object { [string]$_ })
        $marked = @($all | Where-Object { $_ -match '^\s*(Fehler|Failed)\s+\S+\.\S+|\berror\s+[A-Z]{2,}[0-9]+|Fehler!|Failed!|is hanging' } |
            Select-Object -Unique | Select-Object -First 30)
        $errors = @(($marked + @($all | Select-Object -Last 24)) | ForEach-Object {
            $_.Substring(0, [Math]::Min(400, $_.Length))
        })
    }
    $steps.Add([ordered]@{ name = $Name; exitCode = $exit; logPath = $log; seconds = $seconds; diagnostics = $errors })
    Publish-Report 'running'
    return $exit -eq 0
}

try {
    $lock = [IO.File]::Open((Join-Path ([IO.Path]::GetDirectoryName($job)) 'build.lock'),
        [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
    Publish-Report 'running'
    $manifest = Copy-Snapshot
    Set-Location -LiteralPath $snapshot
    $shell = Join-Path $PSHOME 'powershell.exe'
    $shellArgs = @('-NoLogo', '-NoProfile', '-NonInteractive', '-File')
    $version = 'candidate-' + $request.candidateId.ToLowerInvariant()
    $runnerImage = 'missum-ai/research-runner:' + $version
    $portable = Join-Path $snapshot 'artifacts\portable\candidate'
    # The parts of the app tests: together they are the whole suite. The takeover tests run one after the other
    # inside a process (they share process-wide settings); each of their classes gets a process of its own, and a
    # class added later lands in the last part.
    $takeover = 'FullyQualifiedName~Missum.Tests.SelfImprovementApply'
    $takeoverClasses = @('SelfImprovementApplyBrokerTests', 'SelfImprovementApplyStackTests')
    $takeoverParts = @($takeoverClasses | ForEach-Object { "FullyQualifiedName~Missum.Tests.$_" })
    $takeoverParts += (@($takeover) + @($takeoverClasses | ForEach-Object { "FullyQualifiedName!~Missum.Tests.$_" })) -join '&'
    $otherTests = 'FullyQualifiedName!~Missum.Tests.SelfImprovementApply'
    $stackRoot = Join-Path $job 'stack'
    # The stack scripts get version and folders as arguments and write them to the candidate's stack.env. They are
    # not set as environment variables: docker compose prefers the environment over an env file, so every compose
    # call below this process (the takeover tests run their own stacks) would use the candidate's values.
    foreach ($name in @('MISSUM_AI_IMAGE_VERSION', 'MISSUM_AI_DATA_ROOT', 'MISSUM_AI_MODEL_ROOT')) {
        [Environment]::SetEnvironmentVariable($name, $null, 'Process')
    }
    $env:ASSISTANT_SHARED_DATA_ROOT = Join-Path $job 'shared'
    $env:ASSISTANT_STACK_DATA_ROOT = $stackRoot
    $env:ASSISTANT_NATIVE_STATE_ROOT = Join-Path $job 'native'
    $env:ASSISTANT_DISABLE_RUNTIME_AUTOSTART = '1'
    $app = Invoke-Step 'portable' $shell ($shellArgs + @('windows\build.ps1', '-PortableOutputDirectory', $portable))
    $stackArgs = @('windows\build-ai-stack.ps1', '-DataRoot', $stackRoot,
        '-ServerIp', '127.0.0.1', '-ImageVersion', $version, '-ResearchRunnerImage', $runnerImage)
    # The AI model folder of the Missum settings; without one the stack scripts use their default cache.
    $modelRoot = $request.PSObject.Properties['modelRoot']
    if ($null -ne $modelRoot -and -not [string]::IsNullOrWhiteSpace([string]$modelRoot.Value) -and
        (Test-Path -LiteralPath ([string]$modelRoot.Value) -PathType Container)) {
        $stackArgs += @('-NativeModelRoot', [IO.Path]::GetFullPath([string]$modelRoot.Value))
    }
    # Every check still runs completely; only the order changed. Compiling happens one project after the other (two
    # builds at once would write the same intermediate files). After that the checks that do not need each other run
    # side by side: the stack build, the UI smoke and the takeover tests (they mostly wait for Docker and for started
    # processes). The rest of the test suite uses every core, so it starts when the UI smoke, whose waits assume a
    # responsive machine, has finished.
    $testProject = 'tests\Missum.Tests\Missum.Tests.csproj'
    $testBuild = Start-Check 'app-tests' 'dotnet' @('build', $testProject, '-c', 'Release', '-p:Platform=x64', '--nologo', '-v', 'q') 'app-tests-build'
    $testBuild.Process.WaitForExit()
    $serverBuild = Start-Check 'ai-stack' 'dotnet' @('build', 'tests\Missum.Ai.Server.Tests\Missum.Ai.Server.Tests.csproj', '-c', 'Release', '--nologo', '-v', 'q') 'ai-stack-build'
    $serverBuild.Process.WaitForExit()

    $stackCheck = Start-Check 'ai-stack' $shell ($shellArgs + $stackArgs)
    $smokeCheck = if ($app) {
        Start-Check 'portable-smoke' $shell ($shellArgs + @('windows\smoke.ps1', '-PublishDirectory', $portable, '-Mode', 'SingleFile'))
    } else { $null }
    # A test that never returns would hold the build lock forever: the run is ended and names the hanging test.
    $testArgs = @('test', $testProject, '-c', 'Release', '-p:Platform=x64', '--nologo', '--no-build',
        '--blame-hang', '--blame-hang-timeout', '20m', '--blame-hang-dump-type', 'none')
    $testParts = @($testBuild)
    if ($testBuild.Process.ExitCode -eq 0) {
        # As processes of their own the takeover tests no longer hold up the tests that run in parallel.
        for ($index = 0; $index -lt $takeoverParts.Count; $index++) {
            $testParts += Start-Check 'app-tests' 'dotnet' ($testArgs + @('--filter', $takeoverParts[$index],
                '--results-directory', (Join-Path $job "test-results\takeover-$($index + 1)"))) "app-tests-takeover-$($index + 1)"
        }
    }
    $portableSmoke = if ($null -ne $smokeCheck) { Complete-Check 'portable-smoke' @($smokeCheck) } else { $false }
    if ($testBuild.Process.ExitCode -eq 0) {
        $testParts += Start-Check 'app-tests' 'dotnet' ($testArgs + @('--filter', $otherTests,
            '--results-directory', (Join-Path $job 'test-results\suite'))) 'app-tests-suite'
    }
    $stack = Complete-Check 'ai-stack' @($serverBuild, $stackCheck)
    $appTests = Complete-Check 'app-tests' $testParts
    if (-not ($app -and $appTests -and $stack -and $portableSmoke)) {
        Publish-Report 'failed' 'Mindestens eine Pflichtprüfung ist fehlgeschlagen.'
        exit 1
    }

    $phase = 'gateway-smoke'
    Publish-Report 'running'
    $container = 'missum-' + $version
    $gateway = "missum-ai/gateway:$version"
    $runArgs = @('run', '--detach', '--rm', '--name', $container, '-p', '127.0.0.1::8080',
        '-e', 'MISSUM_AI_EXPECTED_LAN_IP=127.0.0.1', '-e', 'MISSUM_AI_PUBLIC_URL=http://127.0.0.1', $gateway)
    & docker @runArgs | Set-Content -LiteralPath (Join-Path $job 'gateway-smoke.log')
    if ($LASTEXITCODE -ne 0) { throw 'Kandidaten-Gateway konnte nicht gestartet werden.' }
    try {
        # The whole output is read before the first line is taken: cutting the pipeline short ends docker early and
        # leaves a failure exit code. The mapping can lag a moment behind the start of the container.
        $address = $null
        for ($attempt = 0; $attempt -lt 10 -and $null -eq $address; $attempt++) {
            $ports = @(& docker port $container '8080/tcp' 2>$null)
            $address = @($ports | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_ -match '^127\.0\.0\.1:[0-9]+$' }) | Select-Object -First 1
            if ($null -eq $address) { Start-Sleep -Milliseconds 500 }
        }
        if ($null -eq $address) { throw 'Ungültiger Prüfport.' }
        $live = $null
        for ($attempt = 0; $attempt -lt 20; $attempt++) {
            try { $live = Invoke-RestMethod "http://$address/v1/health/live" -TimeoutSec 2; break }
            catch { Start-Sleep -Milliseconds 500 }
        }
        if ($null -eq $live -or $live.status -ne 'live' -or $live.protocolVersion -ne '1.0') {
            throw 'Kandidaten-Gateway hat die Start- und Protokollprüfung nicht bestanden.'
        }
        $steps.Add([ordered]@{ name = $phase; exitCode = 0; logPath = (Join-Path $job 'gateway-smoke.log') })
    } finally { & docker stop $container | Out-Null }

    $images = @{}
    foreach ($image in @($gateway, "missum-ai/speech:$version", "missum-ai/media:$version", "missum-ai/image:$version", $runnerImage)) {
        $digest = & docker image inspect --format '{{.Id}}' $image
        if ($LASTEXITCODE -ne 0 -or $digest -notmatch '^sha256:[0-9a-f]{64}$') { throw "Image-Digest fehlt: $image" }
        $images[$image] = $digest
    }
    $portableRoot = [IO.Path]::GetFullPath($portable).TrimEnd('\')
    $portableEntries = @(Get-ChildItem -LiteralPath $portableRoot -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
        [ordered]@{ path = $_.FullName.Substring($portableRoot.Length + 1); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    })
    if ($portableEntries.Count -eq 0) { throw 'Der Portable-Kandidat enthält keine Dateien.' }
    $portableFiles = Join-Path $job 'portable-files.json'
    [IO.File]::WriteAllText($portableFiles, (ConvertTo-Json -InputObject $portableEntries -Depth 3), [Text.UTF8Encoding]::new($false))
    $phase = 'complete'
    Publish-Report 'verified' '' @{
        portableDirectory = $portableRoot
        portableFiles = $portableFiles
        sourceManifest = $manifest
        portableManifest = $portable + '.manifest.json'
        portableExecutable = Join-Path $portable 'Missum Labs.exe'
        images = $images
    }
} catch {
    Publish-Report 'failed' $_.Exception.Message
    exit 1
} finally {
    if ($null -ne $lock) { $lock.Dispose() }
}
