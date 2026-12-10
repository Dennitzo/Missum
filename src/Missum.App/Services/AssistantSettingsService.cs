using System.Collections.Concurrent;
using System.Text.Json;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>Shared preference and backup operations for the native desktop.</summary>
public sealed class AssistantSettingsService : IDisposable
{
    private const int MaximumBackupBytes = 64 * 1024 * 1024;
    private readonly SettingsCoordinator _settings;
    private readonly MissumAiConnectionService _connection;
    private readonly IBackupService _backups;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, AssistantSettingsResource> _resources = new();
    private readonly ConcurrentDictionary<Guid, AssistantPreparedBackupRestore> _preparedRestores = new();

    public AssistantSettingsService(SettingsCoordinator settings, MissumAiConnectionService connection, IBackupService backups)
    {
        _settings = settings;
        _connection = connection;
        _backups = backups;
        settings.Changed += OnSettingsChanged;
    }

    public event EventHandler? Changed;

    /// <summary>Evaluated on the PC by the app host. Defaults to dark without a native window.</summary>
    public Func<string>? ResolvedThemeProvider { get; set; }

    /// <summary>Immutable colors captured on the native UI thread; safe to read from background requests.</summary>
    public Func<AssistantResolvedAppearance?>? ResolvedAppearanceProvider { get; set; }

    /// <summary>The host checks active work, calls CompleteRestoreAsync, and schedules app restart.</summary>
    public Func<AssistantPreparedBackupRestore, CancellationToken, Task<bool>>? RestoreHandler { get; set; }

    public static bool CanHandle(string type) => type is
        "settings.get" or "settings.update" or "settings.connectionTest"
        or "backup.create" or "backup.restore" or "backup.restoreCommit" or "backup.restoreCancel";

    public async Task<object> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await BuildSnapshotAsync(cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private Task<object> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        var current = _settings.Current;
        var appearance = ResolvedAppearanceProvider?.Invoke();
        return Task.FromResult<object>(new
        {
            revision = current.PreferencesRevision,
            values = new
            {
                missumAiServerUrl = current.MissumAiServerUrl,
                isAutomaticSpeechEnabled = current.IsAutomaticSpeechEnabled,
                isReasoningVisible = current.IsReasoningVisible,
                liveCaptionLanguage = current.LiveCaptionLanguage,
                theme = EnumText(current.Theme),
                language = current.Language,
                accentColor = current.AccentColor,
                backgroundColor = current.BackgroundColor,
                isLiquidGlassEnabled = current.IsLiquidGlassEnabled,
                isMemoryEnabled = current.IsMemoryEnabled,
                requireLeanCounterChecks = current.RequireLeanCounterChecks,
                allowLeanStyleWarnings = current.AllowLeanStyleWarnings,
            },
            resolvedAppearance = appearance,
            resolvedTheme = appearance?.Theme ?? (current.Theme == AppTheme.System
                ? ResolvedThemeProvider?.Invoke() ?? "dark"
                : EnumText(current.Theme)),
        });
    }

