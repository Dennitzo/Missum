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
        Assert.Equal(["Tests mit xUnit."], project.Entries.Select(static e => e.Content));
        Assert.Equal(2, overview.Suggestions.Count);
        Assert.Null(overview.Suggestions.Single(static s => s.Entry.Content == "Nenne immer Quellen.").ProjectLabel);
        Assert.NotNull(overview.Suggestions.Single(static s => s.Entry.Content == "Keine Tabs im Code.").ProjectLabel);
    }
}
