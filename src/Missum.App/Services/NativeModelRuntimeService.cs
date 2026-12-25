using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>Starts the installed Windows runtime when this PC also hosts the configured gateway.</summary>
public sealed class NativeModelRuntimeService : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<Uri, bool> _isLocalGateway;
    private readonly Func<CancellationToken, Task<bool>> _probe;
    private readonly Func<CancellationToken, Task> _start;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<CancellationToken, Task> _stop;
    private readonly Func<CancellationToken, Task> _stopOwned;
    private readonly Func<Uri, CancellationToken, Task<bool?>> _gatewayIdle;
    private readonly TimeSpan _shutdownDrainTimeout;
    private readonly string _runtimeEndpoint;
    private readonly NativeSessionCacheCleanupService? _cacheCleanup;
    private readonly Func<string>? _modelRoot;
    private readonly Func<CancellationToken, Task<string?>>? _runningModelRoot;
    private readonly Func<string, CancellationToken, Task>? _startAtModelRoot;
    private readonly Func<string, CancellationToken, Task>? _validateModelRoot;
    // After a switch of the AI model folder the gateway restarts once and reads the new folder from this runtime.
    private readonly Func<Uri, CancellationToken, Task<bool>>? _restartGateway;
    private readonly Func<bool> _autostartDisabled;
    private string? _checkedModelRoot;
    private int _stopping;
    private bool _stopped;
    private DateTimeOffset _nextProbe;
    private Exception? _lastFailure;

    public NativeModelRuntimeService()
        : this(AssistantRuntimeProfile.Resolve()) { }

    public NativeModelRuntimeService(AssistantRuntimeProfile profile, SettingsCoordinator? settings = null,
        MissumAiStackLifecycleService? stack = null)
        : this(
            IsLocalGateway,
            token => ProbeAsync(profile.NativePort, token),
            token => RunInstalledRuntimeAsync(profile, "Start", token),
            () => DateTimeOffset.UtcNow,
            token => RunInstalledRuntimeAsync(profile, "Stop", token),
            runtimeEndpoint: $"http://127.0.0.1:{profile.NativePort}",
            stopOwned: token => RunInstalledRuntimeAsync(profile, "Stop", token, ownedShutdown: true),
            modelRoot: () => settings?.Current.LocalAiModelDirectory ?? ResolveModelRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            runningModelRoot: token => ReadRunningModelRootAsync(profile.NativeStateDirectory, token),
            startAtModelRoot: (root, token) => RunInstalledRuntimeAsync(profile, "Start", token, modelRoot: root),
            validateModelRoot: ValidateModelRootAsync,
            restartGateway: stack is null ? null : (gateway, token) => stack.RestartGatewayAsync(gateway, token),
            autostartDisabled: EnvironmentDisablesAutostart)
    {
        _cacheCleanup = new(profile);
    }

    internal NativeModelRuntimeService(Func<Uri, bool> isLocalGateway,
        Func<CancellationToken, Task<bool>> probe, Func<CancellationToken, Task> start,
        Func<DateTimeOffset>? now = null, Func<CancellationToken, Task>? stop = null,
        Func<Uri, CancellationToken, Task<bool?>>? gatewayIdle = null, TimeSpan? shutdownDrainTimeout = null,
        string runtimeEndpoint = "http://127.0.0.1:8081", Func<CancellationToken, Task>? stopOwned = null,
        NativeSessionCacheCleanupService? cacheCleanup = null,
        Func<string>? modelRoot = null, Func<CancellationToken, Task<string?>>? runningModelRoot = null,
        Func<string, CancellationToken, Task>? startAtModelRoot = null,
        Func<string, CancellationToken, Task>? validateModelRoot = null,
        Func<Uri, CancellationToken, Task<bool>>? restartGateway = null,
        // Only the app reads the environment switch. A service built from parts (tests) behaves the same in every
        // environment, also inside an isolated build that sets the switch for its smoke check.
        Func<bool>? autostartDisabled = null)
    {
        _autostartDisabled = autostartDisabled ?? (static () => false);
        _isLocalGateway = isLocalGateway;
        _probe = probe;
        _start = start;
        _stop = stop ?? StopDefaultRuntimeAsync;
        _stopOwned = stopOwned ?? _stop;
        _gatewayIdle = gatewayIdle ?? ProbeGatewayIdleAsync;
        _shutdownDrainTimeout = shutdownDrainTimeout ?? TimeSpan.FromSeconds(15);
        if (_shutdownDrainTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(shutdownDrainTimeout));
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _runtimeEndpoint = runtimeEndpoint;
        _cacheCleanup = cacheCleanup;
        _modelRoot = modelRoot;
        _runningModelRoot = runningModelRoot;
        _startAtModelRoot = startAtModelRoot;
        _validateModelRoot = validateModelRoot;
        _restartGateway = restartGateway;
    }

    public async Task EnsureStartedAsync(Uri gateway, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _stopping) != 0) return;
        // Publish smoke checks use an isolated data profile and must not start shared AI services.
        if (_autostartDisabled()
            || !_isLocalGateway(gateway)) return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            var desiredRoot = _modelRoot?.Invoke();
            if (_now() < _nextProbe && SameModelRoot(desiredRoot, _checkedModelRoot))
            {
                if (_lastFailure is not null)
                    throw new InvalidOperationException(_lastFailure.Message, _lastFailure);
                await FlushDeletedSessionCachesAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            _checkedModelRoot = desiredRoot;
            var switchedModelRoot = false;
            var running = await _probe(cancellationToken).ConfigureAwait(false);
            if (running && desiredRoot is not null && _runningModelRoot is not null)
            {
                var actualRoot = await _runningModelRoot(cancellationToken).ConfigureAwait(false);
                if (actualRoot is null)
                    throw new InvalidOperationException("Der Modellordner der laufenden nativen Runtime konnte nicht sicher bestimmt werden. Die vorhandene Runtime wird nicht beendet.");
                if (!SameModelRoot(actualRoot, desiredRoot))
                {
                    // A saved preference may change during a long model run.
                    // Keep the resident model and its KV until the owner is idle.
                    if (await _gatewayIdle(gateway, cancellationToken).ConfigureAwait(false) is not true)
                    {
                        _lastFailure = null;
                        _nextProbe = _now().AddSeconds(2);
                        return;
                    }
                    if (_validateModelRoot is not null)
                        await _validateModelRoot(desiredRoot, cancellationToken).ConfigureAwait(false);
                    // Network validation can take time; recheck before shutdown.
                    if (await _gatewayIdle(gateway, cancellationToken).ConfigureAwait(false) is not true)
                    {
                        _lastFailure = null;
                        _nextProbe = _now().AddSeconds(2);
                        return;
                    }
                    await _stop(cancellationToken).ConfigureAwait(false);
                    running = false;
                    switchedModelRoot = true;
                }
            }
            if (!running)
            {
                if (desiredRoot is not null && _startAtModelRoot is not null)
                    await _startAtModelRoot(desiredRoot, cancellationToken).ConfigureAwait(false);
                else await _start(cancellationToken).ConfigureAwait(false);
                if (!await _probe(cancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException($"Windows llama.cpp wurde gestartet, ist auf {_runtimeEndpoint} aber noch nicht erreichbar.");
                // The gateway still holds the old folder's model list, errors and caches.
                if (switchedModelRoot && _restartGateway is not null)
                    await _restartGateway(gateway, cancellationToken).ConfigureAwait(false);
            }
            await FlushDeletedSessionCachesAsync(cancellationToken).ConfigureAwait(false);
            _lastFailure = null;
            _nextProbe = _now().AddSeconds(5);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _lastFailure = exception;
            _nextProbe = _now().AddSeconds(10);
            throw;
        }
        finally { _gate.Release(); }
    }

    public void BeginShutdown() => Interlocked.Exchange(ref _stopping, 1);

    /// <summary>
    /// Restarts this PC's runtime so it runs the currently pinned llama-server (after an update or a rollback).
    /// Refused while the gateway reports running or queued AI work; an unreachable gateway has no work to lose.
    /// </summary>
    public async Task RestartAsync(Uri gateway, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _stopping) != 0) throw new InvalidOperationException("Missum wird gerade beendet.");
        if (_autostartDisabled() || !_isLocalGateway(gateway))
            throw new InvalidOperationException("Die native llama.cpp-Laufzeit wird nicht von diesem PC aus gestartet.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await _gatewayIdle(gateway, cancellationToken).ConfigureAwait(false) is false)
                throw new InvalidOperationException("Gerade läuft ein AI-Auftrag. Die Laufzeit wird erst neu gestartet, wenn nichts mehr läuft.");
            if (await _probe(cancellationToken).ConfigureAwait(false)) await _stop(cancellationToken).ConfigureAwait(false);
            var root = _modelRoot?.Invoke();
            if (root is not null && _startAtModelRoot is not null) await _startAtModelRoot(root, cancellationToken).ConfigureAwait(false);
            else await _start(cancellationToken).ConfigureAwait(false);
            if (!await _probe(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException($"Windows llama.cpp wurde gestartet, ist auf {_runtimeEndpoint} aber nicht erreichbar.");
            _checkedModelRoot = root;
            _lastFailure = null;
            _stopped = false;
            _nextProbe = _now().AddSeconds(5);
        }
        finally { _gate.Release(); }
    }

    internal async Task ConfirmConfiguredModelRootAsync(string root, CancellationToken token)
    {
        if (_runningModelRoot is not null
            && !SameModelRoot(await _runningModelRoot(token).ConfigureAwait(false), root))
            throw new InvalidOperationException("Modellordner gespeichert. Der lokale Modellserver verwendet ihn, sobald er im Leerlauf ist und die nächste Verbindung aufgebaut wird.");
    }

    private static bool SameModelRoot(string? left, string? right)
    {
        var first = left is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
        var second = right is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
        if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase)) return true;
        // Older sessions report the hub subfolder; the catalog resolves both
        // forms to the same cache, so switching between them must not restart it.
        var cache = ResolveModelRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var hub = Path.Combine(cache, "hub");
        return (string.Equals(first, cache, StringComparison.OrdinalIgnoreCase) && string.Equals(second, hub, StringComparison.OrdinalIgnoreCase))
            || (string.Equals(second, cache, StringComparison.OrdinalIgnoreCase) && string.Equals(first, hub, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string?> ReadRunningModelRootAsync(string stateDirectory, CancellationToken token)
    {
        try
        {
            await using var stream = File.OpenRead(Path.Combine(stateDirectory, "runtime.json"));
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            return json.RootElement.TryGetProperty("modelRoot", out var root) && root.ValueKind == JsonValueKind.String
                ? root.GetString() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static async Task ValidateModelRootAsync(string root, CancellationToken token)
    {
        try
        {
            // Windows may take seconds to resolve an offline SMB share. Never
            // perform that probe on the dispatcher, or stop the usable runtime first.
            if (!await Task.Run(() => Directory.Exists(root), token).WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false))
                throw new DirectoryNotFoundException($"Der AI-Modellordner ist nicht erreichbar: {root}. Netzwerkverbindung und Ordnerfreigabe prüfen.");
        }
        catch (TimeoutException exception)
        {
            throw new IOException($"Der AI-Modellordner antwortet nicht: {root}. Netzwerkverbindung und Ordnerfreigabe prüfen.", exception);
        }
    }

    private async Task FlushDeletedSessionCachesAsync(CancellationToken cancellationToken)
    {
        if (_cacheCleanup is not null && !await _cacheCleanup.FlushAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Die native Runtime bereinigt noch KV-Caches gelöschter Sitzungen. Der Auftrag bleibt gespeichert.");
    }

    public async Task StopAsync(Uri gateway, CancellationToken cancellationToken = default)
    {
        BeginShutdown();
        if (_autostartDisabled()
            || !_isLocalGateway(gateway)) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_stopped) return;
            // The HTTP cancel acknowledgement precedes native cancellation and
            // its durable KV snapshot. Keep the shared runtime alive until the
            // gateway confirms all leases, workloads and queued work drained.
            // Unknown status must not kill another portable instance's run.
            if (!await WaitForGatewayIdleAsync(gateway, cancellationToken).ConfigureAwait(false)) return;
            await _stop(cancellationToken).ConfigureAwait(false);
            _stopped = true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Stops this profile's Windows supervisor after the application has stopped its
    /// runs and local services. Unlike a shared drain, gateway reachability is not an
    /// authorization check: the saved supervisor identity confines the stop to this
    /// profile and its Job Object owns the main and subagent model processes.
    /// </summary>
    public async Task StopOwnedAsync(Uri gateway, CancellationToken cancellationToken = default)
    {
        BeginShutdown();
        if (_autostartDisabled() || !_isLocalGateway(gateway)) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_stopped) return;
            await _stopOwned(cancellationToken).ConfigureAwait(false);
            _stopped = true;
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> WaitForGatewayIdleAsync(Uri gateway, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_shutdownDrainTimeout);
        try
        {
            while (true)
            {
                var idle = await _gatewayIdle(gateway, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                if (idle is null) return false;
                if (idle.Value) return true;
                await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return false; }
    }

    private static async Task<bool?> ProbeGatewayIdleAsync(Uri gateway, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        try
        {
            using var response = await http.GetAsync(new Uri(gateway, "v1/gpu/status"), timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
                cancellationToken: timeout.Token).ConfigureAwait(false);
            return ReadGatewayIdle(json.RootElement);
        }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    internal static bool? ReadGatewayIdle(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty("queueLength", out var queue) || queue.ValueKind != JsonValueKind.Number
            || !queue.TryGetInt32(out var queued) || queued < 0
            || !status.TryGetProperty("activeWorkloads", out var workloads) || workloads.ValueKind != JsonValueKind.Array)
            return null;
        if (queued > 0 || workloads.GetArrayLength() > 0) return false;
        // MissumAiProtocol omits null-valued fields. An absent activeLease is the
        // normal null representation only after both explicit counters are idle.
        if (!status.TryGetProperty("activeLease", out var lease) || lease.ValueKind == JsonValueKind.Null) return true;
        return lease.ValueKind == JsonValueKind.String ? false : null;
    }

    internal static bool IsLocalGateway(Uri gateway)
    {
        if (gateway.IsLoopback || string.Equals(gateway.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(gateway.Host.Trim('[', ']'), out var address)) return false;
        if (IPAddress.IsLoopback(address)) return true;
        return NetworkInterface.GetAllNetworkInterfaces().SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Any(item => item.Address.MapToIPv6().Equals(address.MapToIPv6()));
    }

    private static bool EnvironmentDisablesAutostart() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASSISTANT_DISABLE_RUNTIME_AUTOSTART"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY"));

    private static Task StopDefaultRuntimeAsync(CancellationToken cancellationToken) =>
        RunInstalledRuntimeAsync(AssistantRuntimeProfile.Resolve(), "Stop", cancellationToken);

    private static async Task<bool> ProbeAsync(int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        try
        {
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/health", timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    private static async Task RunInstalledRuntimeAsync(
        AssistantRuntimeProfile profile,
        string action,
        CancellationToken cancellationToken,
        bool ownedShutdown = false,
        string? modelRoot = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var stateDirectory = profile.NativeStateDirectory;
        // Use stable paths instead of the single-file extraction directory. The supervisor remains
        // identifiable for shutdown and across application updates.
        var supportDirectory = Path.Combine(stateDirectory, "support");
        foreach (var relative in new[] { Path.Combine("windows", "manage-coding-llama.ps1"), Path.Combine("windows", "manage-llama-server.ps1"), Path.Combine("windows", "manage-image-runtime.ps1"), Path.Combine("windows", "manage-python-runtime.ps1"), Path.Combine("workers", "coding", "session_cache.py"), Path.Combine("workers", "coding", "kv_measurements.py"), Path.Combine("workers", "coding", "projector_precision.py"), Path.Combine("workers", "coding", "image_runtime.py"), Path.Combine("workers", "coding", "catalog.py") })
        {
            var source = ApplicationAssets.ResolvePath("Assets", "NativeRuntime", relative);
            if (!File.Exists(source))
                throw new FileNotFoundException("Die portable Anwendung enthält die Hilfsdateien für Windows llama.cpp nicht. Bitte die Anwendung vollständig aktualisieren.", source);
            var destination = Path.Combine(supportDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var contents = await File.ReadAllBytesAsync(source, cancellationToken).ConfigureAwait(false);
            var previous = File.Exists(destination) ? await File.ReadAllBytesAsync(destination, cancellationToken).ConfigureAwait(false) : null;
            if (previous is null || !contents.AsSpan().SequenceEqual(previous))
            {
                var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllBytesAsync(temporary, contents, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, destination, overwrite: true);
            }
        }

        if (string.Equals(action, "Start", StringComparison.OrdinalIgnoreCase)
            && !profile.HasExplicitNativeBinaryPath)
        {
            // Recheck immediately before updating: a migrated stack or the launcher can
            // pin its verified executable after the application profile was resolved.
            var pinnedBinary = AssistantRuntimeProfile.ResolvePinnedNativeBinaryPath(profile.StackDataRoot);
            profile = pinnedBinary is not null
                ? profile with { NativeBinaryPath = pinnedBinary, HasExplicitNativeBinaryPath = true }
                : profile with { NativeBinaryPath = await EnsureOfficialLlamaRuntimeAsync(profile, supportDirectory, cancellationToken).ConfigureAwait(false) };
        }

        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = supportDirectory,
        };
        // A detached Python/llama descendant can inherit pipe handles even after the
        // PowerShell launcher exits. Never wait for its process-lifetime stdout EOF.
        var errorFile = Path.Combine(stateDirectory, "startup-" + Guid.NewGuid().ToString("N") + ".error.txt");
        foreach (var argument in BuildRuntimeManagerArguments(profile, action, supportDirectory, errorFile, userProfile,
                     shutdownTimeoutSeconds: ownedShutdown ? 20 : null, modelRoot: modelRoot))
            info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("Der Starthelfer für Windows llama.cpp konnte nicht gestartet werden.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // First startup can include a verified CPython download and extraction as
        // well as the native router's own network-model discovery. Its separate
        // internal deadlines still apply; never shorten caller cancellation or Stop.
        var managerTimeout = ResolveRuntimeManagerTimeout(action, ownedShutdown);
        timeout.CancelAfter(managerTimeout);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            // Confine cancellation to this helper's process tree. An already detached
            // supervisor remains profile-owned and is stopped by StopOwnedAsync.
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (cancellationToken.IsCancellationRequested) throw;
            throw new InvalidOperationException($"Windows llama.cpp: Aktion {action} hat das Zeitlimit von {managerTimeout.TotalSeconds:0} Sekunden überschritten. Diagnose: {Path.Combine(stateDirectory, "stderr.log")}");
        }
        if (process.ExitCode != 0)
        {
            var error = File.Exists(errorFile) ? (await File.ReadAllTextAsync(errorFile, cancellationToken).ConfigureAwait(false)).Trim()
                : $"Starthelfer beendet mit Exitcode {process.ExitCode}. Diagnose: {Path.Combine(stateDirectory, "stderr.log")}";
            throw new InvalidOperationException($"Windows llama.cpp: Aktion {action} fehlgeschlagen: {error}");
        }
    }

    internal static TimeSpan ResolveRuntimeManagerTimeout(string action, bool ownedShutdown) =>
        TimeSpan.FromSeconds(string.Equals(action, "Stop", StringComparison.OrdinalIgnoreCase)
            ? ownedShutdown ? 35 : 660
            : 660);

    private static async Task<string> EnsureOfficialLlamaRuntimeAsync(
        AssistantRuntimeProfile profile,
        string supportDirectory,
        CancellationToken cancellationToken)
    {
        var installRoot = Environment.GetEnvironmentVariable("ASSISTANT_LLAMA_INSTALL_ROOT");
        if (string.IsNullOrWhiteSpace(installRoot))
            installRoot = Path.Combine(profile.DataDirectory, "NativeRuntime", "llama.cpp");
        installRoot = Path.GetFullPath(installRoot);
        var resolvedPathFile = Path.Combine(profile.NativeStateDirectory, "official-llama-server.path");
        var updater = Path.Combine(supportDirectory, "windows", "manage-llama-server.ps1");
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = supportDirectory,
        };
        foreach (var argument in BuildRuntimeUpdaterArguments(updater, installRoot, resolvedPathFile))
            info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("Der GitHub-Updater für Windows llama.cpp konnte nicht gestartet werden.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (cancellationToken.IsCancellationRequested) throw;
            throw new InvalidOperationException("Das automatische llama.cpp-Update hat das Zeitlimit von 30 Minuten überschritten.");
        }
        if (process.ExitCode != 0 || !File.Exists(resolvedPathFile))
            throw new InvalidOperationException($"Das automatische llama.cpp-Update ist fehlgeschlagen (Exitcode {process.ExitCode}).");
        var binary = (await File.ReadAllTextAsync(resolvedPathFile, cancellationToken).ConfigureAwait(false)).Trim();
        if (string.IsNullOrWhiteSpace(binary) || !Path.IsPathFullyQualified(binary) || !File.Exists(binary)
            || !string.Equals(Path.GetFileName(binary), "llama-server.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Der llama.cpp-Updater lieferte keinen gültigen nativen Serverpfad.");
        var root = installRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        binary = Path.GetFullPath(binary);
        if (!binary.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Der llama.cpp-Updater lieferte einen Pfad außerhalb seines Installationsverzeichnisses.");
        return binary;
    }

    internal static string[] BuildRuntimeUpdaterArguments(string updater, string installRoot, string resolvedPathFile) =>
    [
        "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", updater,
        "-Action", "Update", "-InstallRoot", installRoot, "-ResolvedPathFile", resolvedPathFile, "-SkipFirewall",
    ];

    internal static string[] BuildRuntimeManagerArguments(
        AssistantRuntimeProfile profile,
        string action,
        string supportDirectory,
        string errorFile,
        string userProfile,
        int? shutdownTimeoutSeconds = null,
        string? modelRoot = null)
    {
        if (shutdownTimeoutSeconds is <= 0 or > 600)
            throw new ArgumentOutOfRangeException(nameof(shutdownTimeoutSeconds));
        return
        [
            "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(supportDirectory, "windows", "manage-coding-llama.ps1"),
            "-Action", action,
            "-StateDirectory", profile.NativeStateDirectory,
            "-ModelRoot", modelRoot ?? ResolveModelRoot(userProfile),
            "-BinaryPath", profile.NativeBinaryPath,
            "-Port", profile.NativePort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-ErrorFile", errorFile,
            .. (shutdownTimeoutSeconds is { } seconds
                ? new[] { "-ShutdownTimeoutSeconds", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                : Array.Empty<string>()),
        ];
    }

    internal static string ResolveModelRoot(string userProfile) =>
        Path.GetFullPath(Path.Combine(userProfile, ".cache", "huggingface"));

    public void Dispose() => _gate.Dispose();
}