    public async Task HandleAsync(WebBridgeEnvelope envelope, Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(emit);
        try
        {
            switch (envelope.Type)
            {
                case "settings.get":
                    await emit("settings.snapshot", await GetSnapshotAsync(cancellationToken).ConfigureAwait(false), envelope.RequestId).ConfigureAwait(false);
                    break;
                case "settings.update":
                {
                    RequireObject(envelope.Payload);
                    if (envelope.Payload.TryGetProperty("triggers", out _)
                        || envelope.Payload.TryGetProperty("deletedTriggers", out _))
                        throw new ArgumentException("Prompt-Trigger werden nicht mehr unterstützt.");
                    var revision = RequiredRevision(envelope.Payload, "expectedRevision");
                    var patch = envelope.Payload.TryGetProperty("values", out var values)
                        ? ParsePatch(values) : new AssistantSettingsPatch();
                    await UpdatePreferencesAsync(patch, revision, cancellationToken).ConfigureAwait(false);
                    await emit("settings.changed", await GetSnapshotAsync(cancellationToken).ConfigureAwait(false), envelope.RequestId).ConfigureAwait(false);
                    break;
                }
                case "settings.connectionTest":
                {
                    var address = RequiredString(envelope.Payload, "missumAiServerUrl");
                    var result = await TestConnectionAsync(address, cancellationToken).ConfigureAwait(false);
                    await emit("settings.connectionResult", new
                    {
                        missumAiServerUrl = NormalizeGatewayAddress(address),
                        isReachable = result.IsReachable, isReady = result.IsReady,
                        message = result.Message, capabilities = result.Capabilities, health = result.Health,
                    }, envelope.RequestId).ConfigureAwait(false);
                    break;
                }
                case "backup.create":
                {
                    var result = await CreateBackupResourceAsync(cancellationToken).ConfigureAwait(false);
                    await emit("backup.ready", result, envelope.RequestId).ConfigureAwait(false);
                    break;
                }
                case "backup.restore":
                {
                    var prepared = await PrepareRestoreAsync(RequiredString(envelope.Payload, "fileName"),
                        RequiredString(envelope.Payload, "base64"), cancellationToken).ConfigureAwait(false);
                    await emit("backup.restoreReady", new { restoreId = prepared.Id, fileName = prepared.FileName,
                        message = "Backup geprüft. Beim Wiederherstellen wird der aktuelle Zustand zuerst gesichert und Missum anschließend neu gestartet." },
                        envelope.RequestId).ConfigureAwait(false);
                    break;
                }
                case "backup.restoreCommit":
                {
                    var id = RequiredGuid(envelope.Payload, "restoreId");
                    if (!_preparedRestores.TryGetValue(id, out var prepared) || prepared.ExpiresAt <= DateTimeOffset.UtcNow)
                        throw new InvalidOperationException("Das vorbereitete Backup ist abgelaufen. Bitte erneut hochladen.");
                    if (RestoreHandler is null || !await RestoreHandler(prepared, cancellationToken).ConfigureAwait(false))
                    {
                        await emit("backup.restoreDeferred", new { restoreId = id,
                            message = "Während aktiver Aufträge kann kein Backup wiederhergestellt werden. Bitte nach Abschluss erneut bestätigen." },
                            envelope.RequestId).ConfigureAwait(false);
                        break;
                    }
                    await emit("backup.restored", new { restoreId = id, restartRequired = true }, envelope.RequestId).ConfigureAwait(false);
                    break;
                }
                case "backup.restoreCancel":
                    CancelRestore(RequiredGuid(envelope.Payload, "restoreId"));
                    await emit("backup.cancelled", new { }, envelope.RequestId).ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidOperationException("Unbekannter Einstellungsbefehl.");
            }
        }
        catch (Exception exception) when (exception is AssistantSettingsConflictException or RevisionConflictException)
        {
            await emit("settings.conflict", new { message = exception.Message,
                snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false) }, envelope.RequestId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException
            or FormatException or IOException or JsonException or UnauthorizedAccessException)
        {
            await emit("settings.error", new { operation = envelope.Type, message = exception.Message }, envelope.RequestId).ConfigureAwait(false);
        }
    }

