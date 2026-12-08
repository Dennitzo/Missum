using System.Diagnostics;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;

namespace Missum.App.Services.Extensions;

/// <summary>Wo der Epic Games Launcher gefunden wurde, über welche Quelle und ob er läuft.</summary>
internal sealed record UnrealLauncherLocation(string Executable, bool Running, string Source, int? ProcessId);

/// <summary>Ein möglicher Launcherpfad samt Quelle; ein gesetzter <see cref="ProcessId"/> steht für einen laufenden Prozess.</summary>
internal sealed record UnrealLauncherCandidate(string Executable, string Source, int? ProcessId = null);

/// <summary>
/// Findet den Epic Games Launcher ohne festen Installationspfad. Alle Quellen liefern Kandidaten: laufende
/// Prozesse, der Protokoll-Handler <c>com.epicgames.launcher</c>, die Uninstall-Zweige von HKCU und HKLM,
/// App Paths, die Launcher-Manifeste und die aus Systemordnern abgeleiteten Installationsorte (auch die
/// benutzerbezogene Installation unter LocalAppData). Registrierte Pfade ohne Datei fallen weg; danach
/// gewinnt ein laufender Prozess, sonst die neueste Datei.
/// </summary>
internal static class UnrealLauncherLocator
{
    private const string ExecutableName = "EpicGamesLauncher.exe";
    private const string ProcessName = "EpicGamesLauncher";
    private const string ProtocolCommand = @"Software\Classes\com.epicgames.launcher\shell\open\command";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string AppPathsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + ExecutableName;

    private static readonly (RegistryHive Hive, string Name)[] Hives =
    [
        (RegistryHive.CurrentUser, "HKCU"),
        (RegistryHive.LocalMachine, "HKLM"),
    ];

    private static readonly RegistryView[] Views = [RegistryView.Registry64, RegistryView.Registry32];

    internal static UnrealLauncherLocation? Locate() => Select(Candidates());

