#requires -Version 5.1
<#
.SYNOPSIS
Sets up the complete local Missum AI stack on this PC. Run by the Missum installer.

.DESCRIPTION
The installer places the stack sources (compose file, Dockerfiles, gateway and worker sources) next to
this script under %LOCALAPPDATA%\Missum\AiStack\<version> and runs it through run-ai-stack-setup.cmd.
The script
  1. waits for Docker Desktop (starts it when needed) and checks the NVIDIA GPU,
  2. writes stack.env below the stack data root (keeps values of an existing installation),
  3. downloads the pinned worker models (resumable, length and SHA-256 checked),
  4. pulls the pinned proxy/search images and builds the Missum images on this PC,
  5. starts the services under the compose project "missum-ai-stack" and waits until they are healthy.
Every step is idempotent: a cancelled or failed run simply runs again.

With -StatusDirectory the script reports to the installer: status.txt (progress in permille, title,
detail, newest log lines; UTF-8 with BOM, replaced atomically), error.txt on failure; a file named
"cancel" in that folder stops the run. Exit codes: 0 done, 1 failed, 2 cancelled.
#>
[CmdletBinding()]
param(
    # Optional components, comma separated: speech. (Images and videos are drawn on Windows, see manage-image-runtime.ps1;
    # the media service, which every installation has, makes the MP4 files.)
    [string] $Components = '',
    [string] $StatusDirectory = '',
    [string] $DataRoot = '',
    [string] $LogPath = ''
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$ComposeProject = 'missum-ai-stack'
$StackRoot = $PSScriptRoot
$ComposeFile = Join-Path $StackRoot 'deploy\missum-ai\compose.yaml'
$Selected = @($Components -split '[,; ]+' | Where-Object { $_ } | ForEach-Object { $_.Trim().ToLowerInvariant() })
$WantSpeech = $Selected -contains 'speech'
if ([string]::IsNullOrWhiteSpace($DataRoot)) {
    $DataRoot = if ($env:ASSISTANT_STACK_DATA_ROOT) { $env:ASSISTANT_STACK_DATA_ROOT } else { Join-Path $env:ProgramData 'Missum-AI-Stack' }
}
$DataRoot = [IO.Path]::GetFullPath($DataRoot)
$ModelRoot = Join-Path $DataRoot 'Models'
$EnvironmentFile = Join-Path $DataRoot 'stack.env'
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:LOCALAPPDATA ('Missum\Logs\ai-stack-setup-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))
}
New-Item -ItemType Directory -Path (Split-Path $LogPath -Parent) -Force | Out-Null
$Utf8 = [Text.UTF8Encoding]::new($false)
$Utf8Bom = [Text.UTF8Encoding]::new($true)
$script:Log = [IO.StreamWriter]::new($LogPath, $false, $Utf8)
$script:Log.AutoFlush = $true
$script:Recent = [Collections.Generic.List[string]]::new()
$script:Fraction = 0.0
$script:Title = ''
$script:Detail = ''
$script:LastStatus = [DateTime]::MinValue

# ---------------------------------------------------------------- reporting

function Write-StatusFile {
    param([switch] $Force)
    if (-not $StatusDirectory) { return }
    $now = [DateTime]::UtcNow
    if (-not $Force -and ($now - $script:LastStatus).TotalMilliseconds -lt 400) { return }
    $script:LastStatus = $now
    $lines = @([string][int]([Math]::Round([Math]::Min(1, [Math]::Max(0, $script:Fraction)) * 1000)), $script:Title, $script:Detail) + @($script:Recent)
    $target = Join-Path $StatusDirectory 'status.txt'
    $temporary = $target + '.tmp'
    try {
        [IO.File]::WriteAllText($temporary, (($lines | ForEach-Object { ($_ -replace '[\r\n]+', ' ') }) -join "`r`n") + "`r`n", $Utf8Bom)
        if (Test-Path -LiteralPath $target) { [IO.File]::Replace($temporary, $target, [NullString]::Value) } else { [IO.File]::Move($temporary, $target) }
    } catch { } # the installer reads the file concurrently; the next update retries
}

function Write-LogLine {
    param([string] $Text)
    $line = ($Text -replace ([string][char]27 + '\[[0-9;]*[A-Za-z]'), '').TrimEnd()
    if (-not $line) { return }
    $script:Log.WriteLine(('{0:HH:mm:ss} {1}' -f (Get-Date), $line))
    $script:Recent.Add($(if ($line.Length -gt 160) { $line.Substring(0, 157) + '...' } else { $line }))
    while ($script:Recent.Count -gt 12) { $script:Recent.RemoveAt(0) }
    Write-Host $line
    Write-StatusFile
}

function Set-Step {
    param([double] $Fraction, [string] $Title, [string] $Detail = '')
    $script:Fraction = $Fraction
    if ($Title) { $script:Title = $Title }
    $script:Detail = $Detail
    if ($Title) { Write-LogLine ('== ' + $Title + $(if ($Detail) { ' - ' + $Detail } else { '' })) }
    Write-StatusFile -Force
}

function Set-Fraction {
    param([double] $Fraction, [string] $Detail = $null)
    $script:Fraction = $Fraction
    if ($null -ne $Detail) { $script:Detail = $Detail }
    Write-StatusFile
}

function Test-Cancel {
    if ($StatusDirectory -and (Test-Path -LiteralPath (Join-Path $StatusDirectory 'cancel'))) { throw [OperationCanceledException]::new('Die Einrichtung wurde abgebrochen.') }
}

function Wait-Seconds {
    param([int] $Seconds)
    for ($i = 0; $i -lt ($Seconds * 4); $i++) { Test-Cancel; Write-StatusFile; Start-Sleep -Milliseconds 250 }
}

# ---------------------------------------------------------------- processes

function ConvertTo-CommandLineArgument {
    param([string] $Value)
    if ($Value -and $Value -notmatch '[\s"]') { return $Value }
    # MSVCRT rules: backslashes before a quote are doubled, the quote is escaped.
    $escaped = [Text.RegularExpressions.Regex]::Replace($Value, '(\\*)"', { param($m) $m.Groups[1].Value * 2 + '\"' })
    $escaped = [Text.RegularExpressions.Regex]::Replace($escaped, '(\\+)$', { param($m) $m.Groups[1].Value * 2 })
    return '"' + $escaped + '"'
}

<#
Runs a tool without a window. Each stdout/stderr line goes to $OnLine (and the log unless -Quiet);
the installer's cancel file stops the process tree. Returns exit code and the collected output.
#>
function Invoke-Tool {
    param(
        [Parameter(Mandatory = $true)][string] $FilePath,
        [string[]] $Arguments = @(),
        [scriptblock] $OnLine,
        [int] $TimeoutSeconds = 0,
        [switch] $Quiet
    )
    $start = [Diagnostics.ProcessStartInfo]::new($FilePath)
    $start.Arguments = (@($Arguments | ForEach-Object { ConvertTo-CommandLineArgument $_ }) -join ' ')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = $Utf8
    $start.StandardErrorEncoding = $Utf8
    $start.EnvironmentVariables['DOCKER_CLI_HINTS'] = 'false'
    $start.EnvironmentVariables['BUILDKIT_PROGRESS'] = 'plain'
    $process = [Diagnostics.Process]::Start($start)
    $output = [Text.StringBuilder]::new()
    $readers = @($process.StandardOutput, $process.StandardError)
    $pending = @($readers[0].ReadLineAsync(), $readers[1].ReadLineAsync())
    $deadline = if ($TimeoutSeconds -gt 0) { [DateTime]::UtcNow.AddSeconds($TimeoutSeconds) } else { [DateTime]::MaxValue }
    try {
        while ($pending[0] -or $pending[1]) {
            $active = @($pending | Where-Object { $_ })
            $index = [Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]] $active, 250)
            if ($index -lt 0) {
                Test-Cancel
                Write-StatusFile
                if ([DateTime]::UtcNow -gt $deadline) { throw [TimeoutException]::new("$FilePath antwortet nicht.") }
                continue
            }
            $task = $active[$index]
            $slot = [Array]::IndexOf($pending, $task)
            $line = $task.Result
            if ($null -eq $line) { $pending[$slot] = $null; continue }
            $pending[$slot] = $readers[$slot].ReadLineAsync()
            [void] $output.AppendLine($line)
            if (-not $Quiet) { Write-LogLine $line }
            if ($OnLine) { & $OnLine $line }
        }
        $process.WaitForExit()
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output.ToString() }
    } catch {
        if (-not $process.HasExited) {
            & "$env:SystemRoot\System32\taskkill.exe" /PID $process.Id /T /F 2>$null | Out-Null
        }
        throw
    } finally {
        $process.Dispose()
    }
}

