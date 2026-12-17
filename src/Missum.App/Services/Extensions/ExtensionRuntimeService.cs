using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Core.Extensions;
using Microsoft.Extensions.Hosting;

namespace Missum.App.Services.Extensions;

public interface IExtensionRuntimeService
{
    string? GetDisabledReason(string actionId, string? workspaceRoot);

    Task<JsonElement> InvokeAsync(
        string actionId,
        JsonElement arguments,
        string? workspaceRoot,
        string? modelToolName = null,
        CancellationToken cancellationToken = default);
}

public sealed class ExtensionRuntimeService(
    IAextPackageStore packageStore,
    IExtensionActionCatalog actionCatalog,
    IExtensionHostSupervisor hostSupervisor) : IExtensionRuntimeService, IHostedService
{
    private const string BlenderAction = "com.missum.blender/edit";
    private const string UnrealAction = "com.missum.unreal/edit";
    private readonly ConcurrentDictionary<string, ActiveExtension> _actions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _startupErrors = new();
    private string? _hostExecutable;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _hostExecutable = ResolveHostExecutable();
        try
        {
            var pending = await packageStore.GetActivationCandidatesAsync(_startupErrors.Enqueue, cancellationToken).ConfigureAwait(false);
            foreach (var candidate in pending)
            {
                try { _ = await packageStore.ActivateAsync(candidate, cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    _startupErrors.Enqueue($"{candidate.Manifest.Id}: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _startupErrors.Enqueue(exception.Message);
        }

        IReadOnlyList<AextPackageInspection> active;
        try { active = await packageStore.GetActivePackagesAsync(_startupErrors.Enqueue, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _startupErrors.Enqueue(exception.Message);
            return;
        }

        foreach (var package in active
            .GroupBy(static item => item.Manifest.Id, StringComparer.Ordinal)
            .Select(static group => group.OrderByDescending(
                static item => ParseVersion(item.Manifest.Version)).First()))
        {
            try { Register(package); }
            catch (Exception exception) when (exception is ArgumentException or InvalidDataException or InvalidOperationException)
            {
                _startupErrors.Enqueue($"{package.Manifest.Id}: {exception.Message}");
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public string? GetDisabledReason(string actionId, string? workspaceRoot)
    {
        if (!_actions.TryGetValue(actionId, out var extension))
            return "Die Erweiterung ist nicht aktiv oder wurde beim Start abgelehnt.";
        if (_hostExecutable is null)
            return "ExtensionHost ist in dieser Installation nicht verfügbar.";
        if (!actionCatalog.TryGetAction(actionId, out var action) || action is null)
            return "Die Erweiterungsaktion ist nicht im Action-Katalog registriert.";
        if (SelectEntrypoint(extension, action) is null)
            return action.ActionKind == ExtensionActionKind.SelectableTool
                ? "Das Modellwerkzeug besitzt keinen Gateway- oder Desktop-Sidecar-Entrypoint."
                : "Die Aktion besitzt keinen Desktop-Entrypoint.";
        if (RequiresWorkspace(extension.Manifest.Permissions) && !IsExistingDirectory(workspaceRoot))
            return "Die Erweiterung benötigt einen geöffneten Workspace als Zugriffsgrenze.";
        if (actionId == BlenderAction && !File.Exists(Path.Combine(extension.ContentDirectory, "runtime", "bootstrap.py")))
            return "Für die automatische Blender-Verbindung wird die Missum-Erweiterung Blender ab Version 1.1 benötigt.";
        if (actionId == UnrealAction && !File.Exists(Path.Combine(extension.ContentDirectory, "runtime", "unreal_bootstrap.py")))
            return "Die Unreal-Python-Laufzeit fehlt im Erweiterungspaket.";
        return null;
    }

    public async Task<JsonElement> InvokeAsync(
        string actionId,
        JsonElement arguments,
        string? workspaceRoot,
        string? modelToolName = null,
        CancellationToken cancellationToken = default)
    {
        var disabledReason = GetDisabledReason(actionId, workspaceRoot);
        if (disabledReason is not null) throw new InvalidOperationException(disabledReason);
        var extension = _actions[actionId];
        var hostExecutable = _hostExecutable!;
        var action = actionCatalog.TryGetAction(actionId, out var registeredAction) && registeredAction is not null
            ? registeredAction
            : throw new InvalidOperationException("Die Erweiterungsaktion ist nicht registriert.");
        var entrypoint = SelectEntrypoint(extension, action)
            ?? throw new InvalidOperationException("Für die Erweiterungsaktion fehlt ein passender Sidecar-Entrypoint.");
        var normalizedWorkspace = string.IsNullOrWhiteSpace(workspaceRoot) ? null : Path.GetFullPath(workspaceRoot);
        var grant = new ExtensionPermissionGrant([.. extension.Manifest.Permissions], normalizedWorkspace);
        var invocation = new ExtensionActionInvocation(actionId, arguments.Clone(), grant, modelToolName);
        ExtensionInvocationPolicy.Validate(invocation, extension.Manifest.Permissions, normalizedWorkspace);
        var timeout = TimeSpan.FromSeconds(60);
        var maximumOutputBytes = 1024 * 1024;
        // An action can unlock several model tools. The limits belong to the tool that was actually
        // proposed, so a quick status read does not inherit the budget of a long render call.
        ExtensionToolDescriptor? limitsTool = null;
        if (!string.IsNullOrWhiteSpace(modelToolName)
            && actionCatalog.TryGetToolByModelName(modelToolName, out var proposed)
            && proposed is not null
            && string.Equals(proposed.ActionId, actionId, StringComparison.Ordinal))
            limitsTool = proposed;
        else if (actionCatalog.TryGetTools(actionId, out var siblings) && siblings is { Count: > 0 })
            limitsTool = siblings
                .OrderByDescending(static tool => tool.TimeoutSeconds)
                .ThenByDescending(static tool => tool.MaximumOutputBytes)
                .First();
        if (limitsTool is not null)
        {
            timeout = TimeSpan.FromSeconds(limitsTool.TimeoutSeconds);
            maximumOutputBytes = limitsTool.MaximumOutputBytes;
        }

        if (actionId == BlenderAction)
            invocation = invocation with
            {
                Arguments = await PrepareBlenderArgumentsAsync(extension.ContentDirectory, normalizedWorkspace!,
                    modelToolName, arguments, cancellationToken).ConfigureAwait(false),
            };
        else if (actionId == UnrealAction)
            invocation = invocation with
            {
                Arguments = await PrepareUnrealArgumentsAsync(extension.ContentDirectory, normalizedWorkspace!,
                    modelToolName, arguments, cancellationToken).ConfigureAwait(false),
            };

        await using var host = await hostSupervisor.StartAsync(new(
            hostExecutable,
            new(extension.Manifest.Id, extension.Package.PackageSha256),
            TimeSpan.FromSeconds(10),
            extension.ContentDirectory,
            entrypoint,
            [.. extension.Manifest.Permissions],
            normalizedWorkspace,
            timeout,
            maximumOutputBytes), cancellationToken).ConfigureAwait(false);
        using var actionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        actionTimeout.CancelAfter(timeout + TimeSpan.FromSeconds(5));
        var request = ExtensionHostProtocol.Create(
            ExtensionHostMessageTypes.InvokeAction, Guid.NewGuid().ToString("N"), invocation);
        var response = await host.ExchangeAsync(request, actionTimeout.Token).ConfigureAwait(false);
        if (string.Equals(response.Type, ExtensionHostMessageTypes.Error, StringComparison.Ordinal))
        {
            var error = ExtensionHostProtocol.ReadPayload<ExtensionHostError>(response);
            throw new InvalidOperationException($"Extension-Aktion fehlgeschlagen ({error.Code}): {error.Message}");
        }
        if (!string.Equals(response.Type, ExtensionHostMessageTypes.ActionResult, StringComparison.Ordinal))
            throw new InvalidDataException("ExtensionHost lieferte keine action.result-Antwort.");
        return ExtensionHostProtocol.ReadPayload<ExtensionActionResult>(response).Result.Clone();
    }

    private static async Task<JsonElement> PrepareUnrealArgumentsAsync(string contentDirectory, string workspace,
        string? modelToolName, JsonElement arguments, CancellationToken cancellationToken)
    {
        UnrealApplicationEndpoint? endpoint;
        if (modelToolName == "unreal.connect")
        {
            var projectPath = arguments.TryGetProperty("projectPath", out var project) && project.ValueKind == JsonValueKind.String
                ? project.GetString() : null;
            var engine = arguments.TryGetProperty("engineVersion", out var version) && version.ValueKind == JsonValueKind.String
                ? version.GetString() : null;
            endpoint = await UnrealApplicationLauncher.EnsureStartedAsync(contentDirectory, workspace, projectPath, engine, cancellationToken).ConfigureAwait(false);
        }
        else UnrealApplicationLauncher.TryGetEndpoint(workspace, out endpoint);
        var enriched = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        enriched["_missumUnreal"] = endpoint is null ? null : new JsonObject
        {
            ["port"] = endpoint.Port,
            ["processId"] = endpoint.ProcessId,
            ["token"] = endpoint.Token,
        };
        var launch = UnrealApplicationLauncher.TryGetLaunchInfo(workspace);
        if (launch is not null)
            enriched["_missumUnrealChannel"] = new JsonObject
            {
                ["channel"] = launch.Channel,
                ["pump"] = launch.Pump,
                ["runtimeVersion"] = launch.RuntimeVersion,
                ["bridgeNotice"] = launch.BridgeNotice,
                ["capabilities"] = new JsonArray([.. launch.Capabilities.Select(capability => (JsonNode?)capability)]),
                ["enabledPlugins"] = new JsonArray([.. (launch.EnabledPlugins ?? []).Select(plugin => (JsonNode?)plugin)]),
            };
        // The launcher is resolved without any fixed path. Starting it belongs to the Missum run,
        // because a computer-control run may only carry the two control tools and cannot start it.
        var launcher = modelToolName == "unreal.project" && arguments.TryGetProperty("operation", out var projectOperation)
                && projectOperation.ValueKind == JsonValueKind.String && projectOperation.GetString() == "launcher"
            ? await UnrealLauncherLocator.StartOrReportAsync(cancellationToken).ConfigureAwait(false)
            : UnrealLauncherLocator.Locate();
        if (launcher is not null)
            enriched["_missumUnrealLauncher"] = UnrealLauncherNode(launcher.Executable, launcher.Running, launcher.Source, launcher.ProcessId);
        enriched["_missumUnrealEngines"] = new JsonArray(UnrealApplicationLauncher.DiscoverInstallations()
            .Select(engine => (JsonNode?)new JsonObject
            {
                ["association"] = engine.Association,
                ["version"] = engine.Version.ToString(),
                ["root"] = engine.Root,
            }).ToArray());
        return JsonSerializer.SerializeToElement(enriched);
    }

    /// <summary>
    /// Launcher facts for the adapter. The path is "launcherPath", never "executable": the invocation
    /// policy treats "executable" as a process request, and the Unreal package declares no process
    /// permission, so that name failed every Unreal call once the Epic Games Launcher was installed.
    /// </summary>
    internal static JsonObject UnrealLauncherNode(string executable, bool running, string source, int? processId) => new()
    {
        ["launcherPath"] = executable,
        ["running"] = running,
        ["source"] = source,
        ["processId"] = processId ?? 0,
    };

    private static async Task<JsonElement> PrepareBlenderArgumentsAsync(string contentDirectory, string workspace,
        string? modelToolName, JsonElement arguments, CancellationToken cancellationToken)
    {
        var status = modelToolName == "blender.status";
        var projectPath = status && arguments.TryGetProperty("projectPath", out var project)
            && project.ValueKind == JsonValueKind.String ? project.GetString() : null;
        // Opening an editor window is a deliberate step and belongs to blender.status. Every other
        // tool uses only a window that already exists: a read or a picture request must never start a
        // second Blender beside the window the user opened by hand.
        var observeOnly = !status
            || (arguments.TryGetProperty("connect", out var connect) && connect.ValueKind == JsonValueKind.False)
            || arguments.TryGetProperty("instanceId", out _)
            || arguments.TryGetProperty("visionReview", out _);

        BlenderApplicationEndpoint? endpoint;
        if (observeOnly)
            BlenderApplicationLauncher.TryGetEndpoint(workspace, out endpoint);
        else
            endpoint = await BlenderApplicationLauncher.EnsureStartedAsync(contentDirectory, workspace, projectPath, cancellationToken).ConfigureAwait(false);

        // The launch receipt is local and is never accepted from the model or returned to it.
        var enriched = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        enriched["_missumBlender"] = endpoint is null ? null : new JsonObject
        {
            ["port"] = endpoint.Port,
            ["processId"] = endpoint.ProcessId,
            ["token"] = endpoint.Token,
        };
        return JsonSerializer.SerializeToElement(enriched);
    }

    private void Register(AextPackageInspection package)
    {
        if (package.SignatureVerification.Status != AextSignatureStatus.Verified)
            throw new InvalidDataException("Nur verifizierte Extension-Pakete dürfen registriert werden.");
        if (package.Manifest.Id.StartsWith("builtin.", StringComparison.Ordinal))
            throw new InvalidDataException("Installierbare Pakete dürfen den reservierten builtin-Namensraum nicht verwenden.");
        var desktopEntrypoint = package.Manifest.Entrypoints
            .SingleOrDefault(static item => item.Kind == ExtensionEntrypointKind.Desktop);
        var gatewayEntrypoint = package.Manifest.Entrypoints
            .SingleOrDefault(static item => item.Kind == ExtensionEntrypointKind.Gateway);
        var contentDirectory = Path.Combine(Path.GetDirectoryName(package.PackagePath)
            ?? throw new InvalidDataException("Aktiver Extension-Paketpfad besitzt kein Verzeichnis."), "content");
        var registration = new ActiveExtension(
            package, package.Manifest, contentDirectory, desktopEntrypoint, gatewayEntrypoint);
        actionCatalog.Register(package.Manifest);
        foreach (var action in package.Manifest.Actions)
            if (!_actions.TryAdd(action.ActionId, registration))
                throw new InvalidDataException($"Extension-Action '{action.ActionId}' ist bereits aktiv.");
    }

    private static Version ParseVersion(string semanticVersion)
    {
        var core = semanticVersion.Split(['-', '+'], 2)[0];
        return Version.TryParse(core, out var version) ? version : new Version(0, 0, 0);
    }

    private static bool RequiresWorkspace(IEnumerable<ExtensionPermissionKind> permissions) =>
        permissions.Any(static permission => permission is ExtensionPermissionKind.FileRead
            or ExtensionPermissionKind.FileWrite
            or ExtensionPermissionKind.WorkspaceRead
            or ExtensionPermissionKind.WorkspaceWrite);

    private static bool IsExistingDirectory(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Directory.Exists(Path.GetFullPath(path));

    private static ExtensionEntrypointDescriptor? SelectEntrypoint(
        ActiveExtension extension,
        ExtensionActionDescriptor action) =>
        action.ActionKind == ExtensionActionKind.SelectableTool
            ? extension.GatewayEntrypoint ?? extension.DesktopEntrypoint
            : extension.DesktopEntrypoint;

    private static string? ResolveHostExecutable() =>
        ResolveHostExecutable(Environment.ProcessPath, AppContext.BaseDirectory);

    internal static string? ResolveHostExecutable(
        string? processPath,
        string baseDirectory,
        Func<string, bool>? fileExists = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        fileExists ??= File.Exists;
        var directories = new List<string>();
        if (!string.IsNullOrWhiteSpace(processPath)
            && Path.GetDirectoryName(processPath) is { Length: > 0 } executableDirectory)
            directories.Add(executableDirectory);
        // IncludeAllContentForSelfExtract redirects AppContext.BaseDirectory into
        // the bundle cache. The separately published host stays beside Missum.exe.
        directories.Add(baseDirectory);
        foreach (var directory in directories
            .Select(static value => Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var path in new[]
            {
                Path.Combine(directory, "ExtensionHost", "ExtensionHost.exe"),
                Path.Combine(directory, "ExtensionHost", "ExtensionHost.dll"),
                Path.Combine(directory, "ExtensionHost.exe"),
                Path.Combine(directory, "ExtensionHost.dll"),
            })
                if (fileExists(path)) return path;
        }
        return null;
    }

    private sealed record ActiveExtension(
        AextPackageInspection Package,
        ExtensionManifest Manifest,
        string ContentDirectory,
        ExtensionEntrypointDescriptor? DesktopEntrypoint,
        ExtensionEntrypointDescriptor? GatewayEntrypoint);
}
