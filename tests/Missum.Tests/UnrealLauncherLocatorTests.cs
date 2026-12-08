using Missum.App.Services.Extensions;

namespace Missum.Tests;

/// <summary>
/// Auswahl des Epic Games Launchers mit Attrappen in einem temporären Ordner, unabhängig davon, was auf dem
/// Rechner installiert ist: veraltete Registereinträge fallen weg, ein laufender Prozess hat Vorrang, sonst
/// gewinnt die jüngste Datei, und die benutzerbezogene Installation unter LocalAppData wird gefunden.
/// </summary>
public sealed class UnrealLauncherLocatorTests : IDisposable
{
    private const string Launcher = "EpicGamesLauncher.exe";
    private static readonly DateTime Old = new(2024, 3, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Recent = new(2026, 12, 5, 2, 53, 0, DateTimeKind.Utc);

    private readonly string root = Path.Combine(Path.GetTempPath(), "missum-unreal-launcher-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Ein zurückbleibender Testordner unter Temp stört keinen weiteren Lauf.
        }
    }

    [Fact]
    public void PerUserInstallUnderLocalAppDataWinsOverAnOlderProgramFilesInstall()
    {
        // Nachbildung des Launcher-Updates: die alte Portal-Installation liegt noch unter den Programmordnern,
        // der aktuelle Launcher benutzerbezogen unter LocalAppData.
        var legacy = Fake(Old, "ProgramFilesX86", "Epic Games", "Launcher", "Portal", "Binaries", "Win64", Launcher);
        var current = Fake(Recent, "LocalAppData", "Epic Games", "Launcher", Launcher);

        var candidates = UnrealLauncherLocator.FromKnownLocations(Folder("LocalAppData"), Folder("ProgramFiles"),
            Folder("ProgramFilesX86"), Folder("ProgramData")).ToArray();
        Assert.Contains(candidates, candidate => Same(candidate.Executable, legacy) && candidate.Source == "ProgramFilesX86");
        Assert.Contains(candidates, candidate => Same(candidate.Executable, current) && candidate.Source == "LocalAppData");

        foreach (var order in new[] { candidates, Enumerable.Reverse(candidates).ToArray() })
        {
            var location = UnrealLauncherLocator.Select(order);
            Assert.NotNull(location);
            Assert.True(Same(location.Executable, current), $"Gewählt wurde {location.Executable}.");
            Assert.Equal("LocalAppData", location.Source);
            Assert.False(location.Running);
            Assert.Null(location.ProcessId);
        }
    }

    [Fact]
    public void RegisteredPathWithoutFileIsSkipped()
    {
        var stale = Path.Combine(root, "ProgramFiles", "Epic Games", "Launcher", "Portal", "Binaries", "Win64", Launcher);
        var current = Fake(Recent, "LocalAppData", "Epic Games", "Launcher", Launcher);

        var location = UnrealLauncherLocator.Select(
        [
            new UnrealLauncherCandidate(stale, "Uninstall-Registry (HKLM)"),
            UnrealLauncherLocator.CandidateFromCommand($"\"{current}\" \"%1\"", "Protokoll-Handler (HKCU)")!,
        ]);
        Assert.NotNull(location);
        Assert.True(Same(location.Executable, current), $"Gewählt wurde {location.Executable}.");
        Assert.Equal("Protokoll-Handler (HKCU)", location.Source);

        Assert.Null(UnrealLauncherLocator.Select([new UnrealLauncherCandidate(stale, "Uninstall-Registry (HKLM)")]));
        Assert.Null(UnrealLauncherLocator.Select([]));
    }

    [Fact]
    public void RunningProcessWinsOverANewerFile()
    {
        var older = Fake(Old, "ProgramFiles", "Epic Games", "Launcher", "Portal", "Binaries", "Win64", Launcher);
        var newer = Fake(Recent, "LocalAppData", "Epic Games", "Launcher", Launcher);

        var location = UnrealLauncherLocator.Select(
        [
            new UnrealLauncherCandidate(newer, "Protokoll-Handler (HKCU)"),
            new UnrealLauncherCandidate(older, "laufender Prozess", 4242),
        ]);
        Assert.NotNull(location);
        Assert.True(Same(location.Executable, older), $"Gewählt wurde {location.Executable}.");
        Assert.True(location.Running);
        Assert.Equal(4242, location.ProcessId);
        Assert.Equal("laufender Prozess", location.Source);
    }

    [Fact]
    public void SameFileFromSeveralSourcesKeepsTheMostTrustedSourceAndAdoptsARunningProcess()
    {
        var current = Fake(Recent, "LocalAppData", "Epic Games", "Launcher", Launcher);

        var registered = UnrealLauncherLocator.Select(
        [
            new UnrealLauncherCandidate(current, "Protokoll-Handler (HKCU)"),
            new UnrealLauncherCandidate(current, "Uninstall-Registry (HKCU)"),
            new UnrealLauncherCandidate(current, "LocalAppData"),
        ]);
        Assert.NotNull(registered);
        Assert.Equal("Protokoll-Handler (HKCU)", registered.Source);
        Assert.False(registered.Running);

        // Register und Modulliste schreiben denselben Pfad oft in anderer Schreibweise.
        var running = UnrealLauncherLocator.Select(
        [
            new UnrealLauncherCandidate(current, "Protokoll-Handler (HKCU)"),
            new UnrealLauncherCandidate(current.ToUpperInvariant(), "laufender Prozess", 77),
        ]);
        Assert.NotNull(running);
        Assert.True(Same(running.Executable, current));
        Assert.True(running.Running);
        Assert.Equal(77, running.ProcessId);
        Assert.Equal("laufender Prozess", running.Source);
    }

