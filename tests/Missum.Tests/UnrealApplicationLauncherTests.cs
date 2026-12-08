using Missum.App.Services.Extensions;

namespace Missum.Tests;

public sealed class UnrealApplicationLauncherTests
{
    private static readonly string[] RegistryAndEditor = ["ToolsetRegistry", "EditorToolset"];
    private static readonly string[] AllDefaultToolsets = ["ToolsetRegistry", "EditorToolset", "AutomationTestToolset"];

    [Fact]
    public void SelectsProjectEngineWithoutImplicitUpgrade()
    {
        UnrealEngineInstallation[] installations =
        [
            new("5.4", @"C:\UE_5.4", new Version(5, 4, 4)),
            new("5.6", @"C:\UE_5.6", new Version(5, 6, 0)),
        ];
        Assert.Equal("5.4", UnrealApplicationLauncher.SelectEngine(installations, "5.4", null).Association);
        Assert.Throws<InvalidOperationException>(() => UnrealApplicationLauncher.SelectEngine(installations, "5.3", null));
        Assert.Throws<InvalidOperationException>(() => UnrealApplicationLauncher.SelectEngine(installations, "5.4", "5.6"));
        Assert.Throws<InvalidOperationException>(() => UnrealApplicationLauncher.SelectEngine(installations, null, null));
    }

    [Fact]
    public void CapturesAreStoredInTheSessionProjectFolderNeverInTemp()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "missum-unreal-tests", "Projekt mit Leerzeichen") + Path.DirectorySeparatorChar;
        var expected = Path.Combine(Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar), "Captures", "Unreal");
        Assert.Equal(expected, UnrealApplicationLauncher.CaptureDirectory(workspace));
        var project = @"D:\Spiele\Lichtschalter";
        Assert.Equal(@"D:\Spiele\Lichtschalter\Captures\Unreal", UnrealApplicationLauncher.CaptureDirectory(project));
        Assert.DoesNotContain("missum-program-integrations", UnrealApplicationLauncher.CaptureDirectory(project), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FullVersionFromUnrealStatusSelectsTheSameEngineAsItsAssociation()
    {
        // The model copies "5.8.4" from unreal.status while projects and the launcher say "5.8".
        UnrealEngineInstallation[] installations =
        [
            new("5.6", @"C:\UE_5.6", new Version(5, 6, 1)),
            new("5.8", @"E:\UE_5.8", new Version(5, 8, 4)),
        ];
        Assert.Equal("5.8", UnrealApplicationLauncher.SelectEngine(installations, null, "5.8.4").Association);
        Assert.Equal("5.8", UnrealApplicationLauncher.SelectEngine(installations, null, "UE_5.8").Association);
        Assert.Equal("5.8", UnrealApplicationLauncher.SelectEngine(installations, "5.8", "5.8.4").Association);
        Assert.Throws<InvalidOperationException>(() => UnrealApplicationLauncher.SelectEngine(installations, null, "5.8.2"));
        Assert.Throws<InvalidOperationException>(() => UnrealApplicationLauncher.SelectEngine(installations, "5.6", "5.8.4"));
        var missing = Assert.Throws<InvalidOperationException>(() => UnrealApplicationLauncher.SelectEngine(installations, null, "5.7"));
        Assert.Contains("5.8 (5.8.4)", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EpicToolsetPluginsAreEnabledOnlyFromUe58AndOnlyWhenTheEngineShipsThem()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-unreal-tests", Guid.NewGuid().ToString("N"));
        var experimental = Path.Combine(root, "Engine", "Plugins", "Experimental");
        try
        {
            void Plugin(string relative)
            {
                var path = Path.Combine(experimental, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "{}");
            }
            var engine58 = new UnrealEngineInstallation("5.8", root, new Version(5, 8, 4));
            // Toolsets without the registry are useless: nothing is passed.
            Plugin(Path.Combine("Toolsets", "EditorToolset", "EditorToolset.uplugin"));
            Assert.Empty(UnrealApplicationLauncher.EditorToolsetPlugins(engine58));
            Plugin(Path.Combine("ToolsetRegistry", "ToolsetRegistry.uplugin"));
            Assert.Equal(RegistryAndEditor, UnrealApplicationLauncher.EditorToolsetPlugins(engine58));
            Plugin(Path.Combine("Toolsets", "AutomationTestToolset", "AutomationTestToolset.uplugin"));
            Assert.Equal(AllDefaultToolsets, UnrealApplicationLauncher.EditorToolsetPlugins(engine58));
            // Older engines start exactly as before.
            Assert.Empty(UnrealApplicationLauncher.EditorToolsetPlugins(new UnrealEngineInstallation("5.7", root, new Version(5, 7, 1))));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void FindsOnlyAnUnambiguousProjectInsideTheWorkspace()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "missum-unreal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            Assert.Null(UnrealApplicationLauncher.FindProject(workspace, null));
            var first = Path.Combine(workspace, "One.uproject");
            File.WriteAllText(first, """{"EngineAssociation":"5.4"}""");
            Assert.Equal(first, UnrealApplicationLauncher.FindProject(workspace, null));
            Assert.Equal("5.4", UnrealApplicationLauncher.ReadAssociation(first));
            File.WriteAllText(Path.Combine(workspace, "Two.uproject"), "{}");
            Assert.Throws<InvalidOperationException>(() => UnrealApplicationLauncher.FindProject(workspace, null));
            Assert.Equal(first, UnrealApplicationLauncher.FindProject(workspace, "One.uproject"));
            Assert.Throws<UnauthorizedAccessException>(() => UnrealApplicationLauncher.FindProject(workspace, "../outside.uproject"));
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }
}
