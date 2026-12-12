using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Core.Extensions;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>
/// Mode „Unternehmen“: a company belongs to its project folder, the AI's tiles, goals and process log are stored,
/// the folder check reports files the owner added, and the mode offers every Codex tool.
/// </summary>
public sealed class CompanyModeTests
{
    [Fact]
    public async Task CompanySessionsAreStoredAndTheCompanyBelongsToItsFolder()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var folder = Directory.CreateDirectory(Path.Combine(environment.Directory, "Firma")).FullName;
        var session = await chats.CreateSessionAsync("Neue Sitzung", ChatMode.Company);
        await chats.SetCodingWorkspacePathAsync(session.Id, folder, activateCoding: false);
        var stored = await chats.GetSessionAsync(session.Id);
        Assert.Equal(ChatMode.Company, stored!.ChatMode);
        Assert.Contains(await chats.ListSessionGroupsAsync(ChatMode.Company), group => group.WorkspacePath == folder);

        await using var companies = new CompanyService(environment.Get<ICompanyRepository>());
        var company = await companies.EnsureAsync(folder, "Missum Labs", "Ein Labor für lokale AI-Werkzeuge");
        var again = await companies.EnsureAsync(folder + Path.DirectorySeparatorChar);
        Assert.Equal(company.Id, again.Id);
        Assert.Equal("Missum Labs", again.Name);
        var renamed = await companies.UpdateSettingsAsync(folder, "Missum Werk", "Neues Ziel");
        Assert.Equal("Neues Ziel", (await companies.FindAsync(folder))!.Goal);

