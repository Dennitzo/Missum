using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;
using Missum.Infrastructure.Memory;

namespace Missum.Tests;

public sealed class UserMemoryPresentationTests
{
    [Fact]
    public async Task TheMemoryPageShowsOnlyMissumsEntriesGroupedByScope()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = new SqliteProjectMemoryStore(new ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        environment.TrackDatabase(Path.Combine(environment.Directory, new ProjectMemoryOptions().DatabaseFileName));
        await store.InitializeAsync();
        var chats = environment.Get<IChatRepository>();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "Alpha")).FullName;
        var session = await chats.CreateSessionAsync("Alpha-Chat", ChatMode.Coding);
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace);
        var scope = UserMemoryScopeResolver.Resolve(workspace, null, null);
        // A project without any entry is not listed on the read-only page.
        await chats.GetOrCreateSessionGroupForWorkspaceAsync(Directory.CreateDirectory(Path.Combine(environment.Directory, "Beta")).FullName);

        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Fact, UserMemoryScopeKind.Global, "Arbeitet als Physiker.", "chat", UserMemoryStatus.Active));
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Preference, UserMemoryScopeKind.Global, "Antworte auf Deutsch.", "backfill", UserMemoryStatus.Active));
        // Written by hand in the former settings editor: not Missum's own, so not shown.
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Preference, UserMemoryScopeKind.Global, "Handnotiz.", UserMemoryPresentation.HandWrittenOrigin, UserMemoryStatus.Active));
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.ProjectRule, UserMemoryScopeKind.Project, "Tests mit xUnit.", "chat",
            UserMemoryStatus.Active, scope.ProjectKey, scope.ProjectId));
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Instruction, UserMemoryScopeKind.Global, "Nenne immer Quellen.", "chat"));
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.ProjectRule, UserMemoryScopeKind.Project, "Keine Tabs im Code.", "chat",
            ProjectKey: scope.ProjectKey, ProjectId: scope.ProjectId));

        var overview = await UserMemoryPresentation.LoadAsync(store, chats, CancellationToken.None);

        Assert.Equal(["Antworte auf Deutsch.", "Arbeitet als Physiker."], overview.Global.Select(static e => e.Content).Order(StringComparer.Ordinal));
        var project = Assert.Single(overview.Projects);
        Assert.Equal(scope.ProjectKey, project.Scope.ProjectKey);
        Assert.Equal(["Tests mit xUnit."], project.Rules.Select(static e => e.Content));
        // The project's suggestion belongs to the project's memory as well.
        Assert.Equal(["Keine Tabs im Code."], project.Suggestions.Select(static e => e.Content));
        Assert.Equal(2, overview.Suggestions.Count);
        Assert.Null(overview.Suggestions.Single(static s => s.Entry.Content == "Nenne immer Quellen.").ProjectLabel);
        Assert.NotNull(overview.Suggestions.Single(static s => s.Entry.Content == "Keine Tabs im Code.").ProjectLabel);
    }

    [Fact]
    public async Task EntriesOfAProjectWithoutChatsJoinTheProjectOfTheSameName()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = new SqliteProjectMemoryStore(new ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        environment.TrackDatabase(Path.Combine(environment.Directory, new ProjectMemoryOptions().DatabaseFileName));
        await store.InitializeAsync();
        var chats = environment.Get<IChatRepository>();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "De-Broglie-Bohm")).FullName;
        var session = await chats.CreateSessionAsync("Chat", ChatMode.ClaudeScience);
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace);
        var scope = UserMemoryScopeResolver.Resolve(workspace, null, null);
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.ProjectRule, UserMemoryScopeKind.Project, "Formeln in LaTeX schreiben.", "chat",
            UserMemoryStatus.Active, scope.ProjectKey, scope.ProjectId));
        // Recorded under the project's former folder, whose chats are gone.
        const string formerKey = "workspace:C:/ALTER-ORDNER-GIBT-ES-NICHT/DE-BROGLIE-BOHM";
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.ProjectRule, UserMemoryScopeKind.Project, "Einheiten immer im SI-System angeben.", "chat",
            UserMemoryStatus.Active, formerKey));
        await store.CreateAsync(new ProjectMemoryDraft(ProjectMemoryScope.Parse(formerKey), ProjectMemoryKind.ErrorResolution,
            "mut ist in Lean reserviert; Variablen anders benennen.", "memory.notes"));

        var overview = await UserMemoryPresentation.LoadAsync(store, chats, CancellationToken.None, store);

        var project = Assert.Single(overview.Projects);
        Assert.Equal(scope.ProjectKey, project.Scope.ProjectKey);
        Assert.Equal("De-Broglie-Bohm", project.Scope.Label);
        Assert.Equal(["Einheiten immer im SI-System angeben.", "Formeln in LaTeX schreiben."], project.Rules.Select(static e => e.Content).Order(StringComparer.Ordinal));
        Assert.Equal(["mut ist in Lean reserviert; Variablen anders benennen."], project.Knowledge.Select(static e => e.Content));
        Assert.DoesNotContain(overview.Projects, static p => (p.Scope.Label ?? string.Empty).Contains("ohne Chat", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RulesAndKnowledgeOfAProjectFormOneMemory()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = new SqliteProjectMemoryStore(new ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        environment.TrackDatabase(Path.Combine(environment.Directory, new ProjectMemoryOptions().DatabaseFileName));
        await store.InitializeAsync();
        var chats = environment.Get<IChatRepository>();
        var alpha = Directory.CreateDirectory(Path.Combine(environment.Directory, "Alpha")).FullName;
        var beta = Directory.CreateDirectory(Path.Combine(environment.Directory, "Beta")).FullName;
        foreach (var workspace in new[] { alpha, beta })
        {
            var session = await chats.CreateSessionAsync("Chat", ChatMode.Coding);
            await chats.SetCodingWorkspacePathAsync(session.Id, workspace);
        }
        var alphaScope = UserMemoryScopeResolver.Resolve(alpha, null, null);
        var betaScope = UserMemoryScopeResolver.Resolve(beta, null, null);
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.ProjectRule, UserMemoryScopeKind.Project, "Tests mit xUnit schreiben.", "chat",
            UserMemoryStatus.Active, alphaScope.ProjectKey, alphaScope.ProjectId));
        await store.CreateAsync(new ProjectMemoryDraft(ProjectMemoryScope.Parse(alphaScope.ProjectKey!, alphaScope.ProjectId), ProjectMemoryKind.Decision,
            "Die Datenbank bleibt SQLite, weil alles lokal laufen soll.", "memory.notes"));
        // A project with knowledge only, and the ChatGPT room.
        await store.CreateAsync(new ProjectMemoryDraft(ProjectMemoryScope.Parse(betaScope.ProjectKey!, betaScope.ProjectId), ProjectMemoryKind.RejectedApproach,
            "Lean-Namen mit end als Bezeichner scheitern, end ist reserviert.", "memory.notes"));
        await store.CreateAsync(new ProjectMemoryDraft(UserMemoryService.ChatGptRoom, ProjectMemoryKind.Decision,
            "Quellen immer als Liste am Ende ausgeben.", "memory.notes"));

        var overview = await UserMemoryPresentation.LoadAsync(store, chats, CancellationToken.None, store);

        Assert.Equal(["ChatGPT", "Alpha", "Beta"], overview.Projects.Select(static p => p.Scope.Label ?? p.Scope.ProjectKey));
        var alphaMemory = overview.Projects.Single(p => p.Scope.ProjectKey == alphaScope.ProjectKey);
        Assert.Equal(["Tests mit xUnit schreiben."], alphaMemory.Rules.Select(static e => e.Content));
        Assert.Equal(["Die Datenbank bleibt SQLite, weil alles lokal laufen soll."], alphaMemory.Knowledge.Select(static e => e.Content));
        var betaMemory = overview.Projects.Single(p => p.Scope.ProjectKey == betaScope.ProjectKey);
        Assert.Empty(betaMemory.Rules);
        Assert.Single(betaMemory.Knowledge);
    }
}