    [Fact]
    public void EquallyFreshFilesFallBackToTheOrderOfTrust()
    {
        var first = Fake(Recent, "A", "Epic Games", "Launcher", Launcher);
        var second = Fake(Recent, "B", "Epic Games", "Launcher", Launcher);

        var location = UnrealLauncherLocator.Select(
            [new UnrealLauncherCandidate(first, "Protokoll-Handler (HKCU)"), new UnrealLauncherCandidate(second, "LocalAppData")]);
        Assert.True(Same(location!.Executable, first));
        location = UnrealLauncherLocator.Select(
            [new UnrealLauncherCandidate(second, "Protokoll-Handler (HKCU)"), new UnrealLauncherCandidate(first, "LocalAppData")]);
        Assert.True(Same(location!.Executable, second));
    }

    [Theory]
    [InlineData(@"""X:\Epic Games\Launcher\EpicGamesLauncher.exe"" ""%1""")]
    [InlineData(@"""X:\Epic Games\Launcher\EpicGamesLauncher.exe"",0")]
    [InlineData(@"X:\Epic Games\Launcher\EpicGamesLauncher.exe,0")]
    [InlineData(@"X:\Epic Games\Launcher\EpicGamesLauncher.exe %1")]
    [InlineData(@"  X:\Epic Games\Launcher\EpicGamesLauncher.exe  ")]
    public void RegistryCommandLinesYieldTheLauncherPath(string command)
    {
        Assert.Equal(@"X:\Epic Games\Launcher\EpicGamesLauncher.exe", UnrealLauncherLocator.ExecutableFromCommand(command));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"")]
    public void EmptyCommandLinesYieldNoPath(string? command)
    {
        Assert.Null(UnrealLauncherLocator.ExecutableFromCommand(command));
    }

    [Fact]
    public void CommandOfAnotherProgramInTheLauncherFolderLeadsToTheLauncher()
    {
        var current = Fake(Recent, "LocalAppData", "Epic Games", "Launcher", Launcher);
        var setup = Path.Combine(Path.GetDirectoryName(current)!, "EpicGamesLauncherSetup.exe");

        var candidate = UnrealLauncherLocator.CandidateFromCommand($"\"{setup}\" --uninstall", "Uninstall-Registry (HKCU)");
        Assert.NotNull(candidate);
        Assert.True(Same(candidate.Executable, current));

        Assert.Null(UnrealLauncherLocator.CandidateFromCommand(
            $"\"{Path.Combine(root, "Leer", "Other.exe")}\"", "App Paths (HKLM)"));
    }

    [Fact]
    public void ResolveUnderKnowsTheOldAndTheNewLayout()
    {
        var perUser = Fake(Recent, "Neu", "Epic Games", "Launcher", Launcher);
        Assert.True(Same(UnrealLauncherLocator.ResolveUnder(Path.Combine(root, "Neu", "Epic Games")), perUser));
        Assert.True(Same(UnrealLauncherLocator.ResolveUnder(Path.Combine(root, "Neu", "Epic Games", "Launcher")), perUser));

        // In der alten Installation ist die Portal-Build der Einstieg, nicht die mitgelieferte Engine-Kopie.
        var portal = Fake(Old, "Alt", "Epic Games", "Launcher", "Portal", "Binaries", "Win64", Launcher);
        Fake(Recent, "Alt", "Epic Games", "Launcher", "Engine", "Binaries", "Win64", Launcher);
        Assert.True(Same(UnrealLauncherLocator.ResolveUnder(Path.Combine(root, "Alt", "Epic Games")), portal));

        Assert.Null(UnrealLauncherLocator.ResolveUnder(Path.Combine(root, "Leer")));
    }

    [Fact]
    public void LocatorSourceCarriesNoFixedInstallationPath()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Missum.App", "Services", "Extensions",
            "UnrealLauncherLocator.cs"));
        Assert.DoesNotContain(@":\", source, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\Users\", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Program Files", source, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SpecialFolder.LocalApplicationData", source, StringComparison.Ordinal);
        Assert.Contains("com.epicgames.launcher", source, StringComparison.Ordinal);
    }

    private string Folder(string name) => Path.Combine(root, name);

    private string Fake(DateTime stamp, params string[] parts)
    {
        var path = Path.Combine([root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        File.SetCreationTimeUtc(path, stamp);
        File.SetLastWriteTimeUtc(path, stamp);
        return path;
    }

    private static bool Same(string? left, string right) =>
        left is not null && string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Missum.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Das Missum-Repository wurde nicht gefunden.");
    }
}
