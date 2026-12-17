using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Core.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// Focused smoke of the company's projects in the isolated profile, without a model: the project choice in the
    /// settings (a project of the user is offered, a copy of Missum is not), an own Claude Science project with its
    /// folder and commit, the sidebar groups with the turning ring of a running order, and stopping the company from a
    /// project's fixed session. MISSUM_SMOKE_UI_COMPANYPROJECTS names a working folder; the report and the pictures go
    /// to the data directory.
    /// </summary>
    private async Task VerifyCompanyProjectsSmokeAsync(string root)
    {
        static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("Unternehmensprojekte-Smoke: " + message); }
        async Task UntilAsync(Func<bool> done, string what)
        {
            for (var attempt = 0; attempt < 300 && !done(); attempt++) await Task.Delay(50, _lifetime.Token);
            Require(done(), what);
            LayoutRoot.UpdateLayout();
            await WaitForNativePreviewFrameAsync();
        }
        CheckBox? Choice(string folderName) => Descendants(_companyContent).OfType<CheckBox>()
            .FirstOrDefault(box => AutomationProperties.GetAutomationId(box) == "CompanyProjectChoice_" + folderName);
        StackPanel? Group(string mode) => Descendants(ProjectsPanel).OfType<StackPanel>()
            .FirstOrDefault(panel => AutomationProperties.GetAutomationId(panel) == "CompanyProjects_" + mode);
        Button? Row(CompanyProject project) => Descendants(ProjectsPanel).OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == "CompanyProject_" + project.Id.ToString("N"));
        static ProgressRing RingOf(Button row) => Descendants(row).OfType<ProgressRing>().Single();

        // The running build is locked, and the repository around it is a root of the guard (its git identity covers
        // worktrees): the portable single file runs from an extraction folder, the folder of its executable counts.
        var executable = Environment.ProcessPath!;
        Require(HarnessGuard.Default.IsBlocked(executable), "Der Programmordner der laufenden App ist nicht gesperrt.");
        Require(HarnessGuard.Resolve(Path.GetDirectoryName(executable)!) is { } executableFolder
            && HarnessGuard.Default.Roots.Contains(executableFolder, StringComparer.OrdinalIgnoreCase), "Der Ordner der laufenden EXE ist keine gesperrte Wurzel.");
        var source = HarnessGuard.FindSourceUpwards(Path.GetDirectoryName(executable)!);
        if (source is not null)
            Require(HarnessGuard.Resolve(source) is { } repository && HarnessGuard.Default.Roots.Contains(repository, StringComparer.OrdinalIgnoreCase),
                "Das Repository um die laufende App ist keine Wurzel der Sperre.");

        root = Directory.CreateDirectory(Path.GetFullPath(root)).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Firma")).FullName;
        var userProject = Directory.CreateDirectory(Path.Combine(root, "Nutzerprojekt")).FullName;
        var copy = Directory.CreateDirectory(Path.Combine(root, "Kopie")).FullName;
        Directory.CreateDirectory(Path.Combine(copy, "windows"));
        await File.WriteAllTextAsync(Path.Combine(copy, "windows", "build-ai-stack.ps1"), "# Kopie von Missum\n", _lifetime.Token);
        // Two projects of the user in Codex: an ordinary one and a copy of Missum.
        var chats = App.Current.GetService<IChatRepository>();
        foreach (var project in new[] { userProject, copy })
        {
            var own = await chats.CreateSessionAsync("Eigene Sitzung " + Path.GetFileName(project), ChatMode.Coding, _lifetime.Token);
            await chats.SetCodingWorkspacePathAsync(own.Id, project, activateCoding: false, _lifetime.Token);
        }
        if (App.Current.MainWindow is { } window) { window.AppWindow.Resize(SmokeWindowSize(1440, 920)); window.Activate(); }

        string? error = null;
        if (!await CommandAsync("mode.switch", new { chatMode = CompanyMode }, message => error = message))
            Require(false, "Moduswechsel abgelehnt: " + error);
        await UntilAsync(() => IsCompanyMode, "Der Modus wurde nicht geöffnet.");
        await Companies.UpdateSettingsAsync(folder, "Smoke Labs", "Ein Labor mit Projekten in allen Modi.", _lifetime.Token);
        if (!await CommandAsync("session.projectCreate", new { workspacePath = folder, chatMode = CompanyMode }, message => error = message))
            Require(false, "Projektordner abgelehnt: " + error);
        await UntilAsync(() => _companyWorkspace is not null && _companyState.ValueKind == JsonValueKind.Object, "Das Unternehmen wurde nicht geladen.");

        // Projektauswahl: the user's project is offered unticked, the copy of Missum not at all; a tick releases it
        // only with „Speichern“.
        ShowCompanyView(SessionViewKind.CompanySettings);
        await UntilAsync(() => Choice("Nutzerprojekt") is not null, "Das Projekt des Nutzers fehlt in der Auswahl.");
        Require(Choice("Nutzerprojekt") is { IsChecked: false, IsEnabled: true }, "Das Projekt des Nutzers ist schon angehakt oder gesperrt.");
        Require(Choice("Kopie") is null, "Eine Kopie von Missum wird zur Auswahl angeboten.");
        Choice("Nutzerprojekt")!.IsChecked = true;
        await Task.Delay(600, _lifetime.Token);
        Require(_companySettingsSave is { IsEnabled: true } && _companySettingsStatus?.Text == "Nicht gespeichert"
            && (await Companies.ListProjectsForAsync(folder, _lifetime.Token)).Count == 0, "Ein Haken gibt das Projekt schon vor „Speichern“ frei.");
        Require(await SaveCompanySettingsAsync(), "Die Projektauswahl ließ sich nicht speichern.");
        await UntilAsync(() => _companyProjects.Any(static project => project is { Name: "Nutzerprojekt", Mode: ChatMode.Coding, IsOwned: false })
            && Group("Codex") is not null, "Das freigegebene Projekt erscheint nicht in der Seitenleiste.");
        var released = _companyProjects.Single(static project => project.Name == "Nutzerprojekt");
        Require((await chats.GetSessionAsync(released.SessionId!.Value, _lifetime.Token)) is { Title: "Smoke Labs - Nutzerprojekt", ChatMode: ChatMode.Coding },
            "Die feste Sitzung heißt nicht „Unternehmensname - Projektname“ oder liegt im falschen Modus.");
        await UntilAsync(() => Choice("Nutzerprojekt") is { IsChecked: true, IsEnabled: true }, "Die Freigabe steht nicht in der Auswahl.");
        await SaveCompanySmokePictureAsync("company-projects-settings.png");

        // An own project in Claude Science: its folder in the mode's folder, never empty, committed at once, the
        // publication scaffold present but its renderer outside Git.
        var created = JsonSerializer.SerializeToElement(await Companies.ExecuteToolAsync(folder, CompanyTools.CreateProject,
            JsonSerializer.Deserialize<JsonElement>("""{"modus":"Claude Science","name":"Studie","ziel":"Eine kleine Studie über das Labor."}"""), _lifetime.Token));
        var study = created.GetProperty("ordner").GetString()!;
        Require(string.Equals(study, Path.Combine(folder, "Claude Science", "Studie"), StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(study, "README.md")) && File.Exists(Path.Combine(study, ".gitignore")), "Das eigene Projekt liegt nicht in „Claude Science/Studie“ oder ist leer.");
        Require(!Directory.Exists(Path.Combine(study, ".git")) && !File.Exists(Path.Combine(study, ".git")), "Das eigene Projekt hat ein eigenes Repository bekommen.");
        var status = await GitTextAsync(folder, "status", "--porcelain");
        Require(status.Trim().Length == 0, "Nach dem Anlegen bleiben Änderungen offen: " + status.Trim());
        var tracked = await GitTextAsync(folder, "ls-files");
        Require(tracked.Contains("Claude Science/Studie/README.md", StringComparison.Ordinal) && tracked.Contains("ChatGPT/README.md", StringComparison.Ordinal)
            && !tracked.Contains(".publication-renderer", StringComparison.Ordinal), "Projekt oder Ordnerstruktur fehlen im Commit, oder der Renderer ist mit drin.");
        await UntilAsync(() => Group("ClaudeScience") is not null && _companyProjects.Any(static project => project is { Name: "Studie", IsOwned: true }),
            "Das eigene Projekt erscheint nicht in der Seitenleiste.");
        await LoadCompanyProjectChoicesAsync();
        await UntilAsync(() => Choice("Studie") is { IsChecked: true, IsEnabled: false }, "Das eigene Projekt steht nicht fest angehakt in der Auswahl.");
        var ownProject = _companyProjects.Single(static project => project.Name == "Studie");
        var projectCount = _companyProjects.Count;

        // The sidebar: one group per mode with the mode's icon; the ring turns only for the project whose order runs.
        Require(Row(ownProject) is { } studyRow && Descendants(studyRow).OfType<FontIcon>().Any() && Row(released) is not null,
            "Die Zeilen der Projekte fehlen oder haben kein Modus-Icon.");
        Require(RingOf(Row(ownProject)!) is { IsActive: false, Visibility: Visibility.Collapsed }, "Ohne Lauf dreht sich die Ladeschnecke.");
        UpdateSidebarActivity(JsonSerializer.SerializeToElement(new { runQueue = new { active = new { state = "running", sessionId = ownProject.SessionId } } }));
        Require(RingOf(Row(ownProject)!) is { IsActive: true, Visibility: Visibility.Visible } && RingOf(Row(released)!) is { IsActive: false },
            "Die Ladeschnecke des laufenden Auftrags dreht sich nicht, oder eine andere dreht sich mit.");
        ShowChatView(); RenderSessionTabs();
        await SaveCompanySmokePictureAsync("company-projects-sidebar.png");
        UpdateSidebarActivity(JsonSerializer.SerializeToElement(new { runQueue = new { } }));
        Require(RingOf(Row(ownProject)!) is { IsActive: false }, "Nach dem Lauf dreht sich die Ladeschnecke weiter.");

        // „Lauf stoppen“ in a project's fixed session stops the company as „Unternehmen anhalten“ does.
        await Companies.SetRunningAsync(folder, true, _lifetime.Token);
        ((IInvokeProvider)new ButtonAutomationPeer(Row(ownProject)!).GetPattern(PatternInterface.Invoke)).Invoke();
        await UntilAsync(() => _session == ownProject.SessionId && _mode == "claudescience", "Ein Klick öffnet die feste Sitzung nicht in ihrem Modus.");
        if (!await CommandAsync("chat.cancel", new { sessionId = ownProject.SessionId }, message => error = message))
            Require(false, "Stoppen abgelehnt: " + error);
        var running = true;
        for (var attempt = 0; attempt < 100 && running; attempt++)
        {
            running = (await Companies.FindAsync(folder, _lifetime.Token))?.IsRunning != false;
            if (running) await Task.Delay(50, _lifetime.Token);
        }
        Require(!running, "„Lauf stoppen“ in der festen Sitzung hält das Unternehmen nicht an.");
        await SaveCompanySmokePictureAsync("company-projects-session.png");

        // The right sidebar shows its scroll bar only while the user interacts with it, then hides it again.
        Require(!InspectorScrollIndicatorVisible, "Der Scrollbalken der rechten Seitenleiste ist ohne Interaktion sichtbar.");
        OnInspectorScrollInteraction();
        Require(InspectorScrollIndicatorVisible, "Eine Interaktion blendet den Scrollbalken der rechten Seitenleiste nicht ein.");
        await UntilAsync(() => !InspectorScrollIndicatorVisible, "Der Scrollbalken der rechten Seitenleiste wird nicht wieder ausgeblendet.");

        // Back in the mode „Unternehmen“ (the sidebar of the other mode was drawn without them) the projects are listed again.
        if (!await CommandAsync("mode.switch", new { chatMode = CompanyMode }, message => error = message))
            Require(false, "Rückkehr in den Modus abgelehnt: " + error);
        await UntilAsync(() => IsCompanyMode && _companyWorkspace is not null && Row(ownProject) is not null && Row(released) is not null
            && Group("Codex") is not null && Group("ClaudeScience") is not null, "Nach dem Moduswechsel fehlen die Projekte in der Seitenleiste.");
        await SaveCompanySmokePictureAsync("company-projects-return.png");

        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-company-projects-validation.json"),
            JsonSerializer.Serialize(new { passed = true, liquidGlass = App.Current.IsLiquidGlassEnabled, projects = projectCount,
                repositoryLocked = source is not null, singleFile = !string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                    Path.GetDirectoryName(executable), StringComparison.OrdinalIgnoreCase) }), _lifetime.Token);
    }

    private static async Task<string> GitTextAsync(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.quotepath=false");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Git konnte nicht gestartet werden.");
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }
}