    public async Task UpdatePreferencesAsync(AssistantSettingsPatch patch, long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_settings.Current.PreferencesRevision != expectedRevision)
                throw new AssistantSettingsConflictException(_settings.Current.PreferencesRevision);
            var normalized = NormalizePatch(patch);
            await _settings.UpdatePreferencesAsync(current => ApplyPatch(current, normalized), expectedRevision, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<MissumAiConnectionStatus> TestConnectionAsync(string address, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeGatewayAddress(address);
        try
        {
            // Probe the editor input, without saving it or starting/changing the configured runtime.
            using var client = await _connection.CreateClientAsync(new Uri(normalized + "/"),
                ensureProfileNativeRuntime: false, cancellationToken).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var live = await client.GetLiveHealthAsync(timeout.Token).ConfigureAwait(false);
            if (live.ProtocolVersion != _settings.Current.MissumAiProtocolVersion)
                return new(true, false, NativeText.Format("Protokollabweichung: Gateway {0}, Missum {1}.",
                    "Protocol mismatch: gateway {0}, Missum {1}.", live.ProtocolVersion, _settings.Current.MissumAiProtocolVersion), Health: live);
            var capabilities = await client.GetCapabilitiesAsync(timeout.Token).ConfigureAwait(false);
            var health = await client.GetReadyHealthAsync(timeout.Token).ConfigureAwait(false);
            var ready = health.Status is "ready" or "modelLoading" or "modelNotLoaded";
            return new(true, ready, ready
                ? NativeText.Format("Verbunden · {0} Servertools", "Connected · {0} server tools", capabilities.ServerTools.Count)
                : NativeText.Format("Verbunden · Eingeschränkt · {0}", "Connected · Limited availability · {0}", health.Reason),
                capabilities, health);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new(false, false, exception is OperationCanceledException
                ? NativeText.Get("Die Verbindung zum Docker-Gateway hat das Zeitlimit überschritten.")
                : NativeText.Format("Der Missum Docker-Gatewaystack ist nicht erreichbar: {0}",
                    "Cannot reach the Missum Docker gateway stack: {0}", exception.Message));
        }
    }

    public Task<BackupResult> CreateBackupAsync(string destinationPath, CancellationToken cancellationToken = default) =>
        _backups.CreateAsync(destinationPath, cancellationToken);

    public async Task RestoreBackupAsync(string backupPath, CancellationToken cancellationToken = default)
    {
        await _backups.ValidateAsync(backupPath, cancellationToken).ConfigureAwait(false);
        await _backups.RestoreAsync(backupPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> CreateBackupResourceAsync(CancellationToken cancellationToken)
    {
        RemoveExpiredResources();
        var id = Guid.NewGuid();
        var fileName = $"Missum-Backup-{DateTimeOffset.Now:yyyy-MM-dd-HHmmss}.missumbackup";
        var path = ResourcePath(id);
        var result = await _backups.CreateAsync(path, cancellationToken).ConfigureAwait(false);
        _resources[id] = new(path, "application/octet-stream", fileName, DateTimeOffset.UtcNow.AddHours(1));
        return new { id, path, fileName, sha256 = result.Sha256,
            createdAt = result.CreatedAt, bytes = new FileInfo(path).Length };
    }

    public bool TryGetResource(Guid id, out AssistantSettingsResource? resource)
    {
        if (_resources.TryGetValue(id, out resource) && resource.ExpiresAt > DateTimeOffset.UtcNow && File.Exists(resource.Path)) return true;
        resource = null;
        return false;
    }

    private async Task<AssistantPreparedBackupRestore> PrepareRestoreAsync(string fileName, string base64, CancellationToken cancellationToken)
    {
        if (!fileName.EndsWith(".missumbackup", StringComparison.OrdinalIgnoreCase)
            || base64.Length > ((long)MaximumBackupBytes + 2) / 3 * 4)
            throw new InvalidDataException("Bitte ein Missum-Backup bis 64 MiB hochladen.");
        var bytes = Convert.FromBase64String(base64);
        if (bytes.Length == 0 || bytes.Length > MaximumBackupBytes)
            throw new InvalidDataException("Bitte ein Missum-Backup bis 64 MiB hochladen.");
        RemoveExpiredResources();
        var id = Guid.NewGuid();
        var path = ResourcePath(id);
        try
        {
            await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            await _backups.ValidateAsync(path, cancellationToken).ConfigureAwait(false);
            var prepared = new AssistantPreparedBackupRestore(id, path, Path.GetFileName(fileName), DateTimeOffset.UtcNow.AddMinutes(30));
            _preparedRestores[id] = prepared;
            return prepared;
        }
        catch { DeleteFile(path); throw; }
    }

    public async Task CompleteRestoreAsync(Guid restoreId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_preparedRestores.TryGetValue(restoreId, out var prepared) || prepared.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Das vorbereitete Backup ist abgelaufen.");
            // ZipBackupService validates, creates a safety backup, and rolls back failed installation.
            await RestoreBackupAsync(prepared.Path, cancellationToken).ConfigureAwait(false);
            CancelRestore(restoreId);
        }
        finally { _gate.Release(); }
    }

    private void CancelRestore(Guid id)
    {
        if (_preparedRestores.TryRemove(id, out var prepared)) DeleteFile(prepared.Path);
    }

    private string ResourcePath(Guid id)
    {
        var directory = Path.Combine(_settings.DataDirectory, "BackupTransfers");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{id:N}.missumbackup");
    }

    private void RemoveExpiredResources()
    {
        foreach (var item in _resources.Where(item => item.Value.ExpiresAt <= DateTimeOffset.UtcNow).ToArray())
            if (_resources.TryRemove(item.Key, out var resource)) DeleteFile(resource.Path);
        foreach (var item in _preparedRestores.Where(item => item.Value.ExpiresAt <= DateTimeOffset.UtcNow).ToArray()) CancelRestore(item.Key);
    }

    private static void DeleteFile(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs args)
    {
        if (args.PreferencesChanged) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _settings.Changed -= OnSettingsChanged;
        foreach (var resource in _resources.Values) DeleteFile(resource.Path);
        foreach (var prepared in _preparedRestores.Values) DeleteFile(prepared.Path);
        _resources.Clear();
        _preparedRestores.Clear();
        _gate.Dispose();
    }

    private static AssistantSettingsPatch NormalizePatch(AssistantSettingsPatch patch)
    {
        if (patch.Theme is { } theme && !Enum.IsDefined(theme)) throw new ArgumentException("Ungültiges Theme.", nameof(patch));
        if (patch.LiveCaptionLanguage is { } caption && caption.Trim() is not ("auto" or "de" or "en"))
            throw new ArgumentException("Die Untertitelsprache muss auto, de oder en sein.", nameof(patch));
        if (patch.Language is { } language && language.Trim() is not ("de-DE" or "en-US"))
            throw new ArgumentException("Die Sprache muss de-DE oder en-US sein.", nameof(patch));
        return patch with
        {
            MissumAiServerUrl = patch.MissumAiServerUrl is { } address ? NormalizeGatewayAddress(address) : null,
            LiveCaptionLanguage = patch.LiveCaptionLanguage?.Trim(),
            Language = patch.Language?.Trim(),
            AccentColor = patch.AccentColor is { } accent ? NormalizeColor(accent) : null,
            BackgroundColor = patch.BackgroundColor is { } background ? NormalizeColor(background) : null,
        };
    }

    private static AppSettings ApplyPatch(AppSettings current, AssistantSettingsPatch patch) => current with
    {
        MissumAiServerUrl = patch.MissumAiServerUrl ?? current.MissumAiServerUrl,
        LocalAiModelDirectory = patch.NativeModelRoot ?? current.LocalAiModelDirectory,
        IsAutomaticSpeechEnabled = patch.IsAutomaticSpeechEnabled ?? current.IsAutomaticSpeechEnabled,
        IsReasoningVisible = patch.IsReasoningVisible ?? current.IsReasoningVisible,
        LiveCaptionLanguage = patch.LiveCaptionLanguage ?? current.LiveCaptionLanguage,
        Theme = patch.Theme ?? current.Theme,
        Language = patch.Language ?? current.Language,
        AccentColor = patch.AccentColor ?? current.AccentColor,
        BackgroundColor = patch.BackgroundColor ?? current.BackgroundColor,
        IsLiquidGlassEnabled = patch.IsLiquidGlassEnabled ?? current.IsLiquidGlassEnabled,
        IsMemoryEnabled = patch.IsMemoryEnabled ?? current.IsMemoryEnabled,
        RequireLeanCounterChecks = patch.RequireLeanCounterChecks ?? current.RequireLeanCounterChecks,
        AllowLeanStyleWarnings = patch.AllowLeanStyleWarnings ?? current.AllowLeanStyleWarnings,
    };

    private static string NormalizeColor(string value)
    {
        var normalized = value.Trim();
        if (normalized.Length != 7 || normalized[0] != '#' || !normalized.Skip(1).All(char.IsAsciiHexDigit))
            throw new ArgumentException("Farben müssen als #RRGGBB angegeben werden.", nameof(value));
        return normalized.ToUpperInvariant();
    }

    private static string NormalizeGatewayAddress(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.Query))
            throw new ArgumentException("Missum benötigt eine gültige HTTP- oder HTTPS-Adresse zum Docker-Gateway.", nameof(value));
        return uri.AbsoluteUri.TrimEnd('/');
    }

