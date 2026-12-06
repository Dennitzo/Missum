using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Missum.Ai.Contracts;
using Missum.App.Services.Company;
using Missum.Core.Company;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_MANAGEMENT=1: opens the mode „Unternehmensführung“ in an isolated profile, checks the founding
/// view, founds a company in a fresh home folder, approves a Codex and a Science project, lets the real
/// company.layout tool create a view with one module of every building block, then visits the inbox, journal and
/// provenance. Writes native-management-validation.json and PNG captures (dark and light).
/// </summary>
public sealed partial class NativeAssistantPage
{
    private static readonly JsonSerializerOptions ManagementSmokeJson = new() { WriteIndented = true };
    private static readonly string[] CodexMenuTools = ["Websuche", "Dokumente erstellen", "Planmodus", "Computer-Use", "Browser-Use", "Bild erstellen", "Lean"];

    private async Task VerifyManagementSmokeAsync()
    {
        if (App.Current.MainWindow is { } window) window.AppWindow.Resize(SmokeWindowSize(1640, 1000));
        var checks = new Dictionary<string, object?>();
        var report = new Dictionary<string, object?> { ["checks"] = checks };
        var companies = App.Current.GetService<CompanyService>();
        report["companyRoot"] = companies.Directory.Root;
        checks["isolatedRecords"] = companies.Directory.Root.StartsWith(App.Current.DataDirectory, StringComparison.OrdinalIgnoreCase);
        try
        {
            // Founding view in an empty headquarters folder.
            var headquarters = Path.Combine(App.Current.DataDirectory, "SmokeFirma");
            Directory.CreateDirectory(headquarters);
            await NavigateAsync("session.projectCreate", new { workspacePath = headquarters, chatMode = ManagementMode });
            await WaitForLongAsync(() => IsManagementMode && _mgmtHost is { Visibility: Visibility.Visible } && _mgmtView == ManagementFoundingView, 30, "Gründungsansicht erschien nicht");
            checks["foundingTab"] = _mgmtTabButtons.ContainsKey(ManagementFoundingView);
            checks["foundingForm"] = Descendants(_mgmtBody!).OfType<TextBox>().Count() >= 2;
            await Task.Delay(500);
            report["founding"] = await CaptureWindowAsync("management-1-founding.png");

            // Founding creates only the company record; the owner then approves existing projects per mode.
            var ledger = await companies.FoundAsync(new CompanyFounding("Beispiel Werkstatt", "Werkzeuge entwickeln und darüber berichten", headquarters));
            checks["noStructure"] = !Directory.EnumerateFileSystemEntries(headquarters).Any();
            var chats = App.Current.GetService<Missum.Core.Contracts.IChatRepository>();
            var tool = Path.Combine(App.Current.DataDirectory, "SmokeProjekte", "Werkzeug");
            var study = Path.Combine(App.Current.DataDirectory, "SmokeProjekte", "Studie");
            Directory.CreateDirectory(tool);
            Directory.CreateDirectory(study);
            foreach (var (folder, mode) in new[] { (tool, Missum.Core.Models.ChatMode.Coding), (study, Missum.Core.Models.ChatMode.ClaudeScience) })
            {
                var session = await chats.CreateSessionAsync("Eigene Sitzung", mode);
                await chats.SetCodingWorkspacePathAsync(session.Id, folder, false);
            }
            var candidates = await CompanyProjects.CandidatesAsync(chats, CancellationToken.None);
            checks["candidatesListed"] = candidates.Any(item => item.Mode == "codex" && item.Name == "Werkzeug") && candidates.Any(item => item.Mode == "science" && item.Name == "Studie");
            await companies.SetProjectBindingsAsync(ledger,
            [
                new CompanyProjectBinding("codex", tool, "Werkzeug", "voll", true),
                new CompanyProjectBinding("science", study, "Studie", "lesen", true),
            ]);
            var bound = await CompanyProjects.BoundAsync(ledger, CancellationToken.None);
            checks["bindingRights"] = bound.Any(item => item.Title == "Werkzeug" && item.Text("rechte") == "voll" && item.Flag("commit"))
                && bound.Any(item => item.Title == "Studie" && item.Text("rechte") == "lesen" && !item.Flag("commit"));
            _mgmtView = null;
            await ReloadManagementAsync();
            await WaitForLongAsync(() => _mgmtLedger is not null && _mgmtView == ManagementStartView && _mgmtAreas.Count == 2, 30, "Leeres Cockpit oder Projekte fehlen");
            checks["startTab"] = _mgmtTabButtons.ContainsKey(ManagementStartView) && _mgmtTabButtons.ContainsKey(ManagementInboxView) && _mgmtTabButtons.ContainsKey(ManagementJournalView);
            checks["projectsInSidebar"] = Descendants(ProjectsPanel).OfType<TextBlock>().Any(text => text.Text == "Claude Science") && Descendants(ProjectsPanel).OfType<TextBlock>().Any(text => text.Text == "Codex");
            // Every approved project has a spinner slot for an active AI run; the „Commits“ chip is gone.
            checks["areaRingsWithoutCommitsChip"] = _mgmtAreaRings.Count == 2 && !Descendants(ProjectsPanel).OfType<TextBlock>().Any(text => text.Text is "Commits" or "nur lesen");
            // Every approved (non-Meetings) project gets its company session „Firma · Projekt“ right after the approval.
            var codexSessions = await chats.ListSessionsAsync(Missum.Core.Models.ChatMode.Coding, cancellationToken: CancellationToken.None);
            var scienceSessions = await chats.ListSessionsAsync(Missum.Core.Models.ChatMode.ClaudeScience, cancellationToken: CancellationToken.None);
            checks["projectSessions"] = codexSessions.Any(item => item.Title == "Beispiel Werkstatt · Werkzeug" && string.Equals(item.CodingWorkspacePath, tool, StringComparison.OrdinalIgnoreCase))
                && scienceSessions.Any(item => item.Title == "Beispiel Werkstatt · Studie" && string.Equals(item.CodingWorkspacePath, study, StringComparison.OrdinalIgnoreCase));
            // The operation card sits directly below the mode title, with start/stop only (no emergency stop).
            checks["operationCard"] = Descendants(ManagementOperationHost).OfType<Button>().Any(button => button.Content is string text && text == NativeText.Get("Betrieb starten"))
                && !Descendants(Sidebar).OfType<Button>().Any(button => button.Content is string text && text == "Notbremse");
            // Mode „Unternehmen“; the start button sits centred in the operation card; no right sidebar in the cockpit.
            checks["modeTitle"] = ManagementTitle == "Unternehmen" && ModeLabel.Text == NativeText.Get("Unternehmen");
            checks["operationButtonCentred"] = Descendants(ManagementOperationHost).OfType<StackPanel>()
                .Any(panel => panel.HorizontalAlignment == HorizontalAlignment.Center && panel.Children.OfType<Button>().Any());
            checks["noInspectorInCockpit"] = ManagementCockpitVisible && Inspector.Visibility == Visibility.Collapsed && InspectorColumn.Width.Value == 0;
            await Task.Delay(500);
            report["empty"] = await CaptureWindowAsync("management-2-empty-cockpit.png");

            // The model builds the cockpit through company.layout: one module of every building block.
            var executor = App.Current.GetService<CompanyToolExecutor>();
            var descriptor = companies.Directory.List().Single(item => item.Id == ledger.CompanyId);
            var context = new CompanySessionContext(ledger, descriptor, true, null, null, "Geschäftsführung", await CompanyService.AreasAsync(ledger), false);
            var call = 0;
            async Task<string> Layout(object arguments)
            {
                var proposal = new ToolProposal("smoke-" + (++call).ToString(CultureInfo.InvariantCulture), "smoke-run", CompanyToolNames.Layout,
                    JsonSerializer.SerializeToElement(arguments), CompanyToolNames.RiskOf(CompanyToolNames.Layout), "Smoke", DateTimeOffset.UtcNow.AddMinutes(5));
                var result = await executor.ExecuteAsync(context, proposal, "smoke-model", headquarters, CancellationToken.None);
                if (result.Status != "completed") throw new InvalidOperationException("company.layout lehnte ab: " + result.Result.GetRawText());
                return result.Result.GetProperty("id").GetString()!;
            }
            var areas = """{"quelle":"bereich","sortierung":"titel","limit":8}""";
            var areaCount = """{"quelle":"bereich","mass":"anzahl"}""";
            var byGroup = """{"quelle":"bereich","gruppe":"gruppe","mass":"anzahl","sortierung":"gruppe"}""";
            var journal = """{"quelle":"journal","sortierung":"-seq","limit":6}""";
            var view = await Layout(new { aktion = "anlegen", ziel = "ansicht", titel = "Übersicht", zweck = "Stand der Firma auf einen Blick.", symbol = "tacho", position = 1 });
            var metric = await Layout(new { aktion = "anlegen", ziel = "kennzahl", titel = "Bereiche", zweck = "Zahl der aktiven Bereiche.", abfrage = areaCount, einheit = "Bereiche", richtung = "hoch" });
            var modules = new List<object>
            {
                new { typ = "text", titel = "Auftrag", inhalt = "Werkzeuge entwickeln und darüber berichten.", spalten = 6 },
                new { typ = "kennzahl", titel = "Bereiche", kennzahl = metric, spalten = 3 },
                new { typ = "kennzahlreihe", titel = "Bereiche je Gruppe", datenquelle = byGroup, spalten = 3 },
                new { typ = "liste", titel = "Bereiche", datenquelle = areas, spalten = 4 },
                new { typ = "tabelle", titel = "Bereichstabelle", datenquelle = areas, darstellung = """{"felder":["titel","gruppe","modus"]}""", spalten = 8 },
                new { typ = "karten", titel = "Bereichskarten", datenquelle = areas, darstellung = """{"untertitel_feld":"gruppe","chip_feld":"modus"}""", spalten = 12 },
                new { typ = "fortschritt", titel = "Ausbau", datenquelle = areaCount, darstellung = """{"ziel":5,"einheit":"Bereiche"}""", spalten = 4 },
                new { typ = "status", titel = "Bereichsstatus", datenquelle = areas, darstellung = """{"farbe":"gut"}""", spalten = 4 },
                new { typ = "zeitleiste", titel = "Journal", datenquelle = journal, spalten = 4 },
                new { typ = "diagramm", titel = "Bereiche im Verlauf", kennzahl = metric, spalten = 6 },
                new { typ = "herkunft", titel = "Herkunft der Firma", objekt = "FIRMA", spalten = 6 },
                new { typ = "aktionen", titel = "Schnellzugriff", darstellung = """{"aktionen":["herkunft","webseite_oeffnen"]}""", spalten = 12 },
            };
            var position = 0;
            var moduleIds = new List<string>();
            foreach (var module in modules)
            {
                var node = JsonSerializer.SerializeToNode(module)!.AsObject();
                node["aktion"] = "anlegen";
                node["ziel"] = "modul";
                node["ansicht"] = view;
                node["zweck"] = "Smoke: Bausteintyp " + node["typ"];
                node["position"] = position += 10;
                moduleIds.Add(await Layout(node));
            }
            checks["everyPrimitive"] = CompanyLayout.Primitives.All(primitive => modules.Any(module => JsonSerializer.SerializeToNode(module)!["typ"]!.GetValue<string>() == primitive));
            await ledger.RecordMetricValueAsync(metric, DateOnly.FromDateTime(DateTime.Now).AddDays(-2), 1);
            await ledger.RecordMetricValueAsync(metric, DateOnly.FromDateTime(DateTime.Now).AddDays(-1), 2);

            _mgmtView = view;
            await ReloadManagementAsync();
            await WaitForLongAsync(() => _mgmtView == view && !Descendants(_mgmtBody!).OfType<ContentControl>().Any(control => control.Content is ProgressRing), 30, "Module wurden nicht gefüllt");
            var failures = Descendants(_mgmtBody!).OfType<TextBlock>().Where(text => text.Text.StartsWith("Nicht darstellbar", StringComparison.Ordinal)).Select(text => text.Text).ToList();
            report["moduleFailures"] = failures;
            checks["modulesRendered"] = failures.Count == 0;
            checks["viewTab"] = _mgmtTabButtons.ContainsKey(view);
            // The operation status stays on top; in „Übersicht“ the session card follows right below it.
            checks["liveCardFirst"] = _liveCard is not null && _mgmtBody!.Children.Count > 1 && ReferenceEquals(_mgmtBody.Children[1], _liveCard);
            var toolArea = bound.Single(item => item.Title == "Werkzeug").Id;
            var toolSession = codexSessions.Single(item => item.Title == "Beispiel Werkstatt · Werkzeug").Id;
            var liveMessage = new Missum.Core.Models.ChatMessage(Guid.NewGuid(), toolSession, Missum.Core.Models.ChatRole.Assistant, string.Empty,
                Missum.Core.Models.MessageStatus.Streaming, DateTimeOffset.Now, DateTimeOffset.Now);
            OnLiveUpdate(new Services.MissumAiAssistantUpdate(Services.MissumAiAssistantUpdateKind.Started, liveMessage));
            OnLiveUpdate(new Services.MissumAiAssistantUpdate(Services.MissumAiAssistantUpdateKind.Delta, liveMessage with
            {
                Content = "Live-Smoke: Ich prüfe die **Bereiche** der Werkstatt.",
                ToolSteps = [new Missum.Core.Models.AssistantToolStep("smoke-step", "coding.read", "completed", "Ich lese „README.md“.")],
            }));
            await WaitForLongAsync(() => _mgmtAreaRings.GetValueOrDefault(toolArea)?.IsActive == true
                && Descendants(_liveCard!).OfType<TextBlock>().Any(text => text.Text.Contains("Live-Smoke", StringComparison.Ordinal)), 30, "Sitzungskarte oder Ladekreis zeigten den Lauf nicht");
            await Task.Delay(800);
            // Only the title „Sitzung“ and the course in the chat's own controls, five lines high.
            checks["liveCardLikeChat"] = _liveTitle?.Text == NativeText.Get("Sitzung")
                && Descendants(_liveCard!).OfType<Missum.App.Controls.NativeStreamingMarkdown>().Any()
                && Descendants(_liveCard!).OfType<ToolStepView>().Any()
                && Descendants(_liveCard!).OfType<ScrollViewer>().Any(scroll => Math.Abs(scroll.Height - 5 * Missum.App.Controls.NativeStreamingMarkdown.BodyLineHeight) < 0.5)
                && !Descendants(_liveCard!).OfType<TextBlock>().Any(text => text.Text.StartsWith("Live ·", StringComparison.Ordinal) || text.Text.Contains("arbeitet …", StringComparison.Ordinal));
            checks["areaRingActive"] = _mgmtAreaRings[toolArea].IsActive && _mgmtAreaRings.Where(pair => pair.Key != toolArea).All(pair => !pair.Value.IsActive);
            report["live"] = await CaptureWindowAsync("management-3a-live.png");
            OnLiveUpdate(new Services.MissumAiAssistantUpdate(Services.MissumAiAssistantUpdateKind.Completed, liveMessage with { Status = Missum.Core.Models.MessageStatus.Completed }));
            await WaitForLongAsync(() => _mgmtAreaRings.Values.All(ring => !ring.IsActive), 30, "Ladekreis blieb nach dem Lauf aktiv");
            checks["areaRingStops"] = true;
            // Opened during a run or after a restart: the card shows the session's stored state at once.
            await chats.AddMessageAsync(toolSession, Missum.Core.Models.ChatRole.Assistant, "Gespeicherter Stand: Kapitel 22 wird geprüft.", Missum.Core.Models.MessageStatus.Streaming);
            _liveMessage = null;
            await LoadLiveMessageAsync(toolSession);
            await WaitForLongAsync(() => Descendants(_liveCard!).OfType<TextBlock>().Any(text => text.Text.Contains("Gespeicherter Stand", StringComparison.Ordinal))
                || Descendants(_liveCard!).OfType<RichTextBlock>().Any(), 30, "Sitzungskarte zeigte den gespeicherten Stand nicht");
            checks["liveCardLoadsStoredState"] = _liveMessage?.Content.Contains("Gespeicherter Stand", StringComparison.Ordinal) == true;
            await Task.Delay(700);
            report["cockpitDark"] = await CaptureWindowAsync("management-3-cockpit-dark.png");
            App.Current.ApplyTheme(Missum.Core.Models.AppTheme.Light);
            await Task.Delay(1500);
            report["cockpitLight"] = await CaptureWindowAsync("management-4-cockpit-light.png");
            App.Current.ApplyTheme(Missum.Core.Models.AppTheme.Dark);
            await Task.Delay(800);

            // Owner adjustments bind the model: a hidden module disappears and may not come back under its title.
            await companies.SetOwnerFlagAsync(ledger, moduleIds[0], "inhaber_ausgeblendet", true);
            var blocked = false;
            try { await Layout(new { aktion = "anlegen", ziel = "modul", ansicht = view, typ = "text", titel = "Auftrag", inhalt = "x", zweck = "Smoke" }); }
            catch (InvalidOperationException) { blocked = true; }
            checks["hiddenStaysHidden"] = blocked;

            // Inbox with an open request and a finding; journal with an intact chain; provenance of a module.
            await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Anfrage, "Neue Sparte „Werkzeuge“?", new JsonObject
            {
                ["art"] = "frage", ["gegenstand"] = "Soll die Werkstatt eine eigene Sparte für Werkzeuge bekommen?",
            }), CompanyActor.ModelRole("Geschäftsführung", "smoke-run", null, "smoke-model"));
            await CompanySitePipeline.RecordFindingAsync(ledger, null, "smoke", "Beispielbefund aus dem Smoke.", CancellationToken.None);
            SelectManagementView(ManagementInboxView);
            // Findings are handled by the management and Weisungen come from the session window: neither is in the inbox.
            await WaitForLongAsync(() => _mgmtView == ManagementInboxView && _mgmtInboxCount == 1
                && Descendants(_mgmtBody!).OfType<TextBlock>().Any(text => text.Text.Contains("Werkzeuge", StringComparison.Ordinal)), 30, "Posteingang zeigte die Anfrage nicht");
            await Task.Delay(700);
            checks["inboxTitle"] = _mgmtTabButtons[ManagementInboxView].Content is StackPanel inboxContent
                && inboxContent.Children.OfType<TextBlock>().Any(text => text.Text == "Posteingang (1)");
            checks["inboxWithoutFindingsAndDirectiveBox"] = !Descendants(_mgmtBody!).OfType<TextBlock>()
                .Any(text => text.Text.Contains("Beispielbefund", StringComparison.Ordinal) || text.Text == "Weisung an die Geschäftsführung");
            report["inbox"] = await CaptureWindowAsync("management-5-inbox.png");