        // A goal keeps its line breaks, however the text box of the settings separates the lines; a name is one line.
        var formatted = await companies.UpdateSettingsAsync(folder, "Labor\r\nNord", "Erste Zeile\r- Punkt eins\r\n- Punkt zwei\n\nAbsatz  ");
        Assert.Equal("Labor Nord", formatted.Name);
        Assert.Equal("Erste Zeile\n- Punkt eins\n- Punkt zwei\n\nAbsatz", formatted.Goal);
        Assert.Contains("Allgemeines Ziel:\nErste Zeile\n- Punkt eins\n- Punkt zwei\n\nAbsatz\nProjektordner:", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);
        await companies.UpdateSettingsAsync(folder, "Labor", "Eine Zeile");
        Assert.Contains("Allgemeines Ziel: Eine Zeile\n", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);
        Assert.Equal(company.Id, renamed.Id);
        await Assert.ThrowsAsync<ArgumentException>(() => companies.UpdateSettingsAsync(folder, " ", "x"));
    }

    [Fact]
    public async Task FolderCheckReportsWhatChangedSinceTheAiLastSawTheFolder()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var folder = Directory.CreateDirectory(Path.Combine(environment.Directory, "Firma")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "notizen.md"), "alt");
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>());
        await companies.EnsureAsync(folder, "Firma", "Ziel");

        var first = await companies.BuildRunContextAsync(folder);
        Assert.Contains("Erste Prüfung", first, StringComparison.Ordinal);
        Assert.Contains("notizen.md", first, StringComparison.Ordinal);
        Assert.Contains("unverändert", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);

        Directory.CreateDirectory(Path.Combine(folder, "daten"));
        await File.WriteAllTextAsync(Path.Combine(folder, "daten", "kunden.csv"), "a;b");
        await File.WriteAllTextAsync(Path.Combine(folder, "notizen.md"), "neu und länger");
        var check = CompanyService.CheckFolder((await companies.FindAsync(folder))!);
        Assert.Equal(["daten/kunden.csv"], check.Added);
        Assert.Equal(["notizen.md"], check.Changed);
        var context = await companies.BuildRunContextAsync(folder);
        Assert.Contains("neu: daten/kunden.csv", context, StringComparison.Ordinal);
        Assert.False(CompanyService.CheckFolder((await companies.FindAsync(folder))!).HasChanges);
    }

    [Fact]
    public async Task ToolsStoreTilesGoalsAndAProcessEntryWithItsGitDiff()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var folder = Directory.CreateDirectory(Path.Combine(environment.Directory, "Firma")).FullName;
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>());
        await companies.EnsureAsync(folder, "Firma", "Ziel");
        var changes = 0;
        companies.Changed += _ => changes++;

        await companies.ExecuteToolAsync(folder, CompanyTools.Overview, Parse("""
            {"groups":[{"title":"Aktuell","tiles":[
              {"title":"Stand","content":"**Aufbau** läuft","width":9,"height":2,"accent":"success"},
              {"title":"Kennzahl","content":"3 Projekte"}]},
             {"title":"Leer","tiles":[]}]}
            """));
        await companies.ExecuteToolAsync(folder, CompanyTools.Goals, Parse("""
            {"goals":[{"title":"Webseite bauen","status":"aktiv"},{"title":"Zweites Projekt","status":"unbekannt"}]}
            """));
        var state = await companies.BuildStateAsync(folder);
        var group = Assert.Single(state.GetProperty("overview").EnumerateArray());
        Assert.Equal(4, group.GetProperty("tiles")[0].GetProperty("width").GetInt32());
        Assert.Equal(1, group.GetProperty("tiles")[1].GetProperty("height").GetInt32());
        Assert.Equal("offen", state.GetProperty("goals")[1].GetProperty("status").GetString());
        Assert.True(changes >= 2);

        Directory.CreateDirectory(Path.Combine(folder, "website"));
        await File.WriteAllTextAsync(Path.Combine(folder, "website", "index.html"), "<h1>Firma</h1>\n");
        await companies.ExecuteToolAsync(folder, CompanyTools.Log, Parse("""
            {"title":"Startseite angelegt","summary":"index.html erstellt, weil die Webseite das Zentrum ist."}
            """));
        await File.WriteAllTextAsync(Path.Combine(folder, "website", "index.html"), "<h1>Firma</h1>\n<p>Labor</p>\n");
        await companies.ExecuteToolAsync(folder, CompanyTools.Log, Parse("""
            {"title":"Text ergänzt","summary":"Absatz ergänzt, die Beschreibung fehlte."}
            """));

        state = await companies.BuildStateAsync(folder);
        var entries = state.GetProperty("process").EnumerateArray().ToArray();
        Assert.Equal(["Text ergänzt", "Startseite angelegt"], entries.Select(entry => entry.GetProperty("title").GetString()));
        var second = await companies.GetProcessAsync(entries[0].GetProperty("id").GetGuid());
        Assert.Equal(2, second!.Sequence);
        Assert.Equal("Absatz ergänzt, die Beschreibung fehlte.", second.Summary);
        Assert.Equal(second.Summary, entries[0].GetProperty("summary").GetString());
        // The Datenbank tab shows one card per file of the entry.
        var file = Assert.Single(CompanyDiff.Files(second.ChangedFiles, second.Diff));
        Assert.Equal(("website/index.html", "modified", 1, 0), (file.Path, file.Kind, file.Added, file.Removed));
        Assert.StartsWith("--- a/website/index.html\n+++ b/website/index.html\n@@", file.Diff, StringComparison.Ordinal);
        var first = await companies.GetProcessAsync(entries[1].GetProperty("id").GetGuid());
        Assert.Contains(CompanyDiff.Files(first!.ChangedFiles, first.Diff), static change => change is { Path: "website/index.html", Kind: "added", Added: 1 });
        // Each entry shows exactly its own step: the second diff adds the paragraph, not the whole file again.
        Assert.Contains("+<p>Labor</p>", second.Diff, StringComparison.Ordinal);
        Assert.DoesNotContain("+<h1>Firma</h1>", second.Diff, StringComparison.Ordinal);
        Assert.Contains("website/index.html", second.ChangedFiles, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(second.CommitId));

        // A project in which the AI ran "git init" (not one commit yet) does not cost the entry its changes.
        var project = Directory.CreateDirectory(Path.Combine(folder, "Forschung", "Projekt")).FullName;
        await Missum.Core.Coding.CodingWorkspaceGit.EnsureRepositoryAsync(project);
        await File.WriteAllTextAsync(Path.Combine(project, "plan.md"), "Plan\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "website", "index.html"), "<h1>Firma</h1>\n<p>Labor</p>\n<p>Neu</p>\n");
        await companies.ExecuteToolAsync(folder, CompanyTools.Log, Parse("""
            {"title":"Projekt begonnen","summary":"Plan angelegt und Startseite ergänzt."}
            """));
        state = await companies.BuildStateAsync(folder);
        var third = await companies.GetProcessAsync(state.GetProperty("process")[0].GetProperty("id").GetGuid());
        var files = CompanyDiff.Files(third!.ChangedFiles, third.Diff);
        Assert.Equal(["Forschung/Projekt/plan.md", "website/index.html"], files.Select(static change => change.Path).Order(StringComparer.Ordinal));
        Assert.Contains(files, static change => change is { Path: "Forschung/Projekt/plan.md", Kind: "added", Added: 1 });
        Assert.False(string.IsNullOrWhiteSpace(third.CommitId));
        // The next entry again shows only its own step inside that project.
        await File.WriteAllTextAsync(Path.Combine(project, "plan.md"), "Plan\nSchritt\n");
        await companies.ExecuteToolAsync(folder, CompanyTools.Log, Parse("""
            {"title":"Plan erweitert","summary":"Ein Schritt mehr."}
            """));
        state = await companies.BuildStateAsync(folder);
        var fourth = await companies.GetProcessAsync(state.GetProperty("process")[0].GetProperty("id").GetGuid());
        var step = Assert.Single(CompanyDiff.Files(fourth!.ChangedFiles, fourth.Diff));
        Assert.Equal(("Forschung/Projekt/plan.md", "modified", 1, 0), (step.Path, step.Kind, step.Added, step.Removed));
    }

    [Fact]
    public void ARunningCompanyGoesOnAfterEveryRunUntilTheUserStopsIt()
    {
        static TimeSpan? Pause(MessageStatus? outcome, int failures = 0, int seconds = 600) =>
            Missum.App.Services.AssistantCoordinator.CompanyPause(outcome, failures, TimeSpan.FromSeconds(seconds));
        Assert.Equal(TimeSpan.FromSeconds(2), Pause(MessageStatus.Completed));
        Assert.Equal(TimeSpan.FromSeconds(45), Pause(MessageStatus.Completed, seconds: 5));
        // A run picked up again after a restart, or a company waiting between two runs when the app closed.
        Assert.Equal(TimeSpan.FromSeconds(2), Pause(null));
        // A stopped run (closing the app stops it, too) starts nothing by itself and does not end the company.
        Assert.Null(Pause(MessageStatus.Cancelled));
        // Failures are repeated with growing pauses, and only a series of them halts the company.
        Assert.Equal([1, 2, 5, 10], Enumerable.Range(1, 4).Select(count => Pause(MessageStatus.Failed, count)!.Value.TotalMinutes));
        Assert.Equal(TimeSpan.FromMinutes(1), Pause(MessageStatus.Interrupted, 1));
        Assert.Null(Pause(MessageStatus.Failed, Missum.App.Services.AssistantCoordinator.CompanyFailureLimit));
    }

    [Fact]
    public async Task TheWebsiteIsServedOnTheLoopbackAddressOnly()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var folder = Directory.CreateDirectory(Path.Combine(environment.Directory, "Firma")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "website"));
        await File.WriteAllTextAsync(Path.Combine(folder, "website", "index.html"), "<h1>Labor</h1>");
        await File.WriteAllTextAsync(Path.Combine(folder, "geheim.txt"), "nicht Teil der Seite");
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>());

        var started = JsonSerializer.SerializeToElement(await companies.ExecuteToolAsync(folder, CompanyTools.Site, Parse("""{"action":"start","root":"website"}""")));
        var url = started.GetProperty("url").GetString()!;
        Assert.StartsWith("http://127.0.0.1:", url, StringComparison.Ordinal);
        using var http = new HttpClient();
        Assert.Contains("Labor", await http.GetStringAsync(url), StringComparison.Ordinal);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync(url + "fehlt.html")).StatusCode);
        Assert.NotEqual(System.Net.HttpStatusCode.OK, (await http.GetAsync(url + "..%2Fgeheim.txt")).StatusCode);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            companies.ExecuteToolAsync(folder, CompanyTools.Site, Parse("""{"action":"start","root":"../.."}""")));

        await companies.ExecuteToolAsync(folder, CompanyTools.Site, Parse("""{"action":"stop"}"""));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetStringAsync(url));
    }

    [Fact]
    public void TheModeOffersEveryCodexToolAndItsOwnTools()
    {
        var catalog = ExtensionActionCatalog.CreateWithBuiltIns();
        var codex = catalog.GetActions(ExtensionChatMode.Coding).Select(static action => action.ActionId).ToArray();
        var company = catalog.GetActions(ExtensionChatMode.Company).Select(static action => action.ActionId).ToArray();
        // Every Codex tool except self-improvement: a company never changes, sees or builds Missum.
        Assert.Contains(BuiltInActionIds.SelfImprovement, codex);
        Assert.DoesNotContain(BuiltInActionIds.SelfImprovement, company);
        Assert.Equal(codex.Where(static id => id != BuiltInActionIds.SelfImprovement), company);
        Assert.False(catalog.TryGetAction(BuiltInActionIds.SelfImprovement, out var selfImprovement)
            && selfImprovement!.SupportedChatModes.Contains(ExtensionChatMode.Company));
        Assert.Equal(7, CompanyTools.All.Count);
        Assert.All(CompanyTools.All, tool =>
        {
            Assert.StartsWith(CompanyTools.Prefix, tool.ModelToolName, StringComparison.Ordinal);
            // Limits of the gateway for dynamic client tools.
            Assert.InRange(tool.Description.Length, 1, 300);
            Assert.Matches("^[a-z][a-z0-9]*(?:[.-][a-z0-9]+)+$", tool.ModelToolName);
        });
        Assert.Contains(Missum.Skills.SkillCatalog.ForTools([CompanyTools.Log]), skill => skill.Id == "unternehmen");
        Assert.True(AssistantCoordinator.IsCodingAgentSession(ChatMode.Company));
        Assert.Equal(ChatMode.Company, AssistantCoordinator.ParseChatMode("company"));
    }

    [Fact]
    public void AnEntryIsSplitIntoItsFilesForTheDatabaseTab()
    {
        const string diff = """
            diff --git a/alt.txt b/alt.txt
            deleted file mode 100644
            index 9fb9603..0000000
            --- a/alt.txt
            +++ /dev/null
            @@ -1,2 +0,0 @@
            -eins
            -zwei
            diff --git a/mit leer.md b/mit leer.md
            index 1111111..2222222 100644
            --- "a/mit leer.md"\t
            +++ "b/mit leer.md"\t
            @@ -1 +1,2 @@
             Titel
            +--- kein Kopf, sondern eine neue Zeile
            diff --git a/logo.png b/logo.png
            new file mode 100644
            index 0000000..3333333
            Binary files /dev/null and b/logo.png differ
            diff --git a/a.txt b/b.txt
            similarity index 100%
            rename from a.txt
            rename to b.txt
            """;
        var files = CompanyDiff.Files("D\talt.txt\nM\tmit leer.md\nA\tlogo.png\nR100\ta.txt\tb.txt\n?? notiz.md", diff.Replace("\\t", "\t", StringComparison.Ordinal));
        Assert.Equal(["alt.txt", "mit leer.md", "logo.png", "b.txt", "notiz.md"], files.Select(static file => file.Path));
        Assert.Equal(["deleted", "modified", "added", "renamed", "added"], files.Select(static file => file.Kind));
        Assert.Equal([(0, 2), (1, 0), (0, 0), (0, 0), (0, 0)], files.Select(static file => (file.Added, file.Removed)));
        // Only files with hunks carry a diff; it starts at the ---/+++ lines.
        Assert.StartsWith("--- a/alt.txt\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-eins", files[0].Diff, StringComparison.Ordinal);
        Assert.Equal(["", "", ""], files.Skip(2).Select(static file => file.Diff));
        Assert.Empty(CompanyDiff.Files("", ""));
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
