using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Missum.App.Services;

/// <summary>State of Missum's native llama.cpp build compared with the newest Unsloth release.</summary>
public sealed record LlamaRuntimeStatus(string? Installed, string? InstalledVariant, bool InstalledIsUnsloth, string? Latest, string? CheckError)
{
    public bool UpToDate => InstalledIsUnsloth && Latest is not null && string.Equals(Installed, Latest, StringComparison.Ordinal);
}

/// <summary>
/// Settings card „Unsloth llama.cpp“: checks whether the pinned build is the newest Unsloth release and updates it in
/// one go – install (digest-verified, variant chosen for this PC's GPUs), check the GPUs, pin, restart the runtime and
/// check it. When any step after the download fails, the previous build is pinned and started again.
/// </summary>
public sealed partial class LlamaRuntimeUpdateService(AssistantRuntimeProfile profile, NativeModelRuntimeService runtime, MissumAiAssistantService assistant)
{
    public const string Repository = "unslothai/llama.cpp";
    private static readonly HttpClient Http = CreateHttpClient();

    private string InstallRoot
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("ASSISTANT_LLAMA_INSTALL_ROOT");
            return Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? Path.Combine(profile.DataDirectory, "NativeRuntime", "llama.cpp") : configured);
        }
    }

    public async Task<LlamaRuntimeStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var (installed, variant, unsloth) = ReadInstalled();
        try
        {
            return new(installed, variant, unsloth, await LatestTagAsync(cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(installed, variant, unsloth, null, "Die neueste Version ließ sich nicht abfragen: " + exception.Message);
        }
    }

    /// <summary>Updates to the newest Unsloth build; returns the pinned build afterwards (the previous one after a rollback throws).</summary>
    public async Task<string> UpdateAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (assistant.IsRunning) throw new InvalidOperationException("Gerade läuft ein AI-Auftrag. Aktualisiere den llama.cpp-Build, wenn nichts mehr läuft.");
        var manager = ApplicationAssets.ResolvePath("Assets", "NativeRuntime", "windows", "manage-llama-server.ps1");
        if (!File.Exists(manager)) throw new FileNotFoundException("Der llama.cpp-Updater fehlt in dieser Missum-Installation.", manager);
        var root = InstallRoot;
        Directory.CreateDirectory(root);
        var previous = AssistantRuntimeProfile.ResolvePinnedNativeBinaryPath(profile.StackDataRoot);
        var manifestPath = Path.Combine(root, "current-release.json");
        var previousManifest = File.Exists(manifestPath) ? await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false) : null;

        progress.Report("Neueste Unsloth-Version abfragen …");
        var latest = await LatestTagAsync(cancellationToken).ConfigureAwait(false);
        progress.Report($"Unsloth-Build {latest} laden und prüfen …");
        var resolved = Path.Combine(root, "settings-update-" + Guid.NewGuid().ToString("N") + ".path");
        string binary;
        try
        {
            await RunPowerShellAsync(manager, ["-Action", "Update", "-InstallRoot", root, "-ResolvedPathFile", resolved, "-SkipFirewall"],
                TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
            binary = Path.GetFullPath((await File.ReadAllTextAsync(resolved, cancellationToken).ConfigureAwait(false)).Trim());
        }
        finally { File.Delete(resolved); }
        var (installed, variant, unsloth) = ReadInstalled(binary);
        // manage-llama-server falls back to the last verified build when the download fails: that is no update.
        if (!unsloth || !string.Equals(installed, latest, StringComparison.Ordinal))
            throw new InvalidOperationException($"Der Unsloth-Build {latest} ließ sich nicht laden; Missum nutzt weiter den bisherigen Build.");
        if (previous is not null && string.Equals(previous, binary, StringComparison.OrdinalIgnoreCase))
        {
            progress.Report("Der Build ist bereits aktuell.");
            return installed + "-" + variant;
        }

        try
        {
            progress.Report("Grafikkarten mit dem neuen Build prüfen …");
            var devices = await RunAsync(binary, ["--list-devices"], TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
            if (variant?.StartsWith("cuda", StringComparison.Ordinal) == true && !CudaDevice().IsMatch(devices))
                throw new InvalidOperationException("Der neue Build erkennt keine CUDA-Grafikkarte.");
            progress.Report("Neuen Build festlegen und die Laufzeit neu starten …");
            await RunPowerShellAsync(manager, ["-Action", "Pin", "-ServerPath", binary, "-PinDataRoot", profile.StackDataRoot], TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            await runtime.RestartAsync(profile.GatewayUri, cancellationToken).ConfigureAwait(false);
            await CheckModelsAsync(cancellationToken).ConfigureAwait(false);
            progress.Report($"Missum nutzt jetzt {installed}-{variant}.");
            return installed + "-" + variant;
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (previous is null || !File.Exists(previous)) throw new InvalidOperationException("Der neue Build funktioniert nicht: " + failure.Message, failure);
            progress.Report("Der neue Build funktioniert nicht – der bisherige wird wiederhergestellt …");
            try
            {
                await RunPowerShellAsync(manager, ["-Action", "Pin", "-ServerPath", previous, "-PinDataRoot", profile.StackDataRoot], TimeSpan.FromMinutes(1), CancellationToken.None).ConfigureAwait(false);
                if (previousManifest is not null) await File.WriteAllTextAsync(manifestPath, previousManifest, CancellationToken.None).ConfigureAwait(false);
                await runtime.RestartAsync(profile.GatewayUri, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception rollback) when (rollback is not OutOfMemoryException)
            {
                throw new InvalidOperationException($"Der neue Build funktioniert nicht ({failure.Message}), und der bisherige ließ sich nicht wieder starten: {rollback.Message}", failure);
            }
            throw new InvalidOperationException($"Der neue Build funktioniert nicht ({failure.Message}). Missum nutzt wieder den bisherigen Build.", failure);
        }
    }

    /// <summary>Tag and variant of the pinned (or given) llama-server and whether it is an Unsloth build.</summary>
    private (string? Tag, string? Variant, bool Unsloth) ReadInstalled(string? binary = null)
    {
        binary ??= AssistantRuntimeProfile.ResolvePinnedNativeBinaryPath(profile.StackDataRoot);
        try
        {
            var manifestPath = Path.Combine(InstallRoot, "current-release.json");
            if (File.Exists(manifestPath))
            {
                using var json = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var root = json.RootElement;
                string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (binary is null || string.Equals(Text("serverPath"), binary, StringComparison.OrdinalIgnoreCase))
                    return (Text("releaseTag"), Text("variant"), string.Equals(Text("repository"), Repository, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
        // Pinned without a matching manifest: the version folder names the build (b<build> official, b<build>-mix-<commit>-<variant> Unsloth).
        if (binary is not null && VersionFolder().Match(binary) is { Success: true } match)
            return (match.Groups["tag"].Value, match.Groups["variant"].Success ? match.Groups["variant"].Value : null, match.Groups["variant"].Success);
        return (null, null, false);
    }

    private static async Task<string> LatestTagAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false), cancellationToken: timeout.Token).ConfigureAwait(false);
        return json.RootElement.GetProperty("tag_name").GetString() ?? throw new JsonException("Kein Release-Tag.");
    }

    private async Task CheckModelsAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await Http.GetAsync($"http://127.0.0.1:{profile.NativePort}/v1/models", timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false), cancellationToken: timeout.Token).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("data", out var models) || models.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Die neu gestartete Laufzeit listet keine Modelle.");
    }

    private static Task<string> RunPowerShellAsync(string script, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken) =>
        RunAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, .. arguments], limit, cancellationToken);

    private static async Task<string> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(fileName) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException(fileName + " ließ sich nicht starten.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException($"{Path.GetFileName(fileName)} brauchte länger als {limit.TotalMinutes:0} Minuten.");
        }
        var text = (await output.ConfigureAwait(false)) + (await error.ConfigureAwait(false));
        if (process.ExitCode != 0)
        {
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            throw new InvalidOperationException(string.Join(" ", lines.TakeLast(3)));
        }
        return text;
    }

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient(new HttpClientHandler { UseProxy = true });
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Missum-llama-runtime", "1.0"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    [GeneratedRegex(@"(?m)^\s*CUDA[0-9]+:")]
    private static partial Regex CudaDevice();

    [GeneratedRegex(@"[\\/]versions[\\/](?<tag>b[0-9]+(?:-mix-[0-9a-f]+)?)(?:-(?<variant>[a-z0-9]+(?:-[A-Za-z0-9]+)*))?[\\/]", RegexOptions.IgnoreCase)]
    private static partial Regex VersionFolder();
}