function Find-Docker {
    $command = Get-Command docker.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    # A Docker Desktop installed moments ago is not on this process's PATH yet.
    $bundled = Join-Path $env:ProgramFiles 'Docker\Docker\resources\bin\docker.exe'
    if (Test-Path -LiteralPath $bundled) {
        $env:Path = (Split-Path $bundled -Parent) + ';' + $env:Path # credential helpers live next to docker.exe
        return $bundled
    }
    return $null
}

function Invoke-Compose {
    param([string[]] $Arguments, [scriptblock] $OnLine, [string] $Failure)
    $result = Invoke-Tool -FilePath $script:Docker -Arguments (@('compose', '--project-name', $ComposeProject,
        '--env-file', $EnvironmentFile, '-f', $ComposeFile) + $Arguments) -OnLine $OnLine
    if ($result.ExitCode -ne 0) { throw "$Failure (docker compose, Code $($result.ExitCode))." }
}

# ---------------------------------------------------------------- worker models

$WorkerModels = @(
    @('speech', 'Systran/faster-whisper-large-v3', 'edaa852ec7e145841d8ffdb056a99866b5f0a478', 'config.json', 'speech/faster-whisper-large-v3/config.json', 2394, 'a9306624f5ec14270a014b647e5c316b6e03a662c369758d1b90697a7b0655b9'),
    @('speech', 'Systran/faster-whisper-large-v3', 'edaa852ec7e145841d8ffdb056a99866b5f0a478', 'preprocessor_config.json', 'speech/faster-whisper-large-v3/preprocessor_config.json', 340, '7ccc62c6f2765af1f3b46c00c9b5894426835a05021c8b9c01eecb6dfb542711'),
    @('speech', 'Systran/faster-whisper-large-v3', 'edaa852ec7e145841d8ffdb056a99866b5f0a478', 'tokenizer.json', 'speech/faster-whisper-large-v3/tokenizer.json', 2480617, '6d8cbd7cd0d8d5815e478dac67b85a26bbe77c1f5e0c6d76d1ce2abc0e5f21ca'),
    @('speech', 'Systran/faster-whisper-large-v3', 'edaa852ec7e145841d8ffdb056a99866b5f0a478', 'vocabulary.json', 'speech/faster-whisper-large-v3/vocabulary.json', 1068114, 'c69260f2ab26d659b7c398f9a2b2b48ed0df16c3b47d7326782fd9cba71690c1'),
    @('speech', 'Systran/faster-whisper-large-v3', 'edaa852ec7e145841d8ffdb056a99866b5f0a478', 'model.bin', 'speech/faster-whisper-large-v3/model.bin', 3087284237, '69f74147e3334731bc3a76048724833325d2ec74642fb52620eda87352e3d4f1'),
    @('speech', 'speechbrain/spkrec-ecapa-voxceleb', '0f99f2d0ebe89ac095bcc5903c4dd8f72b367286', 'classifier.ckpt', 'speech/spkrec-ecapa-voxceleb/classifier.ckpt', 5534328, 'fd9e3634fe68bd0a427c95e354c0c677374f62b3f434e45b78599950d860d535'),
    @('speech', 'speechbrain/spkrec-ecapa-voxceleb', '0f99f2d0ebe89ac095bcc5903c4dd8f72b367286', 'config.json', 'speech/spkrec-ecapa-voxceleb/config.json', 51, '15ff7afad09adec0936c31493a7397c13f855914f4579a8393fe82649778a664'),
    @('speech', 'speechbrain/spkrec-ecapa-voxceleb', '0f99f2d0ebe89ac095bcc5903c4dd8f72b367286', 'embedding_model.ckpt', 'speech/spkrec-ecapa-voxceleb/embedding_model.ckpt', 83316686, '0575cb64845e6b9a10db9bcb74d5ac32b326b8dc90352671d345e2ee3d0126a2'),
    @('speech', 'speechbrain/spkrec-ecapa-voxceleb', '0f99f2d0ebe89ac095bcc5903c4dd8f72b367286', 'hyperparams.yaml', 'speech/spkrec-ecapa-voxceleb/hyperparams.yaml', 1919, '6f78854fa04ba59e761437b76a2575d3aba5e5016de3e9b69f0c9a5077fb1a41'),
    @('speech', 'speechbrain/spkrec-ecapa-voxceleb', '0f99f2d0ebe89ac095bcc5903c4dd8f72b367286', 'label_encoder.txt', 'speech/spkrec-ecapa-voxceleb/label_encoder.txt', 128619, 'e13c3a167bb4112685670ee896d20e2b565af16b3a4ceeaa8689fa4d22adb8b9'),
    @('speech', 'speechbrain/spkrec-ecapa-voxceleb', '0f99f2d0ebe89ac095bcc5903c4dd8f72b367286', 'mean_var_norm_emb.ckpt', 'speech/spkrec-ecapa-voxceleb/mean_var_norm_emb.ckpt', 1921, 'cd70225b05b37be64fc5a95e24395d804231d43f74b2e1e5a513db7b69b34c33'),
    @('speech', 'Supertone/supertonic-3', '3cadd1ee6394adea1bd021217a0e650ede09a323', 'onnx/duration_predictor.onnx', 'speech/supertonic-3/onnx/duration_predictor.onnx', 3700147, 'c3eb91414d5ff8a7a239b7fe9e34e7e2bf8a8140d8375ffb14718b1c639325db'),
    @('speech', 'Supertone/supertonic-3', '3cadd1ee6394adea1bd021217a0e650ede09a323', 'onnx/text_encoder.onnx', 'speech/supertonic-3/onnx/text_encoder.onnx', 36416150, 'c7befd5ea8c3119769e8a6c1486c4edc6a3bc8365c67621c881bbb774b9902ff'),
    @('speech', 'Supertone/supertonic-3', '3cadd1ee6394adea1bd021217a0e650ede09a323', 'onnx/vector_estimator.onnx', 'speech/supertonic-3/onnx/vector_estimator.onnx', 256534781, '883ac868ea0275ef0e991524dc64f16b3c0376efd7c320af6b53f5b780d7c61c'),
    @('speech', 'Supertone/supertonic-3', '3cadd1ee6394adea1bd021217a0e650ede09a323', 'onnx/vocoder.onnx', 'speech/supertonic-3/onnx/vocoder.onnx', 101424195, '085de76dd8e8d5836d6ca66826601f615939218f90e519f70ee8a36ed2a4c4ba'),
    @('speech', 'Supertone/supertonic-3', '3cadd1ee6394adea1bd021217a0e650ede09a323', 'onnx/tts.json', 'speech/supertonic-3/onnx/tts.json', 8253, '42078d3aef1cd43ab43021f3c54f47d2d75ceb4e75f627f118890128b06a0d09'),
    @('speech', 'Supertone/supertonic-3', '3cadd1ee6394adea1bd021217a0e650ede09a323', 'onnx/unicode_indexer.json', 'speech/supertonic-3/onnx/unicode_indexer.json', 277676, '9bf7346e43883a81f8645c81224f786d43c5b57f3641f6e7671a7d6c493cb24f'),
    @('speech', 'Supertone/supertonic-3', '3cadd1ee6394adea1bd021217a0e650ede09a323', 'voice_styles/F5.json', 'speech/supertonic-3/voice_styles/F5.json', 291479, '45966e73316415626cf41a7d1c6f3b4c70dbc1ba2bee5c1978ef0ce33244fc8d'),
    @('speech', 'Supertone/supertonic-3', '3cadd1ee6394adea1bd021217a0e650ede09a323', 'LICENSE', 'speech/supertonic-3/LICENSE', 15007, '0d944a9110fed9a9602d60e0423a272903e7bd21ab060490774efc77c2275e9f')
) | ForEach-Object {
    [pscustomobject]@{ Component = $_[0]; Repository = $_[1]; Revision = $_[2]; Source = $_[3]; Destination = $_[4]; Length = [long]$_[5]; Sha256 = $_[6] }
}

