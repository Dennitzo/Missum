using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Services.ModelHub;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_MODELHUB=context: opens Qwen4-35B-A3B in the Model Hub, with the local Hugging Face cache as
/// AI model folder and another download folder, and checks the "Max. Kontext" column: one value per
/// quantization, the downloaded one checked by the supervisor (filled dot), the others estimated, and the
/// column aligned under "Passt in VRAM". Writes native-modelhub-context-validation.json and modelhub-context.png.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private async Task VerifyModelHubContextSmokeAsync()
    {
        if (App.Current.MainWindow is { } window) window.AppWindow.Resize(SmokeWindowSize(1640, 1000));
        var checks = new Dictionary<string, object?>();
        var report = new Dictionary<string, object?> { ["checks"] = checks };
        // As on a PC whose hub downloads to another drive: the copies the gateway checks lie only in the
        // AI model folder (the local Hugging Face cache), not in the hub's download folder.
        var downloads = Path.Combine(App.Current.DataDirectory, "HubDownloads");
        Directory.CreateDirectory(downloads);
        await _settings.UpdateAsync(current => current with
        {
            LocalAiModelDirectory = ModelHubCatalogId.DefaultFolder,
            ModelHubDownloadDirectory = downloads,
        });
        await NavigateAsync("mode.switch", new { chatMode = ModelHubMode });
        await WaitForLongAsync(() => IsModelHubMode && _hubHost is { Visibility: Visibility.Visible }, 30, "Model Hub wurde nicht angezeigt");
        await WaitForLongAsync(() => _hubModels.Count > 0 && _hubSystem is not null, 60, "Modellliste kam nicht von Hugging Face");
        _hubSearchBox!.Text = "Qwen4-35B-A3B";
        await WaitForLongAsync(() => _hubSearch == "Qwen4-35B-A3B" && !_hubListLoading && _hubModels.Count > 0, 40, "Suche lieferte nichts");
        var repo = _hubModels.FirstOrDefault(m => m.Id.Equals("unsloth/Qwen4-35B-A3B-GGUF", StringComparison.OrdinalIgnoreCase))?.Id ?? _hubModels[0].Id;
        await SelectHubModelAsync(repo);
        await WaitForLongAsync(() => _hubDetails?.Id == repo && !_hubDetailLoading && _hubQuantizations.Count > 0, 60, "Modelldetails kamen nicht");
        await WaitForLongAsync(() => _hubLocalFolder == HubFolder, 20, "Download-Ordner wurde nicht gelesen");
        RenderHubQuantizations();

        Border[] Contexts() => Descendants(_hubQuantPanel!).OfType<Border>()
            .Where(b => b.Tag is "hub-context-checked" or "hub-context-estimate").ToArray();
        var local = _hubQuantizations.Where(q => HubGatewayChecks(_hubDetails!, q)).ToList();
        checks["notInDownloadFolder"] = local.All(q => HubQuantizationStatus(_hubDetails!, q).State != LocalQuantizationState.Current);
        report["model"] = repo + " @ " + _hubDetails!.Commit[..8];
        report["local"] = local.Select(q => q.Label).ToList();
        if (local.Count > 0)
        {
            // The supervisor projects a few windows with llama-fit-params on the downloaded files.
            try { await WaitForLongAsync(() => Contexts().Any(b => (string)b.Tag == "hub-context-checked"), 120, "Keine Prüfung vom Gateway"); }
            catch (TimeoutException) { report["checkUnavailable"] = "Gateway oder native Runtime antwortet nicht; nur Schätzungen."; }
        }
        await Task.Delay(400);
        var contexts = Contexts();
        checks["contextPerRow"] = contexts.Length == _hubQuantizations.Count;
        checks["contextLabels"] = contexts.All(b => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b) is { } name
            && name.StartsWith("Max. Kontext ", StringComparison.Ordinal));
        checks["noAgentBadges"] = !Descendants(_hubQuantPanel!).OfType<TextBlock>()
            .Any(t => t.Text.Contains("Subagent", StringComparison.Ordinal) || t.Text.Contains("Hauptagent", StringComparison.Ordinal));
        // One column: every value starts at the same horizontal position.
        var lefts = contexts.Select(b => Math.Round(b.TransformToVisual(_hubQuantPanel).TransformPoint(default).X)).Distinct().ToList();
        checks["aligned"] = lefts.Count == 1;
        // The longest label ("bis 1M Token (Max.) · 2 GPUs") still fits its 215 px column.
        checks["notClipped"] = contexts.All(b => b.DesiredSize.Width <= 215.5);
        report["widestContext"] = contexts.Length == 0 ? 0 : Math.Round(contexts.Max(b => b.DesiredSize.Width));
        report["rows"] = _hubQuantizations.Zip(contexts).Select(pair => pair.First.Label + " " + ModelHubFormat.Gigabytes(pair.First.TotalBytes)
            + " → " + Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(pair.Second).Replace('\n', ' ')
            + ((string)pair.Second.Tag == "hub-context-checked" ? " [geprüft]" : " [geschätzt]")).ToList();
        // One GPU first: UD-Q5_K_S exceeds a GPU by file size, but its window on one GPU is large.
        var q5 = _hubQuantizations.Zip(contexts).FirstOrDefault(pair => pair.First.Label.Equals("UD-Q5_K_S", StringComparison.OrdinalIgnoreCase));
        if (q5.First is not null)
            checks["oneGpuFirst"] = Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(q5.Second) is { } q5Name
                && !q5Name.Contains("2 GPUs", StringComparison.Ordinal) && !q5Name.Contains("Max. Kontext –", StringComparison.Ordinal);
        // The text shown in the badge (the automation name adds the tooltip).
        string Shown(Border badge) => Descendants(badge).OfType<TextBlock>().LastOrDefault()?.Text ?? "";
        var firstLabels = contexts.Select(Shown).ToList();
        report["labels"] = firstLabels;
        // One heading per column, each starting where its column starts in the rows.
        var header = Descendants(_hubQuantPanel!).OfType<Border>().FirstOrDefault(b => b.Tag is "hub-quant-header");
        var headings = header is null ? [] : Descendants(header).OfType<TextBlock>().ToList();
        report["headings"] = headings.Select(h => h.Text).ToList();
        checks["columnHeadings"] = headings.Count == 5 && contexts.Length > 0
            && Math.Abs(headings[3].TransformToVisual(_hubQuantPanel).TransformPoint(default).X - lefts[0]) < 2;
        report["shot"] = await CaptureWindowAsync("modelhub-context.png");

        // A model larger than both GPUs gets a window with system RAM instead of no value.
        _hubSearchBox.Text = "Muse-Spark-Open-816B";
        await WaitForLongAsync(() => _hubSearch == "Muse-Spark-Open-816B" && !_hubListLoading && _hubModels.Count > 0, 40, "Suche nach Muse-Spark lieferte nichts");
        await SelectHubModelAsync(_hubModels[0].Id);
        await WaitForLongAsync(() => _hubDetails?.Id == _hubModels[0].Id && !_hubDetailLoading && _hubQuantizations.Count > 0, 60, "Muse-Spark kam nicht");
        await WaitForLongAsync(() => _hubShapes.ContainsKey(_hubDetails!.Id + "@" + _hubDetails.Commit), 40, "GGUF-Kopf kam nicht");
        RenderHubQuantizations();
        await Task.Delay(400);
        var large = Contexts().Select(b => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b) ?? "").ToList();
        var largeShown = Contexts().Select(Shown).ToList();
        report["largeRows"] = _hubQuantizations.Zip(largeShown).Select(pair => pair.First.Label + " " + ModelHubFormat.Gigabytes(pair.First.TotalBytes)
            + " → " + pair.Second).ToList();
        checks["largeModelHasValues"] = large.Count > 0 && !large[0].StartsWith("Max. Kontext –", StringComparison.Ordinal)
            && large[0].Contains("Arbeitsspeicher", StringComparison.Ordinal);
        // The value is always in tokens; offload stands in the column beside it, not as "+ RAM".
        checks["tokenUnit"] = largeShown.Concat(firstLabels).Where(text => text != "–")
            .All(text => text.Contains(" Token", StringComparison.Ordinal) && !text.Contains("RAM", StringComparison.Ordinal));
        // Both columns agree: a window with system RAM beside "Offload VRAM + RAM", no window beside "Zu groß".
        var fits = Descendants(_hubQuantPanel!).OfType<Border>()
            .Select(b => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b) ?? "")
            .Where(name => name.StartsWith("Passt in VRAM", StringComparison.Ordinal) || name.StartsWith("Offload", StringComparison.Ordinal)
                || name.StartsWith("Zu groß", StringComparison.Ordinal)).ToList();
        report["largeFits"] = fits.Select(name => name.Split('.')[0]).ToList();
        checks["columnsAgree"] = fits.Count == large.Count && fits.Zip(large).All(pair =>
            pair.First.StartsWith("Offload", StringComparison.Ordinal) == (pair.Second.Contains("Arbeitsspeicher", StringComparison.Ordinal)
                && !pair.Second.StartsWith("Max. Kontext –", StringComparison.Ordinal))
            && pair.First.StartsWith("Zu groß", StringComparison.Ordinal) == pair.Second.StartsWith("Max. Kontext –", StringComparison.Ordinal));
        report["largeShot"] = await CaptureWindowAsync("modelhub-context-large.png");

        await NavigateAsync("mode.switch", new { chatMode = "general" });
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-modelhub-context-validation.json"),
            JsonSerializer.Serialize(report, LiveReportJson));
        if (checks.Any(pair => pair.Value is false))
            throw new InvalidOperationException("Model Hub context check failed: " + JsonSerializer.Serialize(checks));
    }
}
