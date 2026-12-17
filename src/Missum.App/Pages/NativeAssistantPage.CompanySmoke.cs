using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Missum.Core.Company;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// Focused smoke of the mode „Unternehmen“ in the isolated profile, without a model: project folder with setup
    /// data, the four tabs, tiles the AI's tool stores, the process log with its git diff, settings and the sidebar.
    /// MISSUM_SMOKE_UI_COMPANY names the project folder; the report and one picture per tab go to the data directory.
    /// </summary>
    private async Task VerifyCompanySmokeAsync(string folder)
    {
        static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("Unternehmen-Smoke: " + message); }
        async Task UntilAsync(Func<bool> done, string what)
        {
            for (var attempt = 0; attempt < 200 && !done(); attempt++) await Task.Delay(50, _lifetime.Token);
            Require(done(), what);
            LayoutRoot.UpdateLayout();
            await WaitForNativePreviewFrameAsync();
        }
        string Texts() => string.Join('\n', Descendants(_companyContent).OfType<TextBlock>().Select(static text => text.Text));
        static JsonElement Arguments(string json) => JsonSerializer.Deserialize<JsonElement>(json);

        folder = Directory.CreateDirectory(Path.GetFullPath(folder)).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "vorhanden.md"), "# Schon da\n", _lifetime.Token);
        if (App.Current.MainWindow is { } window) { window.AppWindow.Resize(SmokeWindowSize(1440, 920)); window.Activate(); }

        string? switchError = null;
        if (!await CommandAsync("mode.switch", new { chatMode = CompanyMode }, error => switchError = error))
            Require(false, "Moduswechsel abgelehnt: " + switchError);
        await UntilAsync(() => IsCompanyMode, "Der Modus wurde nicht geöffnet.");
        Require(ModeLabel.Text == "Unternehmen", "Der Modus heißt nicht „Unternehmen“.");
        // What the setup dialog stores before the project is created.
        await Companies.UpdateSettingsAsync(folder, "Smoke Labs", "Ein lokales Labor mit einer zentralen Webseite aufbauen.", _lifetime.Token);
        if (!await CommandAsync("session.projectCreate", new { workspacePath = folder, chatMode = CompanyMode }, error => switchError = error))
            Require(false, "Projektordner abgelehnt: " + switchError);
        await UntilAsync(() => _companyWorkspace is not null && _companyState.ValueKind == JsonValueKind.Object, "Das Unternehmen wurde nicht geladen.");
        if (Inspector.Visibility != Visibility.Visible) await SetInspectorVisibleAsync(true);

        var tabs = SessionTabsPanel.Children.OfType<FrameworkElement>().ToArray();
        Require(tabs.Length == 4 && ReferenceEquals(tabs[0], _companyTabs[SessionViewKind.CompanyOverview])
            && tabs[1] is Border && ReferenceEquals(tabs[2], _companyTabs[SessionViewKind.CompanyDatabase])
            && ReferenceEquals(tabs[3], _companyTabs[SessionViewKind.CompanySettings]), $"Erwartet Übersicht, Chat, Datenbank, Einstellungen; gefunden {tabs.Length} Tabs.");
        Require(_activeCompanyView == SessionViewKind.CompanyOverview && BodyGrid.Visibility == Visibility.Collapsed, "Die Übersicht ist nicht die Startansicht.");
        Require(Texts().Contains("Smoke Labs", StringComparison.Ordinal) && Texts().Contains("Unternehmen starten", StringComparison.Ordinal),
            "Name oder feste Kachel „Unternehmen starten“ fehlen.");
        Require(_companyState.GetProperty("folder").GetProperty("fileCount").GetInt32() == 1, "Die vorhandene Datei wurde nicht erkannt.");

        // The tool menu of the mode equals Codex.
        var actions = Items(_snapshot, "actionDescriptors").Select(action => S(action, "actionId")).ToArray();
        Require(actions.Contains(Missum.Core.Extensions.BuiltInActionIds.PlanMode) && actions.Contains(Missum.Core.Extensions.BuiltInActionIds.ComputerUse)
            && actions.Contains(Missum.Core.Extensions.BuiltInActionIds.WebSearch), "Das Werkzeugmenü ist unvollständig: " + string.Join(", ", actions));

        // The AI's tools, as a run would call them.
        await Companies.ExecuteToolAsync(folder, CompanyTools.Overview, Arguments("""
            {"groups":[
              {"title":"Aktuell","tiles":[
                {"title":"In Arbeit","content":"**Startseite** der zentralen Webseite\n\n- Aufbau steht\n- Texte folgen","width":2,"height":2,"accent":"info"},
                {"title":"Projekte","content":"3","width":1},{"title":"Offene Ziele","content":"2","width":1,"accent":"warning"}]},
              {"title":"Sparten","tiles":[
                {"title":"Werkzeuge","content":"Kleine lokale Helfer","width":1},{"title":"Experimente","content":"Ideen im Entwurf","width":1},
                {"title":"Stand der Webseite","content":"Läuft lokal. Nächster Schritt: Projektseiten.","width":4,"accent":"success"}]}]}
            """), _lifetime.Token);
        await Companies.ExecuteToolAsync(folder, CompanyTools.Goals, Arguments("""
            {"goals":[{"title":"Zentrale Webseite aufbauen","status":"aktiv"},{"title":"Erstes Projekt zeigen","status":"offen"},{"title":"Ordner sichten","status":"erreicht"}]}
            """), _lifetime.Token);
        Directory.CreateDirectory(Path.Combine(folder, "website"));
        await File.WriteAllTextAsync(Path.Combine(folder, "website", "index.html"), "<!doctype html>\n<h1>Smoke Labs</h1>\n", _lifetime.Token);
        await Companies.ExecuteToolAsync(folder, CompanyTools.Log, Arguments("""
            {"title":"Startseite angelegt","summary":"Die **Startseite** steht: website/index.html mit Titel erstellt, weil die Webseite das Zentrum des Unternehmens ist."}
            """), _lifetime.Token);
        await File.WriteAllTextAsync(Path.Combine(folder, "website", "index.html"), "<!doctype html>\n<h1>Smoke Labs</h1>\n<p>Labor</p>\n", _lifetime.Token);
        await File.WriteAllTextAsync(Path.Combine(folder, "website", "projekte.html"), "<!doctype html>\n<h1>Projekte</h1>\n", _lifetime.Token);
        await Companies.ExecuteToolAsync(folder, CompanyTools.Log, Arguments("""
            {"title":"Projektseite ergänzt","summary":"Neue Unterseite für Projekte und ein Absatz auf der Startseite."}
            """), _lifetime.Token);
        await Companies.ExecuteToolAsync(folder, CompanyTools.Log, Arguments("""
            {"title":"Nächste Schritte notiert","summary":"Als Nächstes folgen die Projektseiten."}
            """), _lifetime.Token);
        var site = JsonSerializer.SerializeToElement(await Companies.ExecuteToolAsync(folder, CompanyTools.Site, Arguments("""{"action":"start","root":"website"}"""), _lifetime.Token));
        using (var http = new HttpClient())
            Require((await http.GetStringAsync(site.GetProperty("url").GetString(), _lifetime.Token)).Contains("Smoke Labs", StringComparison.Ordinal), "Die lokale Webseite antwortet nicht.");

        await UntilAsync(() => Items(_companyState, "overview").Length == 2 && Items(_companyState, "process").Length == 3 && S(_companyState, "siteUrl").Length > 0
            && Texts().Contains("Stand der Webseite", StringComparison.Ordinal), "Die Kacheln der AI erscheinen nicht in der Übersicht.");
        // The header is the company name alone; below it only tiles and the titles of their groups.
        Require(_companyContent.Children[0] is Grid head && Descendants(head).OfType<TextBlock>().Select(static text => text.Text).SequenceEqual(["Smoke Labs"])
            && !Texts().Contains("Ein lokales Labor", StringComparison.Ordinal)
            && _companyContent.Children.Skip(1).All(static child => child is Grid || child is TextBlock { Text: "Aktuell" or "Sparten" }),
            "Die Übersicht zeigt mehr als Unternehmensname und Kacheln.");
        var grids = _companyContent.Children.OfType<Grid>().Skip(1).ToArray();
        Require(grids.Length == 3, $"Erwartet feste Kacheln und zwei Gruppen, gefunden {grids.Length} Raster.");
        var wide = grids[2].Children.OfType<Border>().Last();
        var small = grids[2].Children.OfType<Border>().First();
        var tall = grids[1].Children.OfType<Border>().First();
        Require(Grid.GetColumnSpan(wide) == 4 && Grid.GetRow(wide) == 1 && wide.ActualWidth > small.ActualWidth * 3
            && Grid.GetColumnSpan(tall) == 2 && tall.MinHeight > small.MinHeight, "Die Kacheln haben nicht die Größen der AI.");
        await SaveCompanySmokePictureAsync("company-overview.png");
        // The right sidebar is the one of the Codex mode: the same sections, nothing of the company in it.
        var sidebarSections = InspectorSections.Children.Count;
        Require(Inspector.Visibility == Visibility.Visible && InspectorProjectRow.Visibility == Visibility.Visible
            && !Descendants(InspectorSections).OfType<TextBlock>().Any(static text => text.Text is "Zentrale Webseite aufbauen" or "Smoke Labs" or "Ziele"),
            "Die rechte Seitenleiste zeigt mehr als im Codex-Modus.");

        // „Unternehmen anhalten“ and the empty send button of the chat tab stop the continuous operation alike,
        // also between two runs (no run active, the next one would start by itself).
        string SendLabel() => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(SendButton);
        bool StopShown() => Descendants(_companyContent).OfType<Button>().Any(static button =>
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == "CompanyStopButton");
        foreach (var viaChat in new[] { true, false })
        {
            await Companies.SetRunningAsync(folder, true, _lifetime.Token);
            await UntilAsync(() => IsCompanyContinuous && StopShown() && SendLabel() == NativeText.Get("Unternehmen anhalten"),
                $"Dauerbetrieb zwischen zwei Läufen: Anhalten fehlt (Senden-Knopf „{SendLabel()}“).");
            Composer.Text = "";
            if (viaChat) await SendAsync(); else await StopCompanyAsync();
            await UntilAsync(() => !IsCompanyContinuous && !StopShown() && SendLabel() == NativeText.Get("Nachricht senden"),
                (viaChat ? "Der Senden-Knopf" : "„Unternehmen anhalten“") + " hält den Dauerbetrieb nicht an.");
            Require((await Companies.FindAsync(folder, _lifetime.Token))?.IsRunning == false, "Der Dauerbetrieb ist gespeichert noch eingeschaltet.");
        }

        ShowCompanyView(SessionViewKind.CompanyDatabase);
        await UntilAsync(() => Texts().Contains("Startseite angelegt", StringComparison.Ordinal), "Die Zusammenfassungen fehlen in der Datenbank.");
        // One card per summary, newest first, under the head of its day; the card shows the summary as plain text.
        Button[] Cards() => [.. Descendants(_companyContent).OfType<Button>().Where(static button => button.Content is Grid)];
        static string CardName(Button card) => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(card);
        var cards = Cards();
        Require(cards.Length == 3 && CardName(cards[0]).StartsWith("Nächste Schritte notiert", StringComparison.Ordinal)
            && CardName(cards[1]).StartsWith("Projektseite ergänzt", StringComparison.Ordinal) && CardName(cards[2]).StartsWith("Startseite angelegt", StringComparison.Ordinal),
            "Die Zusammenfassungen sind nicht chronologisch (neueste zuerst): " + string.Join(" | ", cards.Select(CardName)));
        Require(Texts().Contains("Heute", StringComparison.Ordinal) && Texts().Contains("3 Zusammenfassungen", StringComparison.Ordinal)
            && Texts().Contains("Die Startseite steht: website/index.html", StringComparison.Ordinal), "Tageskopf, Anzahl oder Zusammenfassungstext fehlen.");
        Require(!Texts().Contains("Warum", StringComparison.Ordinal) && !Texts().Contains("Was wurde getan", StringComparison.Ordinal), "Die alten Überschriften stehen noch in der Liste.");
        await SaveCompanySmokePictureAsync("company-database.png");

        // A click opens the summary as its own page: back button, the text as a card, one card per changed file.
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(cards[1])
            .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await UntilAsync(() => Descendants(_companyContent).OfType<NativeDiffView>().Count() == 2, "Die Dateien der Zusammenfassung zeigen ihren Diff nicht.");
        Button? Back() => Descendants(_companyContent).OfType<Button>()
            .FirstOrDefault(static button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == "CompanyProcessBack");
        Require(Back() is not null && Texts().Contains("Projektseite ergänzt", StringComparison.Ordinal) && Descendants(_companyContent).OfType<NativeStreamingMarkdown>().Any()
            && Texts().Contains("website/index.html", StringComparison.Ordinal) && Texts().Contains("website/projekte.html", StringComparison.Ordinal)
            && Texts().Contains("Änderungen", StringComparison.Ordinal) && !Texts().Contains("Warum", StringComparison.Ordinal)
            && !Texts().Contains("Was wurde getan", StringComparison.Ordinal) && !Texts().Contains("Startseite angelegt", StringComparison.Ordinal),
            "Die Seite der Zusammenfassung zeigt nicht Zurück, Text und je Datei eine Kachel.");
        // A background refresh leaves the open page as it is.
        var openDiff = Descendants(_companyContent).OfType<NativeDiffView>().First();
        await RefreshCompanyAsync();
        Require(ReferenceEquals(openDiff, Descendants(_companyContent).OfType<NativeDiffView>().FirstOrDefault()), "Eine Aktualisierung hat die geöffnete Seite neu aufgebaut.");
        await SaveCompanySmokePictureAsync("company-process.png");
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(Back()!)
            .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await UntilAsync(() => Cards().Length == 3 && Back() is null, "Zurück führt nicht zur Liste der Zusammenfassungen.");
        // A step without file changes opens too and says so.
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(Cards()[0])
            .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        await UntilAsync(() => Texts().Contains("Dieser Schritt hat keine Dateien geändert.", StringComparison.Ordinal), "Ein Schritt ohne Dateiänderung zeigt das nicht an.");

        ShowCompanyView(SessionViewKind.CompanySettings);
        await UntilAsync(() => _companyNameBox?.Text == "Smoke Labs", "Die Einstellungen zeigen den Namen nicht.");
        // Both inputs look like the chat composer: its rounded surface, input background and rim, over the full width.
        static Border Surface(TextBox box) => (Border)((FrameworkElement)box.Parent).Parent;
        foreach (var box in new[] { _companyNameBox!, _companyGoalBox! })
        {
            var surface = Surface(box);
            Require(surface.CornerRadius == ComposerSurface.CornerRadius && ReferenceEquals(surface.Background, ComposerSurface.Background)
                && surface.BorderThickness == ComposerSurface.BorderThickness && box.FontSize == Composer.FontSize && box.BorderThickness == Composer.BorderThickness,
                "Ein Eingabefeld der Einstellungen sieht nicht aus wie das Promptfenster.");
            Require(surface.ActualWidth >= _companyScroll!.ActualWidth - _companyScroll.Padding.Left - _companyScroll.Padding.Right - 24,
                $"Ein Eingabefeld nutzt nicht die ganze Breite: {surface.ActualWidth:0} von {_companyScroll.ActualWidth:0}.");
        }
        Require(_companyGoalBox!.AcceptsReturn && !_companyNameBox!.AcceptsReturn && _companySettingsSave is { IsEnabled: false }, "Ziel mehrzeilig, Name einzeilig, Speichern erst nach einer Änderung.");
        // A goal with line breaks, as the text box delivers it (carriage returns), is stored and shown again with its lines.
        _companyNameBox!.Text = "Smoke Werk"; _companyGoalBox.Text = "Neues allgemeines Ziel\r- Punkt eins\r- Punkt zwei";
        // TextChanged arrives after the assignment.
        await UntilAsync(() => _companySettingsSave is { IsEnabled: true } && _companySettingsStatus?.Text == "Nicht gespeichert", "Eine Änderung schaltet Speichern nicht frei.");
        await SaveCompanySmokePictureAsync("company-settings.png");
        // Unsaved text survives a background refresh.
        var typed = _companyGoalBox;
        await RefreshCompanyAsync();
        Require(ReferenceEquals(typed, _companyGoalBox) && _companyGoalBox.Text.Contains("Punkt zwei", StringComparison.Ordinal), "Eine Aktualisierung hat ungespeicherten Text verworfen.");
        Require(await SaveCompanySettingsAsync(), "Die Einstellungen ließen sich nicht speichern.");
        const string savedGoal = "Neues allgemeines Ziel\n- Punkt eins\n- Punkt zwei";
        await UntilAsync(() => S(_companyState, "name") == "Smoke Werk" && S(_companyState, "goal") == savedGoal, "Name oder Ziel mit Zeilenumbrüchen wurden nicht übernommen.");
        for (var attempt = 0; attempt < 100 && !(_companyGoalBox is { } shown && CompanyBoxText(shown) == savedGoal && _companySettingsSave is { IsEnabled: false }
            && _companySettingsStatus?.Text?.StartsWith("Gespeichert", StringComparison.Ordinal) == true); attempt++) await Task.Delay(50, _lifetime.Token);
        Require(_companyGoalBox is { } saved && CompanyBoxText(saved) == savedGoal && _companySettingsSave is { IsEnabled: false } && _companySettingsStatus?.Text?.StartsWith("Gespeichert", StringComparison.Ordinal) == true,
            "Nach dem Speichern zeigt die Seite Ziel oder Hinweis nicht: " + JsonSerializer.Serialize(new { goal = _companyGoalBox?.Text, name = _companyNameBox?.Text,
                save = _companySettingsSave?.IsEnabled, status = _companySettingsStatus?.Text, baseline = new[] { _companySettingsBaseline.Name, _companySettingsBaseline.Goal } }));
        Require((await Companies.BuildRunContextAsync(folder, _lifetime.Token)).Contains("Name: Smoke Werk", StringComparison.Ordinal), "Der nächste Lauf bekäme den alten Namen.");

        ShowChatView(); RenderSessionTabs();
        Require(_activeCompanyView is null && BodyGrid.Visibility == Visibility.Visible && _companyHost.Visibility == Visibility.Collapsed, "Der Chat-Tab zeigt den Chat nicht.");
        Require(Inspector.Visibility == Visibility.Visible && InspectorSections.Children.Count == sidebarSections, "Die Seitenleiste fehlt im Chat-Tab.");
        await SaveCompanySmokePictureAsync("company-chat.png");

        await Companies.ExecuteToolAsync(folder, CompanyTools.Site, Arguments("""{"action":"stop"}"""), _lifetime.Token);
        await NavigateAsync("mode.switch", new { chatMode = "coding" });
        await UntilAsync(() => _mode == "coding", "Der Wechsel zu Codex schlug fehl.");
        Require(_companyTabs.Values.All(tab => tab.Parent is null) && _companyHost.Visibility == Visibility.Collapsed
            && InspectorSections.Children.Count == sidebarSections, "Codex zeigt noch Teile des Modus Unternehmen oder eine andere Seitenleiste.");
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-company-validation.json"),
            JsonSerializer.Serialize(new { passed = true, liquidGlass = App.Current.IsLiquidGlassEnabled, tabs = 4, actions = actions.Length }), _lifetime.Token);
    }

    private async Task SaveCompanySmokePictureAsync(string filename)
    {
        LayoutRoot.UpdateLayout();
        await Task.Delay(150, _lifetime.Token);
        await WaitForNativePreviewFrameAsync();
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(LayoutRoot);
        var pixels = await bitmap.GetPixelsAsync();
        using var file = File.Create(Path.Combine(App.Current.DataDirectory, filename));
        using var stream = file.AsRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
        await encoder.FlushAsync();
    }
}