    /// <summary>
    /// Alle Kandidaten in der Reihenfolge ihrer Vertrauenswürdigkeit. Die Reihenfolge entscheidet nur bei
    /// gleich alten Dateien und bestimmt, welche Quelle für eine mehrfach gefundene Datei gemeldet wird.
    /// </summary>
    internal static IEnumerable<UnrealLauncherCandidate> Candidates() =>
        FromRunningProcesses()
            .Concat(FromProtocolHandler())
            .Concat(FromUninstallRegistry())
            .Concat(FromAppPaths())
            .Concat(FromLauncherManifests())
            .Concat(FromKnownLocations(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)));

    /// <summary>
    /// Wählt den aktuellen Launcher: Pfade ohne Datei fallen weg, ein laufender Prozess hat Vorrang, sonst
    /// gewinnt die jüngste Datei (spätester Zeitpunkt aus Anlage und letzter Änderung). Die Dateiversion
    /// entscheidet erst danach, weil der benutzerbezogene Launcher seine Versionszählung neu begonnen hat
    /// (0.x) und eine liegengebliebene Portal-Installation sonst als „neuer“ gelten würde.
    /// </summary>
    internal static UnrealLauncherLocation? Select(IEnumerable<UnrealLauncherCandidate> candidates)
    {
        var found = new List<(UnrealLauncherCandidate Candidate, int Order)>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = 0;
        foreach (var candidate in candidates)
        {
            order++;
            var path = ExistingFile(candidate.Executable);
            if (path is null) continue;
            if (index.TryGetValue(path, out var known))
            {
                // Dieselbe Datei aus einer weiteren Quelle: ein laufender Prozess ersetzt den Registereintrag,
                // sonst bleibt die vertrauenswürdigere, zuerst genannte Quelle stehen.
                if (found[known].Candidate.ProcessId is null && candidate.ProcessId is not null)
                    found[known] = (candidate with { Executable = path }, found[known].Order);
                continue;
            }
            index[path] = found.Count;
            found.Add((candidate with { Executable = path }, order));
        }

        var best = found
            .OrderByDescending(item => item.Candidate.ProcessId is not null)
            .ThenByDescending(item => Freshness(item.Candidate.Executable))
            .ThenByDescending(item => FileVersion(item.Candidate.Executable))
            .ThenBy(item => item.Order)
            .Select(item => item.Candidate)
            .FirstOrDefault();
        return best is null
            ? null
            : new UnrealLauncherLocation(best.Executable, best.ProcessId is not null, best.Source, best.ProcessId);
    }

    /// <summary>Öffnet den Launcher bei Bedarf und meldet den danach beobachteten Zustand.</summary>
    internal static async Task<UnrealLauncherLocation?> StartOrReportAsync(CancellationToken cancellationToken)
    {
        var located = Locate();
        if (located is null) return null;
        if (located.Running) return located;
        try
        {
            var start = new ProcessStartInfo(located.Executable)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(located.Executable)!,
                WindowStyle = ProcessWindowStyle.Normal,
            };
            using var process = Process.Start(start);
            var identifier = process?.Id;
            process?.Dispose();
            // Das Fenster erscheint erst nach einem Moment; gemeldet wird die jüngste Beobachtung.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                if (Select(FromRunningProcesses()) is { } running) return running;
            }
            return new UnrealLauncherLocation(located.Executable, true, "gestartet", identifier);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or SecurityException)
        {
            return new UnrealLauncherLocation(located.Executable, false, located.Source + " (Start fehlgeschlagen: " + exception.Message + ")", null);
        }
    }

    private static List<UnrealLauncherCandidate> FromRunningProcesses()
    {
        var candidates = new List<UnrealLauncherCandidate>();
        foreach (var process in Process.GetProcessesByName(ProcessName))
        {
            using (process)
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path))
                        candidates.Add(new UnrealLauncherCandidate(path, "laufender Prozess", process.Id));
                }
                catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Die Modulliste eines fremden oder erhöhten Prozesses ist oft gesperrt.
                }
            }
        }
        return candidates;
    }

    /// <summary>
    /// Der Handler für <c>com.epicgames.launcher://</c> zeigt immer auf den Launcher, den der Installer
    /// zuletzt eingerichtet hat; HKCU vor HKLM, weil die benutzerbezogene Installation dort landet.
    /// </summary>
    private static List<UnrealLauncherCandidate> FromProtocolHandler()
    {
        var candidates = new List<UnrealLauncherCandidate>();
        foreach (var (hive, name) in Hives)
            foreach (var view in Views)
                if (ReadDefault(hive, view, ProtocolCommand) is { } command
                    && CandidateFromCommand(command, $"Protokoll-Handler ({name})") is { } candidate)
                    candidates.Add(candidate);
        return candidates;
    }

    private static List<UnrealLauncherCandidate> FromUninstallRegistry()
    {
        var candidates = new List<UnrealLauncherCandidate>();
        foreach (var (hive, name) in Hives)
        {
            foreach (var view in Views)
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = root.OpenSubKey(UninstallKey);
                    if (uninstall is null) continue;
                    foreach (var entryName in uninstall.GetSubKeyNames())
                    {
                        using var entry = uninstall.OpenSubKey(entryName);
                        if (entry?.GetValue("DisplayName") is not string displayName) continue;
                        if (!displayName.Contains("Epic Games Launcher", StringComparison.OrdinalIgnoreCase)) continue;
                        var source = $"Uninstall-Registry ({name})";
                        // DisplayIcon nennt die Programmdatei direkt; InstallLocation nur den Ordner.
                        if (entry.GetValue("DisplayIcon") is string icon && CandidateFromCommand(icon, source) is { } direct)
                            candidates.Add(direct);
                        if (entry.GetValue("InstallLocation") is string location && !string.IsNullOrWhiteSpace(location)
                            && ResolveUnder(Environment.ExpandEnvironmentVariables(location)) is { } executable)
                            candidates.Add(new UnrealLauncherCandidate(executable, source));
                    }
                }
                catch (Exception exception) when (exception is IOException or SecurityException or UnauthorizedAccessException)
                {
                    // Ein Zweig ohne Leserecht ist schlicht keine Quelle.
                }
            }
        }
        return candidates;
    }

    private static List<UnrealLauncherCandidate> FromAppPaths()
    {
        var candidates = new List<UnrealLauncherCandidate>();
        foreach (var (hive, name) in Hives)
            foreach (var view in Views)
                if (ReadDefault(hive, view, AppPathsKey) is { } command
                    && CandidateFromCommand(command, $"App Paths ({name})") is { } candidate)
                    candidates.Add(candidate);
        return candidates;
    }

    private static List<UnrealLauncherCandidate> FromLauncherManifests()
    {
        var candidates = new List<UnrealLauncherCandidate>();
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(directory)) return candidates;
        try
        {
            foreach (var manifest in Directory.EnumerateFiles(directory, "*.manifest"))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                    if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                    if (!document.RootElement.TryGetProperty("InstallationDirectory", out var installation)) continue;
                    var root = installation.ValueKind == JsonValueKind.String ? installation.GetString() : null;
                    if (string.IsNullOrWhiteSpace(root)) continue;
                    if (ResolveUnder(root) is { } executable)
                        candidates.Add(new UnrealLauncherCandidate(executable, "Launcher-Manifest"));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    // Ein unlesbares Manifest beendet die Suche nicht.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Der Ordner ist während der Suche verschwunden oder gesperrt.
        }
        return candidates;
    }

    /// <summary>
    /// Übliche Installationsorte, ausschließlich aus Systemordnern abgeleitet: die benutzerbezogene
    /// Installation unter LocalAppData sowie die früheren Installationen unter den Programmordnern.
    /// </summary>
    internal static IEnumerable<UnrealLauncherCandidate> FromKnownLocations(string? localAppData, string? programFiles,
        string? programFilesX86, string? commonAppData)
    {
        var candidates = new List<UnrealLauncherCandidate>();
        foreach (var (folder, relative, source) in new[]
        {
            (localAppData, "Epic Games", "LocalAppData"),
            (localAppData, Path.Combine("Programs", "Epic Games"), "LocalAppData"),
            (programFiles, "Epic Games", "ProgramFiles"),
            (programFilesX86, "Epic Games", "ProgramFilesX86"),
            (commonAppData, "Epic", "ProgramData"),
        })
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (ResolveUnder(Path.Combine(folder, relative)) is { } executable)
                candidates.Add(new UnrealLauncherCandidate(executable, source));
        }
        return candidates;
    }

    /// <summary>
    /// Macht aus einem Registerwert (Befehlszeile des Protokoll-Handlers, DisplayIcon mit Symbolindex, App
    /// Paths) einen Kandidaten. Zeigt der Wert auf eine andere Datei, wird ihr Ordner nach dem Launcher durchsucht.
    /// </summary>
    internal static UnrealLauncherCandidate? CandidateFromCommand(string? command, string source)
    {
        var executable = ExecutableFromCommand(command);
        if (executable is null) return null;
        if (string.Equals(Path.GetFileName(executable), ExecutableName, StringComparison.OrdinalIgnoreCase))
            return new UnrealLauncherCandidate(executable, source);
        try
        {
            return Path.GetDirectoryName(executable) is { Length: > 0 } directory && ResolveUnder(directory) is { } resolved
                ? new UnrealLauncherCandidate(resolved, source)
                : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Liest den Programmpfad aus einer Befehlszeile: in Anführungszeichen, bis „.exe“ oder bis zum ersten Trenner.</summary>
    internal static string? ExecutableFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var text = Environment.ExpandEnvironmentVariables(command).Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end].Trim() : null;
        }
        var extension = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (extension > 0) return text[..(extension + 4)];
        var separator = text.IndexOfAny([' ', ',']);
        return separator > 0 ? text[..separator] : text;
    }

    /// <summary>
    /// Sucht die Launcherdatei unter einer Installationswurzel. Die frühere Portal-Build ist der Einstieg,
    /// den Nutzer tatsächlich starten, und geht der mitgelieferten Engine-Kopie vor; die benutzerbezogene
    /// Installation legt die Datei direkt in den Ordner „Launcher“.
    /// </summary>
    internal static string? ResolveUnder(string root)
    {
        foreach (var candidate in new[]
        {
            Path.Combine(root, "Launcher", "Portal", "Binaries", "Win64", ExecutableName),
            Path.Combine(root, "Portal", "Binaries", "Win64", ExecutableName),
            Path.Combine(root, "Launcher", "Portal", "Binaries", "Win32", ExecutableName),
            Path.Combine(root, "Portal", "Binaries", "Win32", ExecutableName),
            Path.Combine(root, "Launcher", ExecutableName),
            Path.Combine(root, ExecutableName),
            Path.Combine(root, "Launcher", "Engine", "Binaries", "Win64", ExecutableName),
        })
        {
            if (ExistingFile(candidate) is { } existing) return existing;
        }
        return null;
    }

    private static string? ReadDefault(RegistryHive hive, RegistryView view, string path)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(path);
            return key?.GetValue(null) as string;
        }
        catch (Exception exception) when (exception is IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ExistingFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            return File.Exists(full) ? full : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            // Ein unbrauchbarer Pfad ist kein Treffer.
            return null;
        }
    }

    private static DateTime Freshness(string path)
    {
        try
        {
            // Installer übernehmen oft den Zeitstempel des Pakets; die Anlagezeit zeigt dann, wann die Datei kam.
            var created = File.GetCreationTimeUtc(path);
            var written = File.GetLastWriteTimeUtc(path);
            return created > written ? created : written;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    private static Version FileVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new Version(0, 0);
        }
    }
}