    private static AssistantSettingsPatch ParsePatch(JsonElement values)
    {
        RequireObject(values);
        var patch = new AssistantSettingsPatch();
        foreach (var field in values.EnumerateObject())
            patch = field.Name switch
            {
                "missumAiServerUrl" => patch with { MissumAiServerUrl = StringValue(field.Value, field.Name) },
                "isAutomaticSpeechEnabled" => patch with { IsAutomaticSpeechEnabled = BooleanValue(field.Value, field.Name) },
                "isReasoningVisible" => patch with { IsReasoningVisible = BooleanValue(field.Value, field.Name) },
                "liveCaptionLanguage" => patch with { LiveCaptionLanguage = StringValue(field.Value, field.Name) },
                "theme" => patch with { Theme = Enum.TryParse<AppTheme>(StringValue(field.Value, field.Name), true, out var theme) && Enum.IsDefined(theme)
                    ? theme : throw new ArgumentException("Ungültiges Theme.") },
                "language" => patch with { Language = StringValue(field.Value, field.Name) },
                "accentColor" => patch with { AccentColor = StringValue(field.Value, field.Name) },
                "backgroundColor" => patch with { BackgroundColor = StringValue(field.Value, field.Name) },
                "isLiquidGlassEnabled" => patch with { IsLiquidGlassEnabled = BooleanValue(field.Value, field.Name) },
                "isMemoryEnabled" => patch with { IsMemoryEnabled = BooleanValue(field.Value, field.Name) },
                "requireLeanCounterChecks" => patch with { RequireLeanCounterChecks = BooleanValue(field.Value, field.Name) },
                "allowLeanStyleWarnings" => patch with { AllowLeanStyleWarnings = BooleanValue(field.Value, field.Name) },
                // Former switch for the ChatGPT chat search only; "isMemoryEnabled" governs the whole memory.
                // Older clients may still send it.
                "isCrossSessionMemoryEnabled" => IgnoredBoolean(patch, field.Value, field.Name),
                _ => throw new ArgumentException($"Nicht bearbeitbare Einstellung: {field.Name}"),
            };
        return patch;
    }

