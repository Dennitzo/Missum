using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Controls;
using Missum.Core.Extensions;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_TOOLMENU=1: a short smoke of the "+" tool menu only. Groups "Analysieren" (image, video, audio)
/// and "Generierung" (Bild erstellen, Video erstellen) exist; Vorlesen, Übersetzen, Live-Untertitel and Hörbuch are gone; the mode menu
/// has no Claude Design; "Bild erstellen" shows only its own chip. Writes toolmenu-*.png and
/// native-toolmenu-validation.json into the data directory.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private static readonly string[] SmokeAnalysisTools = ["Medien analysieren"];

    private async Task VerifyToolMenuSmokeAsync()
    {
        if (App.Current.MainWindow is { } window)
            window.AppWindow.Resize(SmokeWindowSize(1440, 960));
        var report = new Dictionary<string, object?>();
        var checks = new Dictionary<string, object?>();
        // "Dateien und Ordner" is one entry with the same choices in ChatGPT and Codex.
        var fileEntries = new List<string>();
        foreach (var mode in new[] { "general", "coding" })
        {
            await NavigateAsync("mode.switch", new { chatMode = mode });
            await WaitForAsync(() => _mode == mode, "Moduswechsel fehlgeschlagen: " + mode);
            await Task.Delay(800);
            var tools = ShowComposerTools();
            await Task.Delay(500);
            var entry = ((StackPanel)((ScrollViewer)tools.Content).Content).Children.OfType<Button>().First();
            var text = AutomationProperties.GetName(entry) + " – " + AutomationProperties.GetHelpText(entry);
            if (mode == "general") report["chatGptMenu"] = await CaptureWindowAsync("toolmenu-0-chatgpt.png");
            tools.Hide();
            await Task.Delay(300);
            var choices = ShowFileChoices();
            fileEntries.Add(text + ": " + string.Join(", ", choices.Items.OfType<MenuFlyoutItem>().Select(static item => item.Text)));
            choices.Hide();
            await Task.Delay(300);
        }
        report["fileEntries"] = fileEntries;
        checks["sameFileEntryInBothModes"] = fileEntries[0] == fileEntries[1] && fileEntries[0].StartsWith("Dateien und Ordner", StringComparison.Ordinal);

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
        checks["videoGeneration"] = Array.IndexOf(entries, "Video erstellen") == Array.IndexOf(entries, "Bild erstellen") + 1;
        checks["removedTools"] = !entries.Any(static name => name is "Vorlesen" or "Übersetzen" or "Live-Untertitel" or "Hörbuch erstellen");
        report["menu"] = await CaptureWindowAsync("toolmenu-1-menu.png");
        menu.Hide();

        // Claude Design is no mode any more.
        checks["noClaudeDesignMode"] = !rows.Children.OfType<Button>().Any(static button => AutomationProperties.GetName(button) == "Claude Design");

        // Several tools at once: one chip each, stored with the session (back after the page forgets them), each removable.
        SelectComposerTool(BuiltInActionIds.WebSearch, "Websuche");
        await WaitForAsync(() => !_composerToolSelectionBusy && _selectedActions.Contains(BuiltInActionIds.WebSearch), "Websuche wird nicht ausgewählt");
        SelectComposerTool(BuiltInActionIds.CreateDocument, "Dokumente erstellen");
        await WaitForAsync(() => !_composerToolSelectionBusy && _selectedActions.Count == 2, "Ein zweites Werkzeug wird nicht neben dem ersten ausgewählt");
        checks["twoChips"] = SelectedToolChip.Visibility == Microsoft.UI.Xaml.Visibility.Visible
            && _extraToolChips.Count(static chip => chip.Visibility == Microsoft.UI.Xaml.Visibility.Visible) == 1
            && AutomationProperties.GetName(_extraToolChips[0]) == "Dokumente erstellen entfernen";
        report["chips"] = await CaptureWindowAsync("toolmenu-2-two-chips.png");
        SetToolSelection([]);
        await RefreshForExternalActivationAsync();
        await WaitForAsync(() => _selectedActions.Count == 2, "Die gespeicherten Werkzeuge kommen nicht aus der Sitzung zurück");
        checks["chipsRestored"] = _selectedActions.SequenceEqual([BuiltInActionIds.WebSearch, BuiltInActionIds.CreateDocument]);
        await RemoveComposerToolAsync(BuiltInActionIds.WebSearch);
        checks["oneChipRemoved"] = _selectedActions.SequenceEqual([BuiltInActionIds.CreateDocument])
            && AutomationProperties.GetName(SelectedToolChip) == "Dokumente erstellen entfernen";

        // No tool excludes another: image generation joins the tool already chosen.
        SelectComposerTool(BuiltInActionIds.GenerateImage, "Bild erstellen");
        await WaitForAsync(() => !_composerToolSelectionBusy && _selectedActions.Contains(BuiltInActionIds.GenerateImage), "Bild erstellen wird nicht ausgewählt");
        // Only the chips of the two tools stand in the row: "Bild erstellen" brings no settings chip.
        checks["noImageSettingsChip"] = ((Panel)SelectedToolChip.Parent).Children.OfType<Control>()
            .Count(static chip => chip is NativeComposerToolChip && chip.Visibility == Microsoft.UI.Xaml.Visibility.Visible) == 2
            && !((Panel)SelectedToolChip.Parent).Children.OfType<Button>().Any(static chip => chip is not NativeComposerToolChip
                && AutomationProperties.GetName(chip).StartsWith("Bildeinstellungen", StringComparison.Ordinal));
        checks["imageJoinsOthers"] = _selectedActions.SequenceEqual([BuiltInActionIds.CreateDocument, BuiltInActionIds.GenerateImage]);
        report["chip"] = await CaptureWindowAsync("toolmenu-3-image.png");
        SelectComposerTool(BuiltInActionIds.GenerateVideo, "Video erstellen");
        await WaitForAsync(() => !_composerToolSelectionBusy && _selectedActions.Contains(BuiltInActionIds.GenerateVideo), "Video erstellen wird nicht ausgewählt");
        checks["videoJoinsOthers"] = _selectedActions.SequenceEqual([BuiltInActionIds.CreateDocument, BuiltInActionIds.GenerateImage, BuiltInActionIds.GenerateVideo]);
        report["videoChip"] = await CaptureWindowAsync("toolmenu-4-video.png");
        await RemoveComposerToolAsync(BuiltInActionIds.GenerateVideo);
        await RemoveComposerToolAsync(BuiltInActionIds.GenerateImage);
        await RemoveComposerToolAsync(BuiltInActionIds.CreateDocument);
        checks["allRemoved"] = _selectedActions.Count == 0 && SelectedToolChip.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed;

        report["checks"] = checks;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-toolmenu-validation.json"),
            JsonSerializer.Serialize(report, SmokeJsonIndented));
        var failed = checks.Where(pair => pair.Value is false).Select(pair => pair.Key).ToArray();
        if (failed.Length > 0) throw new InvalidOperationException("Tool menu smoke failed: " + string.Join(", ", failed));
    }
}
