using System.Text.Json;
using Microsoft.UI.Xaml;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// Focused smoke of a moved project folder in the isolated profile, without a model: a coding session in a folder,
    /// the folder is renamed outside the app, the notice appears above the prompt field, and naming the new place
    /// brings session, sidebar and Git back. MISSUM_SMOKE_UI_MOVEDPROJECT names a working folder; the report and the
    /// pictures go to the data directory.
    /// </summary>
    private async Task VerifyMovedProjectSmokeAsync(string root)
    {
        static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("Projektordner-Smoke: " + message); }
        async Task UntilAsync(Func<bool> done, string what)
        {
            for (var attempt = 0; attempt < 300 && !done(); attempt++) await Task.Delay(50, _lifetime.Token);
            Require(done(), what);
            LayoutRoot.UpdateLayout();
            await WaitForNativePreviewFrameAsync();
        }
        root = Directory.CreateDirectory(Path.GetFullPath(root)).FullName;
        var before = Directory.CreateDirectory(Path.Combine(root, "Lernspiel")).FullName;
        var after = Path.Combine(root, "Lernspiel 2");
        await File.WriteAllTextAsync(Path.Combine(before, "README.md"), "# Lernspiel\n", _lifetime.Token);

        Require(await NavigateAsync("session.projectCreate", new { workspacePath = before, chatMode = "coding" }), "Die Projektsitzung wurde nicht angelegt.");
        await UntilAsync(() => string.Equals(S(_snapshot, "workspacePath"), before, StringComparison.OrdinalIgnoreCase), "Die Sitzung zeigt ihren Projektordner nicht.");
        await Task.Delay(300, _lifetime.Token);
        Require(MissingProjectNotice.Visibility == Visibility.Collapsed, "Die Meldung steht, obwohl der Ordner da ist.");

        Directory.Move(before, after);
        RefreshMissingProjectNotice();
        await UntilAsync(() => MissingProjectNotice.Visibility == Visibility.Visible, "Die Meldung zum fehlenden Projektordner erscheint nicht.");
        Require(MissingProjectPath.Text.Contains(before, StringComparison.OrdinalIgnoreCase), "Die Meldung nennt den fehlenden Ordner nicht.");
        Require(MissingProjectNotice.ActualWidth > 300 && Math.Abs(MissingProjectNotice.ActualWidth - ComposerSurface.ActualWidth) < 2,
            "Die Meldung ist nicht so breit wie das Promptfenster.");
        Require(MissingProjectNotice.TransformToVisual(LayoutRoot).TransformPoint(default).Y + MissingProjectNotice.ActualHeight
            <= ComposerSurface.TransformToVisual(LayoutRoot).TransformPoint(default).Y, "Die Meldung liegt nicht über dem Promptfenster.");
        await WaitForNativePreviewFrameAsync();
        _ = await CaptureLayoutAsync("moved-project-notice.png");

        await MoveProjectToAsync(after);
        await UntilAsync(() => string.Equals(S(_snapshot, "workspacePath"), after, StringComparison.OrdinalIgnoreCase)
            && MissingProjectNotice.Visibility == Visibility.Collapsed, "Nach der Angabe des neuen Ordners bleibt die Meldung oder der alte Pfad.");
        await UntilAsync(() => ChatStatus.Contains("neu zugeordnet", StringComparison.Ordinal), "Das Ergebnis des Umzugs wird nicht gemeldet.");
        var status = ChatStatus;
        Require(Directory.Exists(Path.Combine(after, ".git")), "Der neue Ordner hat kein Git-Repository.");
        Require(WorkspaceText.Text == "Lernspiel 2", "Der Inspektor zeigt den neuen Ordner nicht.");
        await WaitForNativePreviewFrameAsync();
        _ = await CaptureLayoutAsync("moved-project-done.png");

        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-moved-project-validation.json"),
            JsonSerializer.Serialize(new { passed = true, liquidGlass = App.Current.IsLiquidGlassEnabled, status }), _lifetime.Token);
    }
}