function Format-Size { param([long] $Bytes) return ('{0:N1} GB' -f ($Bytes / 1GB)) }

function Test-FileHash {
    param([string] $Path, [string] $Sha256)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ieq $Sha256
}

function Get-ModelTarget {
    param($File)
    $root = [IO.Path]::GetFullPath($ModelRoot).TrimEnd('\') + '\'
    $target = [IO.Path]::GetFullPath((Join-Path $root ($File.Destination -replace '/', '\')))
    if (-not $target.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw "Modellpfad außerhalb des Modellordners: $($File.Destination)" }
    return $target
}

function Save-ModelFile {
    param($File, [string] $Part, [scriptblock] $Report)
    $encodedPath = (($File.Source -split '/') | ForEach-Object { [Uri]::EscapeDataString($_) }) -join '/'
    $uri = "https://huggingface.co/$($File.Repository)/resolve/$($File.Revision)/$encodedPath"
    for ($attempt = 1; ; $attempt++) {
        Test-Cancel
        $existing = if (Test-Path -LiteralPath $Part) { (Get-Item -LiteralPath $Part).Length } else { 0L }
        if ($existing -gt $File.Length) { Remove-Item -LiteralPath $Part -Force; $existing = 0L }
        if ($existing -eq $File.Length) { return }
        $response = $null; $stream = $null; $target = $null
        try {
            $request = [Net.HttpWebRequest]::Create($uri)
            $request.UserAgent = 'Missum-Installer'
            $request.Timeout = 60000
            $request.ReadWriteTimeout = 120000
            $request.AllowAutoRedirect = $true
            if ($existing -gt 0) { $request.AddRange([long]$existing) }
            $response = $request.GetResponse()
            if ($existing -gt 0 -and [int]$response.StatusCode -ne 206) { $existing = 0L }
            $stream = $response.GetResponseStream()
            $mode = if ($existing -gt 0) { [IO.FileMode]::Append } else { [IO.FileMode]::Create }
            $target = [IO.FileStream]::new($Part, $mode, [IO.FileAccess]::Write, [IO.FileShare]::None, 1MB)
            $buffer = [byte[]]::new(1MB)
            $written = $existing
            $reported = $existing
            while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $written += $read
                if ($written -gt $File.Length) { throw [IO.InvalidDataException]::new("$($File.Destination) ist größer als erwartet.") }
                $target.Write($buffer, 0, $read)
                # PowerShell is slow per call: report and check for cancellation every 4 MB only.
                if ($written - $reported -ge 4MB) { $reported = $written; & $Report $written; Test-Cancel }
            }
            if ($written -eq $File.Length) { return }
            throw [IO.IOException]::new("Der Download von $($File.Destination) brach nach $written von $($File.Length) Bytes ab.")
        } catch [OperationCanceledException] { throw }
        catch {
            if ($attempt -ge 8) { throw "Download von $($File.Destination) fehlgeschlagen: $($_.Exception.Message)" }
            Write-LogLine ("Download unterbrochen ({0}); neuer Versuch {1}/8 …" -f $_.Exception.Message, ($attempt + 1))
            if ($target) { $target.Dispose(); $target = $null }
            Wait-Seconds ([Math]::Min(60, $attempt * 5))
        } finally {
            if ($target) { $target.Dispose() }
            if ($stream) { $stream.Dispose() }
            if ($response) { $response.Dispose() }
        }
    }
}

function Install-WorkerModels {
    param([double] $From, [double] $To)
    $files = @($WorkerModels | Where-Object { ($_.Component -eq 'speech' -and $WantSpeech) })
    if ($files.Count -eq 0) { return }
    $total = [long](($files | Measure-Object -Property Length -Sum).Sum)
    Set-Step $From 'Worker-Modelle laden' ("{0} Dateien, {1}" -f $files.Count, (Format-Size $total))
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $staging = Join-Path $DataRoot 'Downloads'
    $done = 0L
    foreach ($file in $files) {
        Test-Cancel
        $target = Get-ModelTarget $file
        $name = Split-Path $file.Destination -Leaf
        if ((Test-Path -LiteralPath $target) -and (Get-Item -LiteralPath $target).Length -eq $file.Length) {
            Set-Fraction ($From + ($To - $From) * $done / $total) "Prüfe $name …"
            if (Test-FileHash $target $file.Sha256) { $done += $file.Length; continue }
        }
        New-Item -ItemType Directory -Path (Split-Path $target -Parent), $staging -Force | Out-Null
        $part = Join-Path $staging ($file.Sha256.ToLowerInvariant() + '.part')
        $base = $done
        Write-LogLine ("Lade {0} ({1}) …" -f $file.Destination, (Format-Size $file.Length))
        Save-ModelFile $file $part {
            param($bytes)
            Set-Fraction ($From + ($To - $From) * ($base + $bytes) / $total) ("{0}: {1} von {2}" -f $name, (Format-Size $bytes), (Format-Size $file.Length))
        }
        Set-Fraction ($From + ($To - $From) * ($base + $file.Length) / $total) "Prüfe $name …"
        if (-not (Test-FileHash $part $file.Sha256)) {
            Remove-Item -LiteralPath $part -Force
            throw "Die Prüfsumme von $($file.Destination) stimmt nicht; beim nächsten Versuch wird die Datei neu geladen."
        }
        Move-Item -LiteralPath $part -Destination $target -Force
        $done += $file.Length
    }
    Write-LogLine 'Alle Worker-Modelle sind vorhanden und geprüft.'
}

# ---------------------------------------------------------------- stack.env

function Read-EnvironmentFile {
    $values = @{}
    if (-not (Test-Path -LiteralPath $EnvironmentFile)) { return $values }
    foreach ($line in [IO.File]::ReadAllLines($EnvironmentFile)) {
        $separator = $line.IndexOf('=')
        if ($separator -le 0 -or $line.TrimStart().StartsWith('#')) { continue }
        $values[$line.Substring(0, $separator).Trim()] = $line.Substring($separator + 1).Trim().Trim('"', "'")
    }
    return $values
}

# Same values as Write-MissumAiStackEnvironment (windows\common.ps1): existing settings such as a LAN
# address are kept; a new installation is local-only. One GPU: speech uses GPU 0; images are drawn on the processor.
function Write-EnvironmentFile {
    param([string] $ImageVersion, [int] $GpuCount)
    $values = Read-EnvironmentFile
    $nativeModels = (Join-Path $env:USERPROFILE '.cache\huggingface\hub') -replace '\\', '/'
    $values['MISSUM_AI_DATA_ROOT'] = $DataRoot -replace '\\', '/'
    $values['MISSUM_AI_MODEL_ROOT'] = $ModelRoot -replace '\\', '/'
    $values['MISSUM_AI_NATIVE_MODEL_ROOT'] = $nativeModels
    $values['MISSUM_AI_CODING_MODEL_ROOT'] = $nativeModels
    if (-not $values.ContainsKey('MISSUM_AI_MODEL_RUNTIME_URL')) { $values['MISSUM_AI_MODEL_RUNTIME_URL'] = 'http://host.docker.internal:8081' }
    $address = if ($values.ContainsKey('MISSUM_AI_EXPECTED_LAN_IP') -and $values['MISSUM_AI_EXPECTED_LAN_IP']) { $values['MISSUM_AI_EXPECTED_LAN_IP'] } else { '127.0.0.1' }
    $values['MISSUM_AI_EXPECTED_LAN_IP'] = $address
    $values['MISSUM_AI_PUBLIC_URL'] = "http://${address}:8080"
    $values['MISSUM_AI_BIND_ADDRESS'] = if ($address -in @('127.0.0.1', 'localhost')) { '127.0.0.1' } else { '0.0.0.0' }
    $values['MISSUM_AI_IMAGE_VERSION'] = $ImageVersion
    if ($GpuCount -le 1) {
        $values['MISSUM_AI_SPEECH_CUDA_DEVICES'] = '0'
        $values['MISSUM_AI_SUPERTONIC_CUDA_DEVICE'] = '0'
    }
    $content = ($values.Keys | Sort-Object | ForEach-Object { "$_=$($values[$_])" }) -join "`n"
    [IO.File]::WriteAllText($EnvironmentFile, $content + "`n", $Utf8)
}

# ---------------------------------------------------------------- steps

function Wait-DockerEngine {
    param([double] $From, [double] $To)
    Set-Step $From 'Docker Desktop prüfen'
    $script:Docker = Find-Docker
    if (-not $script:Docker) { throw 'Docker Desktop ist nicht installiert. Installiere Docker Desktop (WSL2-Backend) und starte den Missum-Installer erneut.' }
    $desktop = Join-Path $env:ProgramFiles 'Docker\Docker\Docker Desktop.exe'
    $started = $false
    $deadline = [DateTime]::UtcNow.AddMinutes(20)
    while ($true) {
        $info = $null
        try { $info = Invoke-Tool -FilePath $script:Docker -Arguments @('info', '--format', '{{.OSType}}') -TimeoutSeconds 60 -Quiet } catch [TimeoutException] { }
        if ($info -and $info.ExitCode -eq 0) {
            $os = $info.Output.Trim()
            if ($os -eq 'linux') { break }
            throw "Docker nutzt $os-Container. Stelle Docker Desktop auf Linux-Container um und versuche es erneut."
        }
        if (-not $started) {
            if (-not (Test-Path -LiteralPath $desktop)) { throw 'Die Docker-Engine läuft nicht. Starte Docker Desktop und versuche es erneut.' }
            Write-LogLine 'Starte Docker Desktop …'
            Start-Process -FilePath $desktop | Out-Null
            $started = $true
        }
        if ([DateTime]::UtcNow -gt $deadline) {
            throw 'Docker Desktop ist nach 20 Minuten nicht bereit. Schließe die Einrichtung von Docker Desktop ab (Nutzungsbedingungen, WSL2; eventuell ist ein Neustart von Windows nötig) und versuche es erneut.'
        }
        Set-Fraction $From 'Warte auf Docker Desktop … Bestätige beim ersten Start die Nutzungsbedingungen im Docker-Fenster.'
        Wait-Seconds 3
    }
    $version = (Invoke-Tool -FilePath $script:Docker -Arguments @('version', '--format', '{{.Server.Version}}') -TimeoutSeconds 60 -Quiet).Output.Trim()
    Write-LogLine "Docker-Engine $version läuft mit Linux-Containern."
    $compose = Invoke-Tool -FilePath $script:Docker -Arguments @('compose', 'version', '--short') -TimeoutSeconds 60 -Quiet
    if ($compose.ExitCode -ne 0) { throw 'Docker Compose fehlt. Aktualisiere Docker Desktop und versuche es erneut.' }
    Set-Fraction $To ''
}

function Get-GpuCount {
    $smi = Get-Command nvidia-smi.exe -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
    if (-not $smi -and (Test-Path -LiteralPath "$env:SystemRoot\System32\nvidia-smi.exe")) { $smi = "$env:SystemRoot\System32\nvidia-smi.exe" }
    if (-not $smi) { return 0 }
    try {
        $result = Invoke-Tool -FilePath $smi -Arguments @('--query-gpu=name', '--format=csv,noheader') -TimeoutSeconds 60 -Quiet
        if ($result.ExitCode -ne 0) { return 0 }
        $names = @($result.Output -split "`r?`n" | Where-Object { $_.Trim() })
        if ($names.Count -gt 0) { Write-LogLine ('NVIDIA-GPU: ' + ($names -join ', ')) }
        return $names.Count
    } catch [TimeoutException] { return 0 }
}

function Build-Images {
    param([double] $From, [double] $To, [string[]] $Services)
    $weights = @{ gateway = 3; media = 2; speech = 6 }
    $total = ($Services | ForEach-Object { $weights[$_] } | Measure-Object -Sum).Sum
    $position = 0
    foreach ($service in $Services) {
        $start = $From + ($To - $From) * $position / $total
        $span = ($To - $From) * $weights[$service] / $total
        $script:BuildStart = $start; $script:BuildSpan = $span; $script:BuildBest = 0.0
        # Note: PowerShell treats typographic quotes as string delimiters, so names use plain quotes.
        Set-Step $start ('Image {0} bauen' -f $service) 'Docker lädt beim ersten Mal die Basis-Images; das kann eine Weile dauern.'
        Invoke-Compose -Arguments @('--progress', 'plain', 'build', $service) -Failure ("Das Image '{0}' konnte nicht gebaut werden" -f $service) -OnLine {
            param($line)
            # BuildKit plain output: "#12 [gateway build 5/9] RUN ..." - use the step counter as progress.
            $match = [Text.RegularExpressions.Regex]::Match($line, '\[[^\]]*?(\d+)/(\d+)\]')
            if ($match.Success) {
                $value = [double]$match.Groups[1].Value / [Math]::Max(1, [double]$match.Groups[2].Value)
                if ($value -gt $script:BuildBest) { $script:BuildBest = $value }
            }
            Set-Fraction ($script:BuildStart + $script:BuildSpan * 0.95 * $script:BuildBest) $line
        }
        $position += $weights[$service]
    }
}

function Remove-RetiredImageService {
    # Up to version 2.0 a Docker service drew the images with Z-Image. Images now come from the native runtime and the
    # Text-to-Image model of the Modell Hub, so an update removes the old container, its image and its models.
    $containers = Invoke-Tool -FilePath $script:Docker -Arguments @('ps', '--all', '--quiet', '--filter',
        "label=com.docker.compose.project=$ComposeProject", '--filter', 'label=com.docker.compose.service=image') -TimeoutSeconds 60 -Quiet
    $ids = @($containers.Output -split "`r?`n" | Where-Object { $_ -match '^[0-9a-f]+$' })
    if ($ids.Count -gt 0) {
        Write-LogLine 'Der frühere Docker-Dienst für Bilder wird entfernt.'
        Invoke-Tool -FilePath $script:Docker -Arguments (@('rm', '--force') + $ids) -TimeoutSeconds 120 -Quiet | Out-Null
    }
    $tags = Invoke-Tool -FilePath $script:Docker -Arguments @('image', 'ls', '--format', '{{.Repository}}:{{.Tag}}', 'missum-ai/image') -TimeoutSeconds 60 -Quiet
    $names = @($tags.Output -split "`r?`n" | Where-Object { $_ -like 'missum-ai/image:*' })
    if ($names.Count -gt 0) { Invoke-Tool -FilePath $script:Docker -Arguments (@('image', 'rm') + $names) -TimeoutSeconds 120 -Quiet | Out-Null }

    $folder = Join-Path $ModelRoot 'image\z-image'
    foreach ($name in @('z_image_turbo-Q4_K.gguf', 'ae.safetensors', 'Qwen3-4B-Instruct-2507-Q4_K_M.gguf')) {
        foreach ($file in @((Join-Path $folder $name), (Join-Path $folder "$name.part"))) {
            if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
            Write-LogLine "Früheres Bildmodell wird entfernt: $file"
            Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
        }
    }
    # Only folders that are empty now: anything else in them is not from this installer.
    foreach ($empty in @($folder, (Split-Path $folder -Parent))) {
        if ((Test-Path -LiteralPath $empty -PathType Container) -and @(Get-ChildItem -LiteralPath $empty -Force).Count -eq 0) {
            Remove-Item -LiteralPath $empty -Force -ErrorAction SilentlyContinue
        }
    }
}

function Wait-Healthy {
    param([double] $From, [double] $To, [string[]] $Services)
    Set-Step $From 'Dienste starten' 'Warte, bis alle Missum-Dienste bereit sind …'
    $deadline = [DateTime]::UtcNow.AddMinutes(15)
    while ($true) {
        $result = Invoke-Tool -FilePath $script:Docker -Arguments @('ps', '--all', '--filter', "label=com.docker.compose.project=$ComposeProject",
            '--format', '{{.Labels}}|{{.Status}}') -TimeoutSeconds 60 -Quiet
        $states = @{}
        foreach ($line in ($result.Output -split "`r?`n" | Where-Object { $_ })) {
            $labels, $status = $line -split '\|', 2
            $service = [Text.RegularExpressions.Regex]::Match($labels, '(?:^|,)com\.docker\.compose\.service=([^,]+)').Groups[1].Value
            if ($service) { $states[$service] = $status }
        }
        $ready = @($Services | Where-Object { $states.ContainsKey($_) -and $states[$_] -match '^Up' -and $states[$_] -notmatch 'starting|unhealthy' })
        $broken = @($Services | Where-Object { $states.ContainsKey($_) -and $states[$_] -match 'unhealthy|^Exited|^Dead' })
        Set-Fraction ($From + ($To - $From) * $ready.Count / $Services.Count) ("{0} von {1} Diensten bereit" -f $ready.Count, $Services.Count)
        if ($ready.Count -eq $Services.Count) { break }
        if ([DateTime]::UtcNow -gt $deadline -or ($broken.Count -gt 0 -and [DateTime]::UtcNow -gt $deadline.AddMinutes(-12))) {
            $names = if ($broken.Count) { $broken } else { @($Services | Where-Object { $ready -notcontains $_ }) }
            foreach ($name in $names) {
                Write-LogLine "--- letzte Ausgabe von $name ---"
                Invoke-Tool -FilePath $script:Docker -Arguments @('compose', '--project-name', $ComposeProject, '--env-file', $EnvironmentFile,
                    '-f', $ComposeFile, 'logs', '--no-color', '--tail', '40', $name) -TimeoutSeconds 60 | Out-Null
            }
            throw ('Diese Missum-Dienste wurden nicht bereit: {0}. Details stehen im Protokoll.' -f ($names -join ', '))
        }
        Wait-Seconds 5
    }
    $live = $null
    for ($i = 0; $i -lt 24 -and -not $live; $i++) {
        try { $live = Invoke-RestMethod -Uri 'http://127.0.0.1:8080/v1/health/live' -TimeoutSec 5 } catch { Wait-Seconds 5 }
    }
    if (-not $live) { throw 'Das Missum-Gateway antwortet nicht unter http://127.0.0.1:8080.' }
    Write-LogLine 'Gateway erreichbar: http://127.0.0.1:8080'
}

# ---------------------------------------------------------------- main

$exitCode = 1
try {
    if ($StatusDirectory) {
        New-Item -ItemType Directory -Path $StatusDirectory -Force | Out-Null
        Remove-Item -LiteralPath (Join-Path $StatusDirectory 'error.txt'), (Join-Path $StatusDirectory 'cancel') -Force -ErrorAction SilentlyContinue
    }
    Write-LogLine ("Missum KI-Stack-Einrichtung: Quellen {0}, Daten {1}, Komponenten: Basis{2}" -f $StackRoot, $DataRoot,
        $(if ($WantSpeech) { ', Sprache' } else { '' }))
    if (-not (Test-Path -LiteralPath $ComposeFile)) { throw "Die KI-Stack-Dateien fehlen ($ComposeFile). Installiere Missum erneut." }
    $manifestFile = Join-Path $StackRoot 'aistack.manifest.json'
    $imageVersion = if (Test-Path -LiteralPath $manifestFile) { (Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json).version } else { Split-Path $StackRoot -Leaf }
    if ($imageVersion -notmatch '^\d+\.\d+\.\d+$') { throw "Unbekannte KI-Stack-Version: $imageVersion" }

    $modelShare = if ($WantSpeech) { 0.35 } else { 0.0 }
    Wait-DockerEngine 0.00 0.03
    $gpus = Get-GpuCount
    if ($gpus -eq 0) { throw 'Keine NVIDIA-Grafikkarte gefunden (nvidia-smi). Die Missum-Dienste brauchen eine NVIDIA-GPU mit aktuellem Treiber.' }

    Set-Step 0.03 'Konfiguration vorbereiten' $DataRoot
    foreach ($folder in @($ModelRoot, (Join-Path $DataRoot 'data\database'), (Join-Path $DataRoot 'data\uploads'),
            (Join-Path $DataRoot 'data\artifacts\worker'), (Join-Path $DataRoot 'data\logs'))) {
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
    }
    Write-EnvironmentFile -ImageVersion $imageVersion -GpuCount $gpus
    Write-LogLine "stack.env geschrieben: $EnvironmentFile"

    Install-WorkerModels 0.04 (0.04 + $modelShare)

    $pullAt = 0.04 + $modelShare
    Set-Step $pullAt 'Basis-Images laden' 'Proxy (Caddy) und Websuche (SearXNG)'
    Invoke-Compose -Arguments @('pull', '--quiet', 'caddy', 'searxng') -Failure 'Die Basis-Images konnten nicht geladen werden'

    $build = @('gateway', 'media') + $(if ($WantSpeech) { @('speech') } else { @() })
    Build-Images ($pullAt + 0.02) 0.92 $build

    $services = @('caddy', 'gateway', 'searxng') + $build[1..($build.Count - 1)]
    Set-Step 0.92 'Dienste starten'
    Invoke-Compose -Arguments (@('up', '--detach', '--no-build', '--pull', 'missing') + $services) -Failure 'Die Missum-Dienste konnten nicht gestartet werden'
    Wait-Healthy 0.94 1.0 $services
    # The stack works already: a leftover that cannot be removed now goes with the next setup.
    try { Remove-RetiredImageService } catch [TimeoutException] { Write-LogLine $_.Exception.Message }

    Set-Step 1.0 'Der lokale KI-Stack ist eingerichtet' ("Protokoll: $LogPath")
    $exitCode = 0
} catch {
    $cancelled = $_.Exception -is [OperationCanceledException] -or ($_.Exception.InnerException -is [OperationCanceledException])
    $message = if ($cancelled) { 'Die Einrichtung wurde abgebrochen.' } else { $_.Exception.Message }
    $exitCode = if ($cancelled) { 2 } else { 1 }
    Write-LogLine ("FEHLER: " + $message)
    if (-not $cancelled) { $script:Log.WriteLine($_.ScriptStackTrace) }
    $script:Title = if ($cancelled) { 'Abgebrochen' } else { 'Einrichtung fehlgeschlagen' }
    $script:Detail = $message
    Write-StatusFile -Force
    if ($StatusDirectory) { [IO.File]::WriteAllText((Join-Path $StatusDirectory 'error.txt'), $message + "`r`n" + "Protokoll: $LogPath", $Utf8Bom) }
} finally {
    $script:Log.Dispose()
}
exit $exitCode
