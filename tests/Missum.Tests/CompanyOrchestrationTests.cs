using System.Diagnostics;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Coding;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Core.Security;

namespace Missum.Tests;

/// <summary>
/// „Unternehmen“ as orchestrator: released and own projects with exactly one fixed session each, orders queued in those
/// sessions, the owner's priority and „anhalten“, the company's folder layout in Git, and the Missum lock for the
/// project choice, the company's tools and the memory search, while the user's own sessions keep working.
/// </summary>
public sealed class CompanyOrchestrationTests
{
    [Fact]
    public async Task ChangedSettingsAreSavedRecordedInTheProcessAndWordedForTheRunThatWorksForTheCompany()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        var (app, _) = await UserProjectAsync(environment, chats, "App", ChatMode.Coding);
        var company = await companies.EnsureAsync(folder, "Labor", "Altes Ziel");
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(), environment.Get<IContextAssembler>(),
            environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
            environment.Get<IConversationSnapshotRepository>(), null, settings,
            new RecentActivityService(settings, new Missum.App.ViewModels.ShellViewModel(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RecentActivityService>.Instance),
            companies: companies);
        var events = new List<(string Type, JsonElement Data)>();
        Task Record(string type, object payload, string? requestId) { events.Add((type, JsonSerializer.SerializeToElement(payload))); return Task.CompletedTask; }

