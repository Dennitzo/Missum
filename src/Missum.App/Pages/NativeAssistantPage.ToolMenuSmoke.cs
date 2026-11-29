using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Missum.Core.Extensions;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_TOOLMENU=1: a short smoke of the "+" tool menu only. Groups "Analysieren" (image, video, audio)
/// and "Generierung" (Bild erstellen) exist; Vorlesen, Übersetzen, Live-Untertitel and Hörbuch are gone; the mode menu
/// has no Claude Design; "Bild erstellen" shows its settings chip. Writes toolmenu-*.png and
/// native-toolmenu-validation.json into the data directory.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private static readonly string[] SmokeAnalysisTools = ["Bild analysieren", "Video analysieren", "Audio analysieren"];

    private async Task VerifyToolMenuSmokeAsync()
    {
        if (App.Current.MainWindow is { } window)
            window.AppWindow.Resize(SmokeWindowSize(1440, 960));
        var report = new Dictionary<string, object?>();
        var checks = new Dictionary<string, object?>();
        await NavigateAsync("mode.switch", new { chatMode = "coding" });
        await Task.Delay(800);

        var menu = ShowComposerTools();
        await Task.Delay(700);
        var rows = (StackPanel)((ScrollViewer)menu.Content).Content;
        var headings = rows.Children.OfType<TextBlock>().Select(static text => text.Text).ToArray();
        var entries = rows.Children.OfType<Button>().Select(static button => AutomationProperties.GetName(button)).ToArray();
        report["headings"] = headings;
        report["entries"] = entries;
        checks["groupAnalysieren"] = headings.Contains("Analysieren");
        checks["groupGenerierung"] = headings.Contains("Generierung");
        checks["oldGroupsGone"] = !headings.Contains("Bild und Video") && !headings.Contains("Sprache und Audio");
        checks["analysisTools"] = SmokeAnalysisTools.All(entries.Contains);
        checks["imageGeneration"] = entries.Contains("Bild erstellen");
        checks["removedTools"] = !entries.Any(static name => name is "Vorlesen" or "Übersetzen" or "Live-Untertitel" or "Hörbuch erstellen");
        report["menu"] = await CaptureWindowAsync("toolmenu-1-menu.png");
        menu.Hide();

        // Claude Design is no mode any more.
        checks["noClaudeDesignMode"] = !rows.Children.OfType<Button>().Any(static button => AutomationProperties.GetName(button) == "Claude Design");

        SelectComposerTool(BuiltInActionIds.GenerateImage, "Bild erstellen");
        await WaitForAsync(() => ImageSettingsChipForSmoke?.Visibility == Microsoft.UI.Xaml.Visibility.Visible, "Bildeinstellungen fehlen am Werkzeug");
        ChooseComposerImageSettingForSmoke("upscale", "2×");
        checks["imageSettingsChip"] = AutomationProperties.GetName(ImageSettingsChipForSmoke!).Contains("2×", StringComparison.Ordinal);
        report["chip"] = await CaptureWindowAsync("toolmenu-2-image-settings.png");
        ClearToolSelection();

        report["checks"] = checks;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-toolmenu-validation.json"),
            JsonSerializer.Serialize(report, Missum.App.Services.Meetings.MeetingJson.Indented));
        var failed = checks.Where(pair => pair.Value is false).Select(pair => pair.Key).ToArray();
        if (failed.Length > 0) throw new InvalidOperationException("Tool menu smoke failed: " + string.Join(", ", failed));
    }
}