            SelectManagementView(ManagementJournalView);
            await WaitForLongAsync(() => _mgmtView == ManagementJournalView && Descendants(_mgmtBody!).OfType<TextBlock>().Any(text => text.Text.Contains("Kette", StringComparison.Ordinal)), 30, "Journal erschien nicht");
            // A background reload only adds the new entries on top; the existing lines stay as they are.
            var journalList = _mgmtJournalList;
            var oldTop = journalList?.Children.FirstOrDefault();
            await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Anfrage, "Journal-Smoke", new JsonObject
            {
                ["art"] = "frage", ["gegenstand"] = "Neuer Eintrag während das Journal offen ist.",
            }), CompanyActor.ModelRole("Geschäftsführung", "smoke-run", null, "smoke-model"));
            await ReloadManagementAsync(keepScroll: true);
            checks["journalIncremental"] = journalList is not null && oldTop is not null && ReferenceEquals(_mgmtJournalList, journalList)
                && journalList.Children.IndexOf(oldTop) >= 1
                && Descendants((FrameworkElement)journalList.Children[0]).OfType<TextBlock>().Any(text => text.Text.Contains("Journal-Smoke", StringComparison.Ordinal));
            var chain = await ledger.VerifyChainAsync();
            checks["chainIntact"] = chain.Intact;
            report["journalEntries"] = chain.Entries;
            await Task.Delay(500);
            report["journal"] = await CaptureWindowAsync("management-6-journal.png");

            // The prompt's tool menu offers the Codex tools in a management session.
            var toolsMenu = ShowComposerTools();
            try
            {
                await Task.Delay(400);
                var names = ((StackPanel)((ScrollViewer)toolsMenu.Content).Content).Children.OfType<Button>()
                    .Select(static button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button)).ToList();
                report["toolMenu"] = names;
                checks["toolMenuLikeCodex"] = CodexMenuTools.All(names.Contains)
                    && !names.Contains("Selbstverbesserung");
            }
            finally { toolsMenu.Hide(); }

            // Fixed settings tab: founding choices are shown and a change is saved as an owner decision.
            SelectManagementView(ManagementSettingsView);
            await WaitForLongAsync(() => _mgmtView == ManagementSettingsView && Descendants(_mgmtBody!).OfType<NumberBox>().Count() == 4, 30, "Einstellungen erschienen nicht");
            checks["settingsTab"] = _mgmtTabButtons.ContainsKey(ManagementSettingsView);
            checks["settingsShowPurpose"] = Descendants(_mgmtBody!).OfType<TextBox>().Any(box => box.Text == "Werkzeuge entwickeln und darüber berichten");
            checks["settingsProjects"] = Descendants(_mgmtBody!).OfType<TextBlock>().Any(text => text.Text == NativeText.Get("Projekte der Firma"))
                && Descendants(_mgmtBody!).OfType<CheckBox>().Count(box => box.IsChecked == true && box.Content is StackPanel) == 2;
            var saved = await companies.UpdateSettingsAsync(ledger, CompanyService.SettingsOf((await ledger.GetAsync("FIRMA"))!) with { Autonomy = 2, ContentLicense = "CC0 1.0" });
            checks["settingsSaved"] = saved.Contains("Autonomiestufe") && saved.Any(item => item.StartsWith("Geschäftsordnung v", StringComparison.Ordinal));
            _mgmtSettingsNotice = "Geändert: " + string.Join(", ", saved) + ".";
            await ReloadManagementAsync();
            await WaitForLongAsync(() => Descendants(_mgmtBody!).OfType<ComboBox>().Any(box => box.SelectedIndex == 2 && box.Items.Count == 3), 30, "Neue Autonomiestufe erschien nicht");
            await Task.Delay(500);
            report["settings"] = await CaptureWindowAsync("management-6b-settings.png");

            SelectManagementView(ManagementObjectPrefix + moduleIds[1]);
            await WaitForLongAsync(() => _mgmtView == ManagementObjectPrefix + moduleIds[1] && _mgmtTabButtons.ContainsKey(_mgmtView), 30, "Herkunft erschien nicht");
            await Task.Delay(500);
            report["provenance"] = await CaptureWindowAsync("management-7-provenance.png");
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-management-validation.json"), JsonSerializer.Serialize(report, ManagementSmokeJson));
        }
        if (checks.Any(pair => pair.Value is false))
            throw new InvalidOperationException("Unternehmen check failed: " + JsonSerializer.Serialize(checks));
    }
}