        Assert.True(AssistantProtocol.IsIncomingTypeAllowed("company.settings"));
        Assert.True(AssistantProtocol.IsOutgoingTypeAllowed("company.settingsApplied"));
        await coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "company.settings", Guid.NewGuid().ToString("N"),
            JsonSerializer.SerializeToElement(new { workspace = folder, name = "Labor", goal = "Neues Ziel:\n- Seite\n- Artikel" })), Record, CancellationToken.None);

        Assert.Equal("Neues Ziel:\n- Seite\n- Artikel", (await companies.FindAsync(folder))!.Goal);
        var applied = Assert.Single(events, static item => item.Type == "company.settingsApplied").Data;
        Assert.True(applied.GetProperty("changed").GetBoolean());
        // No run works for the company: nothing is handed on, the next run reads the new goal from its context.
        Assert.False(applied.GetProperty("delivered").GetBoolean());
        Assert.Contains("Neues Ziel:", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);
        // The change is seen in the process log.
        var entry = Assert.Single(await environment.Get<ICompanyRepository>().ListProcessAsync(company.Id));
        Assert.Contains("Neues Ziel:", entry.Summary, StringComparison.Ordinal);
        Assert.Equal("Einstellungen geändert", entry.Title);
        // A project tick changes nothing until it is saved with the settings; then it is released and recorded.
        Assert.Empty(await companies.ListProjectsForAsync(folder));
        await coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "company.settings", Guid.NewGuid().ToString("N"),
            JsonSerializer.SerializeToElement(new { workspace = folder, name = "Labor", goal = "Neues Ziel:\n- Seite\n- Artikel",
                projects = new[] { new { mode = "Coding", path = app, approved = true } } })), Record, CancellationToken.None);
        Assert.Equal("App", Assert.Single(await companies.ListProjectsForAsync(folder)).Name);
        var logged = await environment.Get<ICompanyRepository>().ListProcessAsync(company.Id);
        Assert.Equal(2, logged.Count);
        Assert.Contains("freigegeben: Codex „App“", logged[0].Summary, StringComparison.Ordinal);
        // Saving the same settings again records nothing new.
        await coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "company.settings", Guid.NewGuid().ToString("N"),
            JsonSerializer.SerializeToElement(new { workspace = folder, name = "Labor", goal = "Neues Ziel:\n- Seite\n- Artikel" })), Record, CancellationToken.None);
        Assert.Equal(2, (await environment.Get<ICompanyRepository>().ListProcessAsync(company.Id)).Count);

        // The prompt a running run receives: the company's own run reviews its goals, a project run its order.
        var saved = (await companies.FindAsync(folder))!;
        Assert.Contains("company.goals", CompanyService.SettingsChangedPrompt(saved, null), StringComparison.Ordinal);
        var project = new CompanyProject(Guid.NewGuid(), saved.Id, ChatMode.Coding, folder, "Webseite", true, false, null, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var projectPrompt = CompanyService.SettingsChangedPrompt(saved, project);
        Assert.Contains("„Labor“", projectPrompt, StringComparison.Ordinal);
        Assert.Contains("- Artikel", projectPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheWebsiteCanBeHostedFromAReleasedProjectOutsideTheCompanyFolder()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        var (app, _) = await UserProjectAsync(environment, chats, "App", ChatMode.Coding);
        Directory.CreateDirectory(Path.Combine(app, "site"));
        await File.WriteAllTextAsync(Path.Combine(app, "site", "index.html"), "<h1>Außen</h1>");
        await companies.EnsureAsync(folder, "Labor", "Ziel");
        Assert.False(app.StartsWith(folder, StringComparison.OrdinalIgnoreCase));

        // Not released yet: the folder is refused with a hint how to name it once it is.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => companies.ExecuteToolAsync(folder, CompanyTools.Site,
            JsonSerializer.SerializeToElement(new { action = "start", root = Path.Combine(app, "site") })));

        await companies.SaveProjectChoicesAsync(folder, [(ChatMode.Coding, app, true)]);
        using var http = new HttpClient();
        // As an absolute path and as „Projektname/Unterordner“.
        foreach (var root in new[] { Path.Combine(app, "site"), "App/site" })
        {
            var started = JsonSerializer.SerializeToElement(await companies.ExecuteToolAsync(folder, CompanyTools.Site,
                JsonSerializer.SerializeToElement(new { action = "start", root })));
            Assert.Equal("App/site", started.GetProperty("root").GetString());
            Assert.Contains("Außen", await http.GetStringAsync(started.GetProperty("url").GetString()), StringComparison.Ordinal);
        }
        // Leaving the project through its name stays refused.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => companies.ExecuteToolAsync(folder, CompanyTools.Site,
            JsonSerializer.SerializeToElement(new { action = "start", root = "App/../.." })));
        await companies.ExecuteToolAsync(folder, CompanyTools.Site, JsonSerializer.SerializeToElement(new { action = "stop" }));
    }

    [Fact]
    public async Task AReleasedProjectHasExactlyOneFixedSessionThatFollowsTheCompanyName()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        var (research, ownResearchSession) = await UserProjectAsync(environment, chats, "Recherche", ChatMode.General);
        var (app, _) = await UserProjectAsync(environment, chats, "App", ChatMode.Coding);
        await companies.EnsureAsync(folder, "Labor", "Ziel");

        var choices = await companies.ListProjectChoicesAsync(folder);
        Assert.Contains(choices, choice => choice is { Mode: ChatMode.General, Name: "Recherche", IsApproved: false, IsOwned: false });
        Assert.Contains(choices, choice => choice is { Mode: ChatMode.Coding, Name: "App" } && SamePath(choice.WorkspacePath, app));
        Assert.DoesNotContain(choices, choice => SamePath(choice.WorkspacePath, folder));

        // Releasing twice keeps one record and one session.
        await companies.SaveProjectChoicesAsync(folder, [(ChatMode.General, research, true)]);
        await companies.SaveProjectChoicesAsync(folder, [(ChatMode.General, research, true)]);
        var project = Assert.Single(await companies.ListProjectsForAsync(folder));
        var session = Assert.Single(await chats.ListSessionsAsync(ChatMode.General), static item => item.Title == "Labor - Recherche");
        Assert.Equal(project.SessionId, session.Id);
        Assert.True(SamePath(session.CodingWorkspacePath!, research));
        Assert.True(await companies.IsFixedSessionAsync(session.Id));
        Assert.False((await companies.FindScopeAsync(session.Id))!.IsOrchestrator);
        // The user's own session in the same project does not belong to the company.
        Assert.Null(await companies.FindScopeAsync(ownResearchSession));
        Assert.False(await companies.IsFixedSessionAsync(ownResearchSession));
        Assert.Contains(await companies.ListProjectChoicesAsync(folder), static choice => choice is { Name: "Recherche", IsApproved: true });

        // Renaming the company renames its fixed sessions.
        await companies.UpdateSettingsAsync(folder, "Werk", "Ziel");
        Assert.Equal("Werk - Recherche", (await chats.GetSessionAsync(session.Id))!.Title);

        // A deleted fixed session comes back exactly once.
        await chats.DeleteSessionAsync(session.Id);
        var recreated = await companies.EnsureProjectSessionForAsync(folder, project.Id);
        Assert.NotEqual(session.Id, recreated);
        Assert.Equal(recreated, await companies.EnsureProjectSessionForAsync(folder, project.Id));
        Assert.Single(await chats.ListSessionsAsync(ChatMode.General), static item => item.Title == "Werk - Recherche");

        // Withdrawn, the company cannot order anything there any more; the session stays the user's.
        await companies.SaveProjectChoicesAsync(folder, [(ChatMode.General, research, false)]);
        Assert.Empty(await companies.ListProjectsForAsync(folder));
        await Assert.ThrowsAsync<InvalidOperationException>(() => companies.EnsureProjectSessionForAsync(folder, project.Id));
        Assert.NotNull(await chats.GetSessionAsync(recreated));
    }

    [Fact]
    public async Task FoldersTheOwnerAddsByHandBecomeProjectsWithTheirFixedSession()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        await companies.EnsureAsync(folder, "Labor", "Ziel");
        // The first run restores the layout; the owner then adds folders by hand.
        await companies.BuildRunContextAsync(folder);
        Directory.CreateDirectory(Path.Combine(folder, "Codex", "Handarbeit"));
        await File.WriteAllTextAsync(Path.Combine(folder, "Codex", "Handarbeit", "main.py"), "print(1)\n");
        Directory.CreateDirectory(Path.Combine(folder, "Claude Science", "Messreihe"));
        Directory.CreateDirectory(Path.Combine(folder, "Codex", ".git-kopie"));
        Directory.CreateDirectory(Path.Combine(folder, "Codex", "node_modules"));
        Directory.CreateDirectory(Path.Combine(folder, "Sonstiges", "KeinProjekt"));

        // The tabs take them over, and looking again changes nothing.
        await companies.BuildStateAsync(folder);
        await companies.BuildStateAsync(folder);
        var projects = await companies.ListProjectsForAsync(folder);
        Assert.Equal(2, projects.Count);
        var manual = Assert.Single(projects, static project => project is { Mode: ChatMode.Coding, Name: "Handarbeit", IsOwned: true });
        Assert.Single(projects, static project => project is { Mode: ChatMode.ClaudeScience, Name: "Messreihe", IsOwned: true });
        var session = Assert.Single(await chats.ListSessionsAsync(ChatMode.Coding), static item => item.Title == "Labor - Handarbeit");
        Assert.Equal(manual.SessionId, session.Id);
        Assert.True(SamePath(session.CodingWorkspacePath!, Path.Combine(folder, "Codex", "Handarbeit")));
        Assert.True(await companies.IsFixedSessionAsync(session.Id));
        Assert.Single(await chats.ListSessionsAsync(ChatMode.ClaudeScience), static item => item.Title == "Labor - Messreihe");
        // Nothing of the owner's content was touched, and the next run names the project.
        Assert.Equal("print(1)\n", await File.ReadAllTextAsync(Path.Combine(folder, "Codex", "Handarbeit", "main.py")));
        Assert.Contains("Handarbeit", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);
        // A project the company creates itself is not taken over a second time.
        var own = await companies.CreateOwnProjectAsync((await companies.FindAsync(folder))!, ChatMode.General, "Recherche", "Ziel");
        await companies.BuildStateAsync(folder);
        Assert.Single(await companies.ListProjectsForAsync(folder), project => project.Id == own.Id);
        Assert.Equal(3, (await companies.ListProjectsForAsync(folder)).Count);
    }

    [Fact]
    public async Task AKnownProjectMovedIntoAModeFolderStaysOneProjectWithItsSession()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        await companies.EnsureAsync(folder, "Labor", "Ziel");
        await companies.BuildRunContextAsync(folder);
        // Two released projects of the owner, both outside the mode folders, one with history in its session.
        var site = Directory.CreateDirectory(Path.Combine(folder, "Webseite", "Domain")).FullName;
        var study = Directory.CreateDirectory(Path.Combine(folder, "Forschung", "Studie")).FullName;
        await companies.SaveProjectChoicesAsync(folder, [(ChatMode.Coding, site, true), (ChatMode.ClaudeScience, study, true)]);
        var before = await companies.ListProjectsForAsync(folder);
        var siteSession = before.Single(static project => project.Name == "Domain").SessionId!.Value;
        await chats.AddMessageAsync(siteSession, ChatRole.Assistant, "Stand der Webseite.", MessageStatus.Completed);

        // Moved by hand: the known record follows its folder, nothing is created twice.
        Directory.Move(site, Path.Combine(folder, "Codex", "Domain"));
        await companies.BuildStateAsync(folder);
        var moved = Assert.Single(await companies.ListProjectsForAsync(folder), static project => project.Name == "Domain");
        Assert.Equal(siteSession, moved.SessionId);
        Assert.True(moved.IsOwned);
        Assert.True(SamePath(moved.WorkspacePath, Path.Combine(folder, "Codex", "Domain")));
        Assert.True(SamePath((await chats.GetSessionAsync(siteSession))!.CodingWorkspacePath!, moved.WorkspacePath));
        Assert.Single(await chats.ListSessionsAsync(ChatMode.Coding), static item => item.Title == "Labor - Domain");

        // The state older versions left behind: the copy in the mode folder was taken over as a second project
        // while the old folder still existed. Once the old folder is gone, the two become one again.
        Directory.CreateDirectory(Path.Combine(folder, "Claude Science", "Studie"));
        await companies.BuildStateAsync(folder);
        Assert.Equal(2, (await companies.ListProjectsForAsync(folder)).Count(static project => project.Name == "Studie"));
        Directory.Delete(study, recursive: true);
        await companies.BuildStateAsync(folder);
        await companies.BuildStateAsync(folder);
        var merged = Assert.Single(await companies.ListProjectsForAsync(folder), static project => project.Name == "Studie");
        Assert.True(SamePath(merged.WorkspacePath, Path.Combine(folder, "Claude Science", "Studie")));
        var studySession = Assert.Single(await chats.ListSessionsAsync(ChatMode.ClaudeScience), static item => item.Title == "Labor - Studie");
        Assert.Equal(merged.SessionId, studySession.Id);
        Assert.True(await companies.IsFixedSessionAsync(studySession.Id));
        Assert.Equal(2, (await companies.ListProjectsForAsync(folder)).Count);
    }

    [Fact]
    public async Task OrdersRunInTheFixedSessionAndTheirResultsComeBackWithTheNextBlock()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        await companies.EnsureAsync(folder, "Labor", "Eine Webseite für das Labor");
        var delegated = new List<CompanyDelegation>();
        companies.Delegator = (delegation, _) =>
        {
            delegated.Add(delegation);
            return Task.FromResult<object>(new { position = delegated.Count });
        };

        var nothing = await Assert.ThrowsAsync<ArgumentException>(() => companies.ExecuteToolAsync(folder, CompanyTools.Delegate,
            Parse("""{"modus":"Codex","projekt":"Webseite","prompt":"Baue sie."}""")));
        Assert.Contains("company.createproject", nothing.Message, StringComparison.Ordinal);
        Assert.Contains("Projekte: noch keine", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);

        var created = Json(await companies.ExecuteToolAsync(folder, CompanyTools.CreateProject,
            Parse("""{"modus":"Codex","name":"Webseite","ziel":"Eine Startseite für das Labor."}""")));
        Assert.Equal("Labor - Webseite", created.GetProperty("sitzung").GetString());
        Assert.Contains("- Codex: Webseite (eigen)", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);

        // Mode and project are matched without regard to case; the order waits in the project's fixed session.
        var answer = Json(await companies.ExecuteToolAsync(folder, CompanyTools.Delegate,
            Parse("""{"modus":"codex","projekt":"webseite","prompt":"Baue die Startseite."}""")));
        Assert.True(answer.GetProperty("queued").GetBoolean());
        Assert.Equal("Labor - Webseite", answer.GetProperty("sitzung").GetString());
        var order = Assert.Single(delegated);
        Assert.False(order.Resume);
        Assert.Equal(("Baue die Startseite.", CompanyTaskStatus.Queued), (order.Task.Prompt, order.Task.Status));
        Assert.Equal(order.Project.SessionId, order.Task.SessionId);
        Assert.Equal(ChatMode.Coding, (await chats.GetSessionAsync(order.Task.SessionId))!.ChatMode);
        var unknown = await Assert.ThrowsAsync<ArgumentException>(() => companies.ExecuteToolAsync(folder, CompanyTools.Delegate,
            Parse("""{"modus":"Codex","projekt":"Shop","prompt":"Baue ihn."}""")));
        Assert.Contains("Verfügbar: Webseite", unknown.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => companies.ExecuteToolAsync(folder, CompanyTools.Delegate,
            Parse("""{"modus":"Codex","projekt":"Webseite"}""")));
        Assert.Contains("[wartet] Codex/Webseite: Baue die Startseite.", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);

        // The order runs, writes into its project and ends: its answer comes in full with the next block, and its files
        // are not reported as somebody else's change.
        await companies.MarkTaskRunningAsync(order.Task.Id, "lauf-1");
        Assert.Contains("[läuft] Codex/Webseite", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(order.Project.WorkspacePath, "index.html"), "<h1>Labor</h1>");
        await companies.FinishTaskAsync(order.Task.Id, CompanyTaskStatus.Completed, "Die Startseite steht in index.html.");
        var context = await companies.BuildRunContextAsync(folder);
        Assert.Contains("[erledigt] Codex/Webseite: Baue die Startseite.", context, StringComparison.Ordinal);
        Assert.Contains("Ergebnis: Die Startseite steht in index.html.", context, StringComparison.Ordinal);
        Assert.Contains("unverändert", context, StringComparison.Ordinal);
        // Known from then on: the next block lists the order without repeating the answer.
        Assert.DoesNotContain("Ergebnis:", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);

        // A failed hand-over to the queue does not leave a waiting order behind.
        companies.Delegator = (_, _) => throw new InvalidOperationException("Warteschlange nicht verfügbar");
        await Assert.ThrowsAsync<InvalidOperationException>(() => companies.ExecuteToolAsync(folder, CompanyTools.Delegate,
            Parse("""{"modus":"Codex","projekt":"Webseite","prompt":"Noch eine Seite."}""")));
        Assert.Empty(await companies.ListOpenTasksAsync((await companies.FindAsync(folder))!));
    }

    [Fact]
    public async Task TheOwnersPromptGoesFirstAndStoppingEndsEveryOrder()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        var company = await companies.EnsureAsync(folder, "Labor", "Ziel");
        var delegated = new List<CompanyDelegation>();
        companies.Delegator = (delegation, _) =>
        {
            delegated.Add(delegation);
            return Task.FromResult<object>(new { });
        };
        await companies.ExecuteToolAsync(folder, CompanyTools.CreateProject, Parse("""{"modus":"Codex","name":"Webseite","ziel":"Startseite"}"""));
        await companies.ExecuteToolAsync(folder, CompanyTools.CreateProject, Parse("""{"modus":"ChatGPT","name":"Markt","ziel":"Wettbewerber"}"""));
        await companies.ExecuteToolAsync(folder, CompanyTools.Delegate, Parse("""{"modus":"Codex","projekt":"Webseite","prompt":"Startseite bauen"}"""));
        await companies.ExecuteToolAsync(folder, CompanyTools.Delegate, Parse("""{"modus":"ChatGPT","projekt":"Markt","prompt":"Wettbewerber suchen"}"""));
        var (running, waiting) = (delegated[0].Task, delegated[1].Task);
        await companies.MarkTaskRunningAsync(running.Id, "lauf-1");
        Assert.Equal(2, (await companies.ListFixedSessionsAsync(company)).Count);

        // A prompt in the company's chat tab: the running order can be continued, the waiting one is dropped.
        await companies.EndOpenTasksAsync(company, CompanyTaskStatus.Interrupted, CompanyTaskStatus.Discarded);
        Assert.Empty(await companies.ListOpenTasksAsync(company));
        Assert.Equal(running.Id, (await companies.FindInterruptedTaskAsync(company, running.SessionId))!.Id);
        Assert.Null(await companies.FindInterruptedTaskAsync(company, waiting.SessionId));
        // Its run ends afterwards: the status stays, and what it changed so far is not somebody else's change.
        await File.WriteAllTextAsync(Path.Combine(delegated[0].Project.WorkspacePath, "entwurf.html"), "<p>halb</p>");
        await companies.FinishTaskAsync(running.Id, CompanyTaskStatus.Interrupted, "");
        var context = await companies.BuildRunContextAsync(folder);
        Assert.Contains("[unterbrochen, mit fortsetzen=true weiterführbar] Codex/Webseite", context, StringComparison.Ordinal);
        Assert.Contains("[verworfen] ChatGPT/Markt", context, StringComparison.Ordinal);
        Assert.DoesNotContain("entwurf.html", context, StringComparison.Ordinal);

        // The orchestrator continues the interrupted order.
        await companies.ExecuteToolAsync(folder, CompanyTools.Delegate, Parse("""{"modus":"Codex","projekt":"Webseite","fortsetzen":true}"""));
        Assert.True(delegated[^1].Resume);
        Assert.Equal(running.SessionId, delegated[^1].Task.SessionId);
        // It is the same order taken up again, not a second one beside it: nothing stays „unterbrochen“.
        Assert.Equal(running.Id, delegated[^1].Task.Id);
        Assert.Equal("Startseite bauen", delegated[^1].Task.Prompt);
        Assert.Null(await companies.FindInterruptedTaskAsync(company, running.SessionId));
        Assert.DoesNotContain("[unterbrochen", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);
        // Where nothing was interrupted there is nothing to continue.
        await Assert.ThrowsAsync<ArgumentException>(() => companies.ExecuteToolAsync(folder, CompanyTools.Delegate,
            Parse("""{"modus":"ChatGPT","projekt":"Markt","fortsetzen":true}""")));

        // „Unternehmen anhalten“ / „Lauf stoppen“: continuous operation off, waiting orders cancelled, the running one resumable.
        await companies.SetRunningAsync(folder, true);
        await companies.ExecuteToolAsync(folder, CompanyTools.Delegate, Parse("""{"modus":"ChatGPT","projekt":"Markt","prompt":"Preise vergleichen"}"""));
        await companies.MarkTaskRunningAsync(delegated[^2].Task.Id, "lauf-2");
        await companies.SetRunningAsync(folder, false);
        var ended = await companies.EndOpenTasksAsync(company, CompanyTaskStatus.Interrupted, CompanyTaskStatus.Cancelled);
        Assert.Equal([CompanyTaskStatus.Interrupted, CompanyTaskStatus.Cancelled],
            ended.OrderBy(static task => task.CreatedAt).Select(static task => task.Status));
        Assert.False((await companies.FindAsync(folder))!.IsRunning);
        Assert.Empty(await companies.ListOpenTasksAsync(company));
        // A late report of the stop keeps the order cancelled; only a run that really finished records its result.
        await companies.FinishTaskAsync(delegated[^1].Task.Id, CompanyTaskStatus.Interrupted, "");
        Assert.Contains("[abgebrochen] ChatGPT/Markt: Preise vergleichen", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);
        await companies.FinishTaskAsync(delegated[^1].Task.Id, CompanyTaskStatus.Completed, "Preise stehen in preise.md.");
        Assert.Contains("[erledigt] ChatGPT/Markt: Preise vergleichen", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCompanyFolderKeepsItsModeFoldersAndOwnProjectsStartCommitted()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        await File.WriteAllTextAsync(Path.Combine(folder, "notizen.md"), "vom Eigentümer");
        await companies.EnsureAsync(folder, "Labor", "Ziel");

        // The layout appears with the first run; empty mode folders stay because each has its README.md.
        await companies.BuildRunContextAsync(folder);
        foreach (var mode in new[] { "ChatGPT", "Codex", "Claude Science" })
            Assert.True(File.Exists(Path.Combine(folder, mode, "README.md")), mode);
        Assert.Equal(["ChatGPT/README.md", "Claude Science/README.md", "Codex/README.md"], Lines(Git(folder, "ls-files")));
        Assert.Equal("Ordnerstruktur angelegt", Git(folder, "log", "-1", "--format=%s").Trim());
        // The owner's file stays untouched and uncommitted.
        Assert.Equal("?? notizen.md", Git(folder, "status", "--porcelain").Trim());

        // Removed mode folders come back with the next run, without being reported as somebody else's change.
        Directory.Delete(Path.Combine(folder, "ChatGPT"), recursive: true);
        File.Delete(Path.Combine(folder, "Codex", "README.md"));
        var context = await companies.BuildRunContextAsync(folder);
        Assert.True(File.Exists(Path.Combine(folder, "ChatGPT", "README.md")));
        Assert.True(File.Exists(Path.Combine(folder, "Codex", "README.md")));
        Assert.DoesNotContain("README.md", context, StringComparison.Ordinal);
        Assert.Equal("?? notizen.md", Git(folder, "status", "--porcelain").Trim());

        // An own project: never empty, committed at once, no repository of its own.
        var created = Json(await companies.ExecuteToolAsync(folder, CompanyTools.CreateProject,
            Parse("""{"modus":"Codex","name":"Web/Seite","ziel":"Eine Startseite."}""")));
        var project = created.GetProperty("ordner").GetString()!;
        Assert.True(SamePath(project, Path.Combine(folder, "Codex", "Web-Seite")));
        Assert.Contains("Eine Startseite.", await File.ReadAllTextAsync(Path.Combine(project, "README.md")), StringComparison.Ordinal);
        Assert.Contains(".publication-renderer/", await File.ReadAllTextAsync(Path.Combine(project, ".gitignore")), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(project, ".git")) || File.Exists(Path.Combine(project, ".git")));
        Assert.Equal("Projekt angelegt: Web/Seite", Git(folder, "log", "-1", "--format=%s").Trim());
        Assert.Contains("Codex/Web-Seite/.gitignore", Lines(Git(folder, "ls-files")));
        Assert.Equal("?? notizen.md", Git(folder, "status", "--porcelain").Trim());
        // The next company run does not count the new project as somebody else's change.
        Assert.Contains("unverändert", await companies.BuildRunContextAsync(folder), StringComparison.Ordinal);

        // „Änderungen“ of a run in the project starts empty and stays empty without edits; Git does not nest a repository.
        var storage = Path.Combine(environment.Directory, "aenderungen");
        using (var tracker = new CodingGitChangeTracker(project, storage))
        {
            Assert.Empty((await tracker.InitializeAsync()).Files);
            Assert.Empty((await tracker.RefreshAsync()).Files);
        }
        Assert.False(Directory.Exists(Path.Combine(project, ".git")) || File.Exists(Path.Combine(project, ".git")));

        // The renderer copy and dependencies are never committed, not even by a process entry.
        Directory.CreateDirectory(Path.Combine(project, ".publication-renderer"));
        await File.WriteAllTextAsync(Path.Combine(project, ".publication-renderer", "Missum.Core.dll"), "binär");
        Directory.CreateDirectory(Path.Combine(project, "node_modules", "paket"));
        await File.WriteAllTextAsync(Path.Combine(project, "node_modules", "paket", "index.js"), "x");
        await File.WriteAllTextAsync(Path.Combine(project, "index.html"), "<h1>Labor</h1>\n");
        // A process entry records everything changed in the company folder since the last one, the owner's note included.
        var logged = Json(await companies.ExecuteToolAsync(folder, CompanyTools.Log, Parse("""{"title":"Startseite","summary":"index.html angelegt."}""")));
        Assert.Equal(2, logged.GetProperty("changedFiles").GetInt32());
        var tracked = Lines(Git(folder, "ls-files"));
        Assert.Contains("Codex/Web-Seite/index.html", tracked);
        Assert.Contains("notizen.md", tracked);
        Assert.DoesNotContain(tracked, static path => path.Contains(".publication-renderer", StringComparison.Ordinal) || path.Contains("node_modules", StringComparison.Ordinal));
        Assert.Equal("", Git(folder, "status", "--porcelain").Trim());

        // Folder names are valid and unique; an own project of the same name is ordered, not created twice.
        var second = Json(await companies.ExecuteToolAsync(folder, CompanyTools.CreateProject, Parse("""{"modus":"Codex","name":"Web:Seite","ziel":""}""")));
        Assert.True(SamePath(second.GetProperty("ordner").GetString()!, Path.Combine(folder, "Codex", "Web-Seite 2")));
        var reserved = Json(await companies.ExecuteToolAsync(folder, CompanyTools.CreateProject, Parse("""{"modus":"ChatGPT","name":"CON","ziel":""}""")));
        Assert.True(SamePath(reserved.GetProperty("ordner").GetString()!, Path.Combine(folder, "ChatGPT", "CON Projekt")));
        var twice = await Assert.ThrowsAsync<InvalidOperationException>(() => companies.ExecuteToolAsync(folder, CompanyTools.CreateProject,
            Parse("""{"modus":"Codex","name":"web/seite","ziel":""}""")));
        Assert.Contains("company.delegate", twice.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => companies.ExecuteToolAsync(folder, CompanyTools.CreateProject,
            Parse("""{"modus":"Unternehmen","name":"X","ziel":""}""")));
        Assert.Equal("", Git(folder, "status", "--porcelain").Trim());
        Assert.Equal(3, (await companies.ListProjectsForAsync(folder)).Count(static project => project.IsOwned));
    }

    [Fact]
    public async Task TheProjectChoiceAndTheCompanyLeaveMissumOut()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        var (copy, _) = await UserProjectAsync(environment, chats, "Kopie", ChatMode.Coding);
        MarkAsMissumCopy(copy);
        var (inside, _) = await UserProjectAsync(environment, chats, Path.Combine("Kopie", "src"), ChatMode.Coding);
        var (around, _) = await UserProjectAsync(environment, chats, "Sammlung", ChatMode.Coding);
        MarkAsMissumCopy(Directory.CreateDirectory(Path.Combine(around, "Sicherung")).FullName);
        var (free, _) = await UserProjectAsync(environment, chats, "Frei", ChatMode.Coding);
        await companies.EnsureAsync(folder, "Labor", "Ziel");

        var listed = (await companies.ListProjectChoicesAsync(folder)).Select(static choice => choice.WorkspacePath).ToArray();
        Assert.Contains(listed, path => SamePath(path, free));
        foreach (var hidden in new[] { copy, inside, around })
            Assert.DoesNotContain(listed, path => SamePath(path, hidden));
        foreach (var blocked in new[] { copy, around })
        {
            var denied = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => companies.SaveProjectChoicesAsync(folder, [(ChatMode.Coding, blocked, true)]));
            Assert.Equal(HarnessGuard.DeniedMessage, denied.Message);
        }
        // The company folder itself is no project, and a company never lives in or around Missum.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => companies.SaveProjectChoicesAsync(folder, [(ChatMode.Coding, folder, true)]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => companies.EnsureAsync(inside, "Kopie"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => companies.EnsureAsync(around, "Sammlung"));
        Assert.Empty(await companies.ListProjectsForAsync(folder));
    }

    [Fact]
    public async Task AMovedProjectFolderTakesItsSessionsMemoryCompanyAndGitAlong()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var memory = new Missum.Infrastructure.Memory.SqliteProjectMemoryStore(
            new Missum.Infrastructure.Memory.ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        environment.TrackDatabase(Path.Combine(environment.Directory, new Missum.Infrastructure.Memory.ProjectMemoryOptions().DatabaseFileName));
        await memory.InitializeAsync();
        static async Task<(int Code, string Output)> GitAsync(string folder, params string[] arguments)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var setting in (string[])["user.name=Test", "user.email=test@example.invalid", "commit.gpgsign=false"])
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(setting);
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, output);
        }
        Missum.Core.Memory.ProjectMemoryDraft Note(string place, string text) =>
            new(Missum.Core.Memory.ProjectMemoryScope.FromWorkspace(place), Missum.Core.Memory.ProjectMemoryKind.Decision, text, "test");

        // A company with a project of its own inside its folder, and a project of the user elsewhere.
        var folder = Folder(environment, "Firma");
        var (outside, _) = await UserProjectAsync(environment, chats, "Recherche", ChatMode.General);
        var company = await companies.EnsureAsync(folder, "Labor", "Ziel");
        var own = await companies.CreateOwnProjectAsync(company, ChatMode.Coding, "Lernspiele", "Erstes Spiel");
        var ownSession = (await companies.ListProjectsForAsync(folder)).Single().SessionId!.Value;
        await chats.AddMessageAsync(ownSession, ChatRole.Assistant, "Auftrag erledigt.", MessageStatus.Completed);
        var orchestrator = await chats.CreateSessionAsync("Labor", ChatMode.Company);
        await chats.SetCodingWorkspacePathAsync(orchestrator.Id, folder, activateCoding: false);
        await memory.CreateAsync(Note(folder, "Die Firma setzt auf Unreal."));
        await memory.CreateAsync(Note(own.WorkspacePath, "Level 1 ist fertig."));
        await memory.CreateAsync(Note(outside, "Eigene Notiz des Nutzers."));
        // A working tree linked to a repository elsewhere, and a folder without a repository, each with a coding session.
        var repository = Folder(environment, "Hauptrepo");
        Assert.Equal(0, (await GitAsync(repository, "init", "--quiet")).Code);
        Assert.Equal(0, (await GitAsync(repository, "commit", "--quiet", "--allow-empty", "-m", "Start")).Code);
        var tree = Path.Combine(environment.Directory, "Arbeitsbaum");
        Assert.Equal(0, (await GitAsync(repository, "worktree", "add", "--quiet", "-b", "arbeit", tree)).Code);
        var treeSession = await chats.CreateSessionAsync("Baum", ChatMode.Coding);
        await chats.SetCodingWorkspacePathAsync(treeSession.Id, tree, activateCoding: false);
        var plain = Folder(environment, "Ohne Git");
        await File.WriteAllTextAsync(Path.Combine(plain, "notiz.txt"), "Inhalt");
        var plainSession = await chats.CreateSessionAsync("Ohne", ChatMode.Coding);
        await chats.SetCodingWorkspacePathAsync(plainSession.Id, plain, activateCoding: false);

        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(), environment.Get<IContextAssembler>(),
            environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
            environment.Get<IConversationSnapshotRepository>(), null, settings,
            new RecentActivityService(settings, new Missum.App.ViewModels.ShellViewModel(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RecentActivityService>.Instance),
            projectMemory: memory, companies: companies);
        var answers = new List<string>();
        Task Collect(string type, object payload, string? requestId)
        {
            if (type == "session.workspaceMoved") answers.Add(JsonSerializer.SerializeToElement(payload).GetProperty("message").GetString()!);
            return Task.CompletedTask;
        }
        Task MoveAsync(Guid session, string place) => coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "session.workspaceMove",
            Guid.NewGuid().ToString("N"), JsonSerializer.SerializeToElement(new { sessionId = session, workspacePath = place })), Collect, CancellationToken.None);
        Assert.True(AssistantProtocol.IsIncomingTypeAllowed("session.workspaceMove"));
        Assert.True(AssistantProtocol.IsOutgoingTypeAllowed("session.workspaceMoved"));

        // A folder that is still there is not replaced: the user would have two projects, not a moved one.
        await Assert.ThrowsAnyAsync<Exception>(() => MoveAsync(orchestrator.Id, outside));
        Assert.Equal(folder, (await chats.GetSessionAsync(orchestrator.Id))!.CodingWorkspacePath);

        // The company's folder is renamed outside Missum; the user names the new place in one of its sessions.
        var movedFolder = Path.Combine(environment.Directory, "Firma neu");
        Directory.Move(folder, movedFolder);
        var movedOwn = Path.Combine(movedFolder, Path.GetRelativePath(folder, own.WorkspacePath));
        await MoveAsync(orchestrator.Id, movedFolder);
        Assert.Equal(movedFolder, (await chats.GetSessionAsync(orchestrator.Id))!.CodingWorkspacePath);
        Assert.Equal(movedOwn, (await chats.GetSessionAsync(ownSession))!.CodingWorkspacePath);
        Assert.Single(await chats.ListMessagesAsync(ownSession));
        Assert.Null(await companies.FindAsync(folder));
        Assert.Equal(company.Id, (await companies.FindAsync(movedFolder))!.Id);
        Assert.Equal(movedOwn, (await companies.ListProjectsForAsync(movedFolder)).Single().WorkspacePath);
        var groups = await chats.ListSessionGroupsAsync();
        Assert.DoesNotContain(groups, group => group.WorkspacePath is { } path && path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || group.WorkspacePath == folder);
        Assert.Contains(groups, static group => group.Name == "Firma neu");
        // What was remembered is found under the key of the new place, and nothing is left under the old one.
        Assert.Equal("Die Firma setzt auf Unreal.", Assert.Single(await memory.ListAsync(Missum.Core.Memory.ProjectMemoryScope.FromWorkspace(movedFolder))).Content);
        Assert.Equal("Level 1 ist fertig.", Assert.Single(await memory.ListAsync(Missum.Core.Memory.ProjectMemoryScope.FromWorkspace(movedOwn))).Content);
        Assert.Empty(await memory.ListProjectKeysUnderAsync(folder));
        Assert.Single(await memory.ListAsync(Missum.Core.Memory.ProjectMemoryScope.FromWorkspace(outside)));
        Assert.Equal(outside, (await chats.ListSessionsAsync()).Single(static session => session.Title != "Labor" && session.ChatMode == ChatMode.General).CodingWorkspacePath);

        // A moved working tree: Git works in it again, and its repository knows the new place.
        var movedTree = Path.Combine(environment.Directory, "Arbeitsbaum neu");
        Directory.Move(tree, movedTree);
        await MoveAsync(treeSession.Id, movedTree);
        Assert.Equal(movedTree, (await chats.GetSessionAsync(treeSession.Id))!.CodingWorkspacePath);
        Assert.Equal(0, (await GitAsync(movedTree, "status", "--porcelain")).Code);
        Assert.Contains("Arbeitsbaum neu", (await GitAsync(repository, "worktree", "list", "--porcelain")).Output, StringComparison.Ordinal);
        Assert.DoesNotContain("nicht zugänglich", answers[^1], StringComparison.Ordinal);

        // A coding folder that came without a repository gets one; its files are untouched.
        var movedPlain = Path.Combine(environment.Directory, "Ohne Git neu");
        Directory.Move(plain, movedPlain);
        await MoveAsync(plainSession.Id, movedPlain);
        Assert.True(Directory.Exists(Path.Combine(movedPlain, ".git")));
        Assert.Equal("Inhalt", await File.ReadAllTextAsync(Path.Combine(movedPlain, "notiz.txt")));
        Assert.Contains("ein neues wurde angelegt", answers[^1], StringComparison.Ordinal);
        Assert.Equal(3, answers.Count);
    }

    [Fact]
    public async Task DeletingACompanysProjectForgetsTheCompanyButKeepsItsFiles()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var memory = new Missum.Infrastructure.Memory.SqliteProjectMemoryStore(
            new Missum.Infrastructure.Memory.ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        environment.TrackDatabase(Path.Combine(environment.Directory, new Missum.Infrastructure.Memory.ProjectMemoryOptions().DatabaseFileName));
        await memory.InitializeAsync();
        var folder = Folder(environment, "Firma");
        var (outside, ownSession) = await UserProjectAsync(environment, chats, "Recherche", ChatMode.General);
        var company = await companies.EnsureAsync(folder, "Labor", "Ziel");
        await companies.SaveProjectChoicesAsync(folder, [(ChatMode.General, outside, true)]);
        var own = await companies.CreateOwnProjectAsync(company, ChatMode.Coding, "Lernspiele", "Erstes Spiel");
        await File.WriteAllTextAsync(Path.Combine(own.WorkspacePath, "ENTWURF.md"), "Entwurf");
        var fixedSessions = (await companies.ListProjectsForAsync(folder)).Select(static project => project.SessionId!.Value).ToArray();
        Assert.Equal(2, fixedSessions.Length);
        foreach (var session in fixedSessions) await chats.AddMessageAsync(session, ChatRole.Assistant, "Auftrag erledigt.", MessageStatus.Completed);
        var orchestrator = await chats.CreateSessionAsync("Labor", ChatMode.Company);
        await chats.SetCodingWorkspacePathAsync(orchestrator.Id, folder, activateCoding: false);
        await environment.Get<ICompanyRepository>().AppendProcessAsync(company.Id, "Start", "Grund", "Zusammenfassung", "", "", null);
        Missum.Core.Memory.ProjectMemoryDraft Note(string place, string text) =>
            new(Missum.Core.Memory.ProjectMemoryScope.FromWorkspace(place), Missum.Core.Memory.ProjectMemoryKind.Decision, text, "test");
        await memory.CreateAsync(Note(folder, "Die Firma setzt auf Unreal."));
        await memory.CreateAsync(Note(own.WorkspacePath, "Level 1 ist fertig."));
        await memory.CreateAsync(Note(outside, "Eigene Notiz des Nutzers."));
        // A key as a repository gives it (the folder's own repository, a part of the company's): found by its path,
        // also when the folder is gone by the time the company is reset.
        var repositoryKey = "workspace:GIT:" + folder.Replace('\\', '/').ToUpperInvariant() + "/.GIT|CODEX/ALT";
        await memory.CreateAsync(new(new Missum.Core.Memory.ProjectMemoryScope(repositoryKey, null),
            Missum.Core.Memory.ProjectMemoryKind.Decision, "Notiz eines gelöschten Unterordners.", "test"));
        Assert.True(Missum.Core.Memory.ProjectMemoryScope.IsKeyUnder(repositoryKey, folder));
        Assert.False(Missum.Core.Memory.ProjectMemoryScope.IsKeyUnder("workspace:" + folder.Replace('\\', '/').ToUpperInvariant() + "2", folder));
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(), environment.Get<IContextAssembler>(),
            environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
            environment.Get<IConversationSnapshotRepository>(), null, settings,
            new RecentActivityService(settings, new Missum.App.ViewModels.ShellViewModel(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RecentActivityService>.Instance),
            projectMemory: memory, companies: companies);
        static Task Ignore(string type, object payload, string? requestId) => Task.CompletedTask;

        // The page's command passes the host's list of known commands.
        Assert.True(AssistantProtocol.IsIncomingTypeAllowed("company.reset"));
        await coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "company.reset", Guid.NewGuid().ToString("N"),
            JsonSerializer.SerializeToElement(new { workspace = folder })), Ignore, CancellationToken.None);

        // The company with its projects, orders and process is gone, and so is every session it worked in.
        Assert.Null(await companies.FindAsync(folder));
        Assert.Empty(await environment.Get<ICompanyRepository>().ListProjectsAsync(company.Id));
        Assert.Empty(await environment.Get<ICompanyRepository>().ListProcessAsync(company.Id));
        foreach (var session in fixedSessions.Append(orchestrator.Id)) Assert.Null(await chats.GetSessionAsync(session));
        // What was remembered for the company's own folders is forgotten; the owner's project outside keeps its notes
        // and its own session.
        Assert.Empty(await memory.ListAsync(Missum.Core.Memory.ProjectMemoryScope.FromWorkspace(folder)));
        Assert.Empty(await memory.ListAsync(Missum.Core.Memory.ProjectMemoryScope.FromWorkspace(own.WorkspacePath)));
        Assert.Single(await memory.ListAsync(Missum.Core.Memory.ProjectMemoryScope.FromWorkspace(outside)));
        Assert.Empty(await memory.ListAsync(new Missum.Core.Memory.ProjectMemoryScope(repositoryKey, null)));
        Assert.Empty(await memory.ListProjectKeysUnderAsync(folder));
        Assert.NotNull(await chats.GetSessionAsync(ownSession));
        // The files stay, and the folder added again is a new company: the project is found again, with an empty session.
        Assert.Equal("Entwurf", await File.ReadAllTextAsync(Path.Combine(own.WorkspacePath, "ENTWURF.md")));
        var again = await companies.EnsureAsync(folder);
        Assert.NotEqual(company.Id, again.Id);
        Assert.Equal("", again.Goal);
        var adopted = Assert.Single(await companies.AdoptManualProjectsAsync(again), project => project.Name == "Lernspiele");
        Assert.Empty(await environment.Get<ICompanyRepository>().ListProcessAsync(again.Id));
        var fresh = (await companies.EnsureProjectSessionAsync(again, adopted)).SessionId;
        Assert.DoesNotContain(fresh, fixedSessions);
        Assert.Empty(await chats.ListMessagesAsync(fresh, CancellationToken.None));
    }

    [Fact]
    public void ACompanysBrowserReachesLocalProjectServersButNoneOfMissumsPorts()
    {
        int[] services = [8080, 8081, 8082];
        // A development server of the project: some other program listens there.
        Assert.False(LocalToolBroker.IsMissumPort(5173, services, [4711], static process => process == 1));
        // Nothing listens: the address is not Missum's either.
        Assert.False(LocalToolBroker.IsMissumPort(3000, services, [], static process => process == 1));
        // Gateway and model runtime, whoever holds the port, and every port a Missum process listens on.
        Assert.True(LocalToolBroker.IsMissumPort(8080, services, [4711], static process => process == 1));
        Assert.True(LocalToolBroker.IsMissumPort(8082, services, [], static process => process == 1));
        Assert.True(LocalToolBroker.IsMissumPort(49152, services, [4711, 1], static process => process == 1));

        // The listener table names the process that holds a port.
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        Assert.Contains(Environment.ProcessId, LocalPortOwners.Listening(port));
        listener.Stop();
        Assert.DoesNotContain(Environment.ProcessId, LocalPortOwners.Listening(port));
    }

    [Fact]
    public async Task TheOrchestratorOnlyReadsAndOrdersAndItsProjectsSearchOnlyTheCompanysChats()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        await File.WriteAllTextAsync(Path.Combine(folder, "plan.md"), "Plan der Firma");
        var (copy, ownCopySession) = await UserProjectAsync(environment, chats, "Kopie", ChatMode.Coding);
        MarkAsMissumCopy(copy);
        await File.WriteAllTextAsync(Path.Combine(copy, "README.md"), "geheim");
        var (research, _) = await UserProjectAsync(environment, chats, "Recherche", ChatMode.General);
        await companies.EnsureAsync(folder, "Labor", "Ziel");
        await companies.SaveProjectChoicesAsync(folder, [(ChatMode.General, research, true)]);
        var fixedSession = Assert.Single(await companies.ListProjectsForAsync(folder)).SessionId!.Value;
        var orchestrator = await chats.CreateSessionAsync("Labor", ChatMode.Company);
        await chats.SetCodingWorkspacePathAsync(orchestrator.Id, folder, activateCoding: false);
        await chats.AddMessageAsync(orchestrator.Id, ChatRole.Assistant, "Firmenplan: Die Vorlauftemperatur der Testanlage liegt bei 35 Grad.", MessageStatus.Completed);
        var privateChat = await chats.CreateSessionAsync("Privat", ChatMode.General);
        await chats.AddMessageAsync(privateChat.Id, ChatRole.Assistant, "Privat: Die Vorlauftemperatur im Altbau liegt bei 45 Grad.", MessageStatus.Completed);
        var broker = new LocalToolBroker(null!, null!, null!, chats, companies: companies);

        // The orchestrator reads and gives orders; writing, commands and tools outside the isolation are refused.
        var read = await broker.ExecuteAsync(Proposal(ClientToolNames.CodingRead, ToolRiskClass.ReadOnly, new { path = "plan.md" }), orchestrator.Id, null, folder);
        Assert.Equal("completed", read.Status);
        Assert.Contains("Plan der Firma", read.Result.GetRawText(), StringComparison.Ordinal);
        var write = await broker.ExecuteAsync(Proposal(ClientToolNames.CodingWrite, ToolRiskClass.LocalMutation, new { path = "neu.md", content = "x" }), orchestrator.Id, null, folder);
        Assert.Equal("failed", write.Status);
        Assert.Contains("company.delegate", write.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(folder, "neu.md")));
        foreach (var refused in new[] { "computer.observe", "selfimprovement.status" })
            Assert.Equal("failed", (await broker.ExecuteAsync(Proposal(refused, ToolRiskClass.ReadOnly, new { }), orchestrator.Id, null, folder)).Status);
        // A project session has the tools of its mode: the company lock refuses neither desktop control nor starting
        // a program of the project (what still decides is the rule of every session, such as the selected tool).
        var projectComputer = await broker.ExecuteAsync(Proposal("computer.observe", ToolRiskClass.ReadOnly, new { }), fixedSession, null, research);
        Assert.DoesNotContain("Unternehmen", projectComputer.Message ?? "", StringComparison.OrdinalIgnoreCase);
        var projectProgram = await broker.ExecuteAsync(Proposal(WorkspaceTools.Open, ToolRiskClass.Process, new { path = "fehlt.exe" }), fixedSession, null, research);
        Assert.DoesNotContain("Unternehmen", projectProgram.Message ?? "", StringComparison.OrdinalIgnoreCase);
        // Self-improvement in both spellings of its tool names: refused for the company's chat and for the fixed
        // session of a project, also when the Missum repository itself is passed as the folder.
        var stateBefore = Directory.Exists(SelfImprovementApply.StateRoot) ? Directory.GetDirectories(SelfImprovementApply.StateRoot).Length : 0;
        foreach (var name in new[] { "selfimprovement.build", "selfimprovement.status", "selfimprovement.apply",
                     "selfImprovement.build", "selfImprovement.status", "selfImprovement.apply" })
        foreach (var (owner, place) in new[] { (orchestrator.Id, folder), (fixedSession, research), (orchestrator.Id, SelfImprovementTool.Repository) })
        {
            var result = await broker.ExecuteAsync(Proposal(name, ToolRiskClass.LocalMutation, new { candidateId = new string('A', 32) }), owner, null, place);
            Assert.Equal("failed", result.Status);
            Assert.DoesNotContain("Missum", result.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(stateBefore, Directory.Exists(SelfImprovementApply.StateRoot) ? Directory.GetDirectories(SelfImprovementApply.StateRoot).Length : 0);
        // Missum stays unreadable, also by path inside the arguments and as file URI; the refusal names no place.
        foreach (var target in new[] { Path.Combine(copy, "README.md"), new Uri(Path.Combine(copy, "README.md")).AbsoluteUri, Path.Combine("..", "Kopie", "README.md") })
        {
            var denied = await broker.ExecuteAsync(Proposal(ClientToolNames.CodingRead, ToolRiskClass.ReadOnly, new { path = target }), orchestrator.Id, null, folder);
            Assert.Equal(("failed", HarnessGuard.DeniedMessage), (denied.Status, denied.Message));
        }
        var listed = await broker.ExecuteAsync(Proposal("coding.list", ToolRiskClass.ReadOnly, new { path = environment.Directory }), orchestrator.Id, null, folder);
        Assert.DoesNotContain("geheim", listed.Result.GetRawText(), StringComparison.Ordinal);
        // The company's own tools work without approval.
        var status = await broker.ExecuteAsync(Proposal(CompanyTools.Status, ToolRiskClass.ReadOnly, new { }), orchestrator.Id, null, folder);
        Assert.Equal("completed", status.Status);
        Assert.Equal("Recherche", status.Result.GetProperty("projects")[0].GetProperty("name").GetString());

        // A project of the company searches only the company's chats, never the user's private ones.
        var found = await broker.ExecuteAsync(Proposal(SessionMemoryToolContract.Name, ToolRiskClass.ReadOnly, new { query = "Vorlauftemperatur" }), fixedSession, null, research);
        Assert.Equal("completed", found.Status);
        var titles = found.Result.GetProperty("matches").EnumerateArray().Select(static match => match.GetProperty("sessionTitle").GetString()).ToArray();
        Assert.Contains("Labor", titles);
        Assert.DoesNotContain("Privat", titles);

        // The user's own sessions are unaffected: the private chat finds everything, the own Missum session reads its files.
        var own = await broker.ExecuteAsync(Proposal(SessionMemoryToolContract.Name, ToolRiskClass.ReadOnly, new { query = "Vorlauftemperatur" }), privateChat.Id, null);
        Assert.Contains(own.Result.GetProperty("matches").EnumerateArray(), static match => match.GetProperty("sessionTitle").GetString() == "Labor");
        var ownRead = await broker.ExecuteAsync(Proposal(ClientToolNames.CodingRead, ToolRiskClass.ReadOnly, new { path = "README.md" }), ownCopySession, null, copy);
        Assert.Equal("completed", ownRead.Status);
        Assert.Contains("geheim", ownRead.Result.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AUsersPromptInAProjectSessionRunsBeforeTheCompanysOwnRuns()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        await using var companies = new CompanyService(environment.Get<ICompanyRepository>(), chats);
        var folder = Folder(environment, "Firma");
        await companies.EnsureAsync(folder, "Labor", "Ziel");
        var delegated = new List<CompanyDelegation>();
        companies.Delegator = (delegation, _) =>
        {
            delegated.Add(delegation);
            return Task.FromResult<object>(new { });
        };
        await companies.ExecuteToolAsync(folder, CompanyTools.CreateProject, Parse("""{"modus":"Codex","name":"Webseite","ziel":"Startseite"}"""));
        await companies.ExecuteToolAsync(folder, CompanyTools.CreateProject, Parse("""{"modus":"ChatGPT","name":"Markt","ziel":"Wettbewerber"}"""));
        await companies.ExecuteToolAsync(folder, CompanyTools.Delegate, Parse("""{"modus":"Codex","projekt":"Webseite","prompt":"Startseite bauen"}"""));
        await companies.ExecuteToolAsync(folder, CompanyTools.Delegate, Parse("""{"modus":"ChatGPT","projekt":"Markt","prompt":"Wettbewerber suchen"}"""));
        var (ordered, prompted) = (delegated[0].Task.SessionId, delegated[1].Task.SessionId);
        var orchestrator = await chats.CreateSessionAsync("Neue Sitzung", ChatMode.Company);
        await chats.SetCodingWorkspacePathAsync(orchestrator.Id, folder, activateCoding: false);

        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        await using var scheduler = new ProfileAssistantRunScheduler(Microsoft.Extensions.Logging.Abstractions.NullLogger<ProfileAssistantRunScheduler>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // The company is at work: its orchestrator runs, an order waits in another project.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = false;
        var running = scheduler.Enqueue<object?>(orchestrator.Id, "orchestrator", async token =>
        {
            started.SetResult();
            using (token.Register(() => interrupted = true)) await release.Task;
            return null;
        }, deadline.Token);
        await started.Task.WaitAsync(deadline.Token);
        var order = scheduler.Enqueue(ordered, "order", _ => Task.FromResult(true), deadline.Token);
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(), environment.Get<IContextAssembler>(),
            environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
            environment.Get<IConversationSnapshotRepository>(), null, settings,
            new RecentActivityService(settings, new Missum.App.ViewModels.ShellViewModel(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RecentActivityService>.Instance),
            runScheduler: scheduler, companies: companies);
        static Task Ignore(string type, object payload, string? requestId) => Task.CompletedTask;
        WebBridgeEnvelope Send(Guid session, string prompt) => new(AssistantProtocol.ProtocolVersion, "chat.send",
            Guid.NewGuid().ToString("N"), JsonSerializer.SerializeToElement(new { sessionId = session, prompt }));

        await companies.SetRunningAsync(folder, false);
        await coordinator.HandleAsync(Send(prompted, "Prüfe bitte zuerst die Preise."), Ignore, deadline.Token);
        // The prompt switches a stopped company on, so the orchestrator takes over after it.
        Assert.True((await companies.FindAsync(folder))!.IsRunning);

        // The prompt is next in line, before the order that waited longer. A run the user started is never interrupted
        // for it; a run of the company itself (an order, a continuation) gives way.
        Assert.Equal([prompted, ordered], scheduler.Snapshot.Pending.Select(static run => run.SessionId));
        Assert.False(interrupted);
        coordinator.TrackCompanyRun(running, null);
        await coordinator.HandleAsync(Send(prompted, "Und danach die Lieferzeiten."), Ignore, deadline.Token);
        Assert.Equal([prompted, prompted, ordered], scheduler.Snapshot.Pending.Select(static run => run.SessionId));
        Assert.True(interrupted);
        // Asking something there never renames the project's session, and the company's own prompts name nothing.
        Assert.Equal("Labor - Markt", (await chats.GetSessionAsync(prompted))!.Title);
        release.SetResult();
        await order.Completion.WaitAsync(deadline.Token);
        await coordinator.HandleAsync(Send(orchestrator.Id, CompanyService.StartPrompt), Ignore, deadline.Token);
        Assert.Equal("Neue Sitzung", (await chats.GetSessionAsync(orchestrator.Id))!.Title);
        try { await running.Completion.WaitAsync(deadline.Token); } catch (OperationCanceledException) { }

        // Only the run that carried an order out reports to it: a later prompt of the user in the session is the user's.
        var task = delegated[1].Task;
        await chats.AddMessageAsync(prompted, ChatRole.User, task.Prompt, MessageStatus.Completed);
        var answer = await chats.AddMessageAsync(prompted, ChatRole.Assistant, "Drei Wettbewerber gefunden.", MessageStatus.Completed);
        Assert.Equal(answer.Id, (await coordinator.FindRunOfTaskAsync(task, null))!.Id);
        await chats.AddMessageAsync(prompted, ChatRole.User, "Eigene Frage des Nutzers", MessageStatus.Completed);
        var own = await chats.AddMessageAsync(prompted, ChatRole.Assistant, "Antwort an den Nutzer", MessageStatus.Cancelled);
        Assert.Null(await coordinator.FindRunOfTaskAsync(task, null));
        Assert.Null(await coordinator.FindRunOfTaskAsync(task, own.Id));
        Assert.Equal(answer.Id, (await coordinator.FindRunOfTaskAsync(task, answer.Id))!.Id);

        // „Unternehmen fortsetzen“ goes on with the run that stopped before its end: the user's prompt first, also when a
        // run of the company itself was interrupted later; without one, only the run the company carried out last.
        var profile = (await companies.FindAsync(folder))!;
        Assert.Equal(own.Id, (await coordinator.FindCompanyRunToResumeAsync(profile, deadline.Token))!.Id);
        await chats.AddMessageAsync(orchestrator.Id, ChatRole.User, CompanyService.ContinuePrompt, MessageStatus.Completed);
        await chats.AddMessageAsync(orchestrator.Id, ChatRole.Assistant, "", MessageStatus.Cancelled);
        Assert.Equal(own.Id, (await coordinator.FindCompanyRunToResumeAsync(profile, deadline.Token))!.Id);
        await chats.AddMessageAsync(prompted, ChatRole.User, "Noch eine Frage", MessageStatus.Completed);
        await chats.AddMessageAsync(prompted, ChatRole.Assistant, "Erledigt.", MessageStatus.Completed);
        Assert.Null(await coordinator.FindCompanyRunToResumeAsync(profile, deadline.Token));
        await chats.AddMessageAsync(orchestrator.Id, ChatRole.User, CompanyService.ContinuePrompt, MessageStatus.Completed);
        var stopped = await chats.AddMessageAsync(orchestrator.Id, ChatRole.Assistant, "", MessageStatus.Interrupted);
        Assert.Equal(stopped.Id, (await coordinator.FindCompanyRunToResumeAsync(profile, deadline.Token))!.Id);

        // Deleting the last session of the mode ends the company's continuous operation with it.
        Assert.True((await companies.FindAsync(folder))!.IsRunning);
        await coordinator.HandleAsync(new WebBridgeEnvelope(AssistantProtocol.ProtocolVersion, "session.delete", Guid.NewGuid().ToString("N"),
            JsonSerializer.SerializeToElement(new { sessionId = orchestrator.Id })), Ignore, deadline.Token);
        Assert.False((await companies.FindAsync(folder))!.IsRunning);
    }

    private static string Folder(TestEnvironment environment, string name) =>
        Directory.CreateDirectory(Path.Combine(environment.Directory, name)).FullName;

    /// <summary>A project folder of the user with one session of its mode in it (the settings list it from its group).</summary>
    private static async Task<(string Folder, Guid Session)> UserProjectAsync(TestEnvironment environment, IChatRepository chats, string name, ChatMode mode)
    {
        var folder = Folder(environment, name);
        var session = await chats.CreateSessionAsync("Eigene Sitzung " + Path.GetFileName(folder), mode);
        await chats.SetCodingWorkspacePathAsync(session.Id, folder, activateCoding: false);
        return (folder, session.Id);
    }

    /// <summary>The marker file of a copy of the Missum source.</summary>
    private static void MarkAsMissumCopy(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "windows"));
        File.WriteAllText(Path.Combine(folder, "windows", "build-ai-stack.ps1"), "# Kopie");
    }

    private static ToolProposal Proposal(string name, ToolRiskClass risk, object arguments) => new(
        "vorschlag-" + Guid.NewGuid().ToString("N"), "lauf-unternehmen", name, JsonSerializer.SerializeToElement(arguments), risk,
        "Unternehmen prüft " + name, DateTimeOffset.UtcNow.AddMinutes(5));

    private static string Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.quotepath=false");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private static string[] Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray();

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            StringComparison.OrdinalIgnoreCase);

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