    /// <summary>Validates a retired boolean field and leaves the patch unchanged.</summary>
    private static AssistantSettingsPatch IgnoredBoolean(AssistantSettingsPatch patch, JsonElement value, string name)
    {
        _ = BooleanValue(value, name);
        return patch;
    }

    private static string EnumText<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
    private static void RequireObject(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) throw new ArgumentException("Ein Objekt wird erwartet.");
    }
    private static string StringValue(JsonElement value, string field) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw new ArgumentException($"{field} muss eine Zeichenfolge sein.");
    private static bool BooleanValue(JsonElement value, string field) => value.ValueKind is JsonValueKind.True or JsonValueKind.False
        ? value.GetBoolean() : throw new ArgumentException($"{field} muss ein Wahrheitswert sein.");
    private static string RequiredString(JsonElement payload, string field)
    {
        RequireObject(payload);
        return payload.TryGetProperty(field, out var value) ? StringValue(value, field)
            : throw new ArgumentException($"{field} fehlt.");
    }
    private static long RequiredRevision(JsonElement payload, string field)
    {
        RequireObject(payload);
        return payload.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var revision) && revision >= 0 ? revision
            : throw new ArgumentException($"{field} muss eine nichtnegative Revision sein.");
    }
    private static Guid RequiredGuid(JsonElement payload, string field) =>
        Guid.TryParse(RequiredString(payload, field), out var id) && id != Guid.Empty ? id
            : throw new ArgumentException($"{field} muss eine gültige ID sein.");
}

public sealed record AssistantSettingsPatch
{
    internal string? NativeModelRoot { get; init; }
    public string? MissumAiServerUrl { get; init; }
    public bool? IsAutomaticSpeechEnabled { get; init; }
    public bool? IsReasoningVisible { get; init; }
    public string? LiveCaptionLanguage { get; init; }
    public AppTheme? Theme { get; init; }
    public string? Language { get; init; }
    public string? AccentColor { get; init; }
    public string? BackgroundColor { get; init; }
    public bool? IsLiquidGlassEnabled { get; init; }
    public bool? IsMemoryEnabled { get; init; }
    public bool? RequireLeanCounterChecks { get; init; }
    public bool? AllowLeanStyleWarnings { get; init; }
}

public sealed record AssistantSettingsResource(string Path, string ContentType, string FileName, DateTimeOffset ExpiresAt);
public sealed record AssistantPreparedBackupRestore(Guid Id, string Path, string FileName, DateTimeOffset ExpiresAt);
public sealed record AssistantResolvedAppearance(string Theme, bool HighContrast, IReadOnlyDictionary<string, string> Colors);
