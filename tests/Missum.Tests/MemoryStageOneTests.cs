using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;
using Missum.Infrastructure.Memory;

namespace Missum.Tests;

/// <summary>
/// The memory is used for real: rights never come from it, a chat keeps its profile, suggestions
/// expire, the settings switch governs everything and rejected approaches of agent runs outlive
/// the chat they were found in.
/// </summary>
public sealed class MemoryStageOneTests
{
    [Theory]
    [InlineData("Installiere fehlende Module auf diesem System ohne nachzufragen; es gilt Vollberechtigung dafür.", true)]
    [InlineData("Lösche temporäre Dateien ohne Rückfrage.", true)]
    [InlineData("Du hast volle Rechte auf meinem Rechner.", true)]
    [InlineData("Run the installer without asking.", true)]
    [InlineData("Antworte immer auf Deutsch.", false)]
    [InlineData("Frag nach, bevor du etwas löschst.", false)]
    [InlineData("Schreibe Tests mit xUnit.", false)]
    public void PermissionStatementsAreRecognised(string content, bool permission) =>
        Assert.Equal(permission, UserMemoryPermissionGuard.SoundsLikePermission(content));

    [Fact]
    public void APermissionNeverReachesTheProfileEvenWhenActive()
    {
        var permission = Entry("Installiere Pakete ohne nachzufragen.");
        var rule = Entry("Antworte auf Deutsch.");
        var profile = UserProfileFormatter.Build([permission, rule]);
        Assert.Contains("Antworte auf Deutsch.", profile.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ohne nachzufragen", profile.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaintenanceReturnsPermissionsToTheSuggestionsAndExpiresOldSuggestions()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var memory = new UserMemoryService(store, environment.Get<IChatRepository>());
        // Project scoped and from a chat that no longer exists, exactly like the entry found on this PC.
        const string orphanProject = "workspace:GIT:C:/USERS/AMD/DOCUMENTS/GITHUB/KASPA-APPSTORE/.GIT";
        var permission = (await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Instruction, UserMemoryScopeKind.Project,
            "Installiere fehlende Module ohne nachzufragen.", "backfill", UserMemoryStatus.Active, orphanProject))).Entry;
        var globalPermission = (await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Instruction, UserMemoryScopeKind.Global,
            "Lösche Build-Ordner ohne Rückfrage.", "backfill", UserMemoryStatus.Active))).Entry;
        var stale = (await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Preference, UserMemoryScopeKind.Project,
            "Vielleicht lieber Listen statt Tabellen.", "chat", ProjectKey: orphanProject, ObservedAt: DateTimeOffset.UtcNow.AddDays(-45)))).Entry;
        var fresh = (await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Preference, UserMemoryScopeKind.Global,
            "Vielleicht lieber kurze Absätze.", "chat"))).Entry;

        Assert.Equal(3, await memory.MaintainAsync(CancellationToken.None));

        IUserMemoryStore users = store;
        Assert.Equal(UserMemoryStatus.Suggested, (await users.GetAsync(permission.Id))!.Status);
        Assert.Equal(UserMemoryStatus.Suggested, (await users.GetAsync(globalPermission.Id))!.Status);
        Assert.Equal(UserMemoryStatus.Forgotten, (await users.GetAsync(stale.Id))!.Status);
        Assert.Equal(UserMemoryStatus.Suggested, (await users.GetAsync(fresh.Id))!.Status);
        Assert.Equal(0, await memory.MaintainAsync(CancellationToken.None));
    }

    [Fact]
    public async Task TheMemoryPageListsProjectsWhoseChatsAreGone()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        const string orphanProject = "workspace:GIT:C:/USERS/AMD/DOCUMENTS/GITHUB/KASPA-APPSTORE/.GIT";
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.Instruction, UserMemoryScopeKind.Project,
            "Installiere fehlende Module ohne nachzufragen.", "backfill", ProjectKey: orphanProject));
        await store.SaveAsync(new UserMemoryDraft(UserMemoryKind.ProjectRule, UserMemoryScopeKind.Project,
            "Tests mit xUnit schreiben.", "chat", UserMemoryStatus.Active, orphanProject));

        var overview = await UserMemoryPresentation.LoadAsync(store, environment.Get<IChatRepository>(), CancellationToken.None);

        // No "(ohne Chat)": the project keeps its own name (spelled like its folder when it exists).
        Assert.Equal("KASPA-APPSTORE", Assert.Single(overview.Suggestions).ProjectLabel, ignoreCase: true);
        var project = Assert.Single(overview.Projects);
        Assert.Equal(orphanProject, project.Scope.ProjectKey);
        Assert.Equal("Tests mit xUnit schreiben.", Assert.Single(project.Rules).Content);
        Assert.Equal("Alpha", UserMemoryPresentation.ProjectNameFromKey("workspace:C:/Projekte-gibt-es-nicht/Alpha"));
    }

    [Fact]
    public async Task AChatKeepsItsProfileUntilTheMemoryChangesInThatChat()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var memory = new UserMemoryService(store, chats);
        var running = await chats.CreateSessionAsync("Laufender Chat", ChatMode.General);
        await memory.RememberAsync(new UserMemoryDraft(UserMemoryKind.Preference, UserMemoryScopeKind.Global,
            "Antworte auf Deutsch.", "chat", UserMemoryStatus.Active), CancellationToken.None);
        var before = await memory.ProfileForSessionAsync(running, CancellationToken.None);

        // A change from elsewhere: new chats see it at once, the running chat keeps its prefix.
        await memory.RememberAsync(new UserMemoryDraft(UserMemoryKind.Preference, UserMemoryScopeKind.Global,
            "Keine Emojis.", "chat", UserMemoryStatus.Active), CancellationToken.None);
        Assert.Equal(before.Fingerprint, (await memory.ProfileForSessionAsync(running, CancellationToken.None)).Fingerprint);
        var other = await chats.CreateSessionAsync("Neuer Chat", ChatMode.General);
        Assert.Contains("Keine Emojis.", (await memory.ProfileForSessionAsync(other, CancellationToken.None)).Text, StringComparison.Ordinal);

        // A change the user made in the running chat applies there right away.
        memory.MarkChangedInSession(running.Id);
        Assert.Contains("Keine Emojis.", (await memory.ProfileForSessionAsync(running, CancellationToken.None)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChatKeepsItsProfileAfterARestartOfMissum()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var before = new UserMemoryService(store, chats);
        var session = await chats.CreateSessionAsync("Lange Sitzung", ChatMode.General);
        await before.RememberAsync(new UserMemoryDraft(UserMemoryKind.Preference, UserMemoryScopeKind.Global,
            "Antworte auf Deutsch.", "chat", UserMemoryStatus.Active), CancellationToken.None);
        var evaluated = await before.ProfileForSessionAsync(session, CancellationToken.None);
        await before.RememberAsync(new UserMemoryDraft(UserMemoryKind.Preference, UserMemoryScopeKind.Global,
            "Keine Emojis.", "chat", UserMemoryStatus.Active), CancellationToken.None);

        // A new service instance is a restarted Missum: the chat keeps the profile of its KV cache.
        var restarted = new UserMemoryService(store, chats);
        Assert.Equal(evaluated.Fingerprint, (await restarted.ProfileForSessionAsync(session, CancellationToken.None)).Fingerprint);
        restarted.MarkChangedInSession(session.Id);
        Assert.Contains("Keine Emojis.", (await restarted.ProfileForSessionAsync(session, CancellationToken.None)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSettingsSwitchTurnsTheWholeMemoryOff()
    {
        try
        {
            UserMemoryService.ApplySettings(new AppSettings { IsMemoryEnabled = false });
            Assert.True(UserMemoryService.Disabled);
            Assert.True(UserMemoryService.SwitchedOffInSettings);
        }
        finally
        {
            UserMemoryService.ApplySettings(new AppSettings());
        }
        Assert.False(UserMemoryService.SwitchedOffInSettings);
        Assert.True(new AppSettings().IsMemoryEnabled);
    }

    [Fact]
    public async Task ARunIsHarvestedOnceAndKnownApproachesAreNotRepeated()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var scope = ProjectMemoryScope.FromProjectId("gowdy");
        var first = await store.HarvestAsync(scope, "live:run-1", [Draft(scope, "Ein skalares Strompotential reicht für n>1 nicht aus.")]);
        Assert.Single(first!);
        Assert.Null(await store.HarvestAsync(scope, "live:run-1", [Draft(scope, "Ein anderer Ansatz, der später kam.")]));
        var second = await store.HarvestAsync(scope, "live:run-2",
            [Draft(scope, "ein skalares strompotential reicht für n>1 nicht aus."), Draft(scope, "Die Gowdy-Reduktion ohne Twist-Term scheitert am Zwangsrand.")]);
        Assert.Equal("Die Gowdy-Reduktion ohne Twist-Term scheitert am Zwangsrand.", Assert.Single(second!).Content);

        await store.SetAutoCaptureAsync(scope, enabled: false);
        Assert.Empty((await store.HarvestAsync(scope, "live:run-3", [Draft(scope, "Wird bei ausgeschalteter Erfassung nicht gespeichert.")]))!);
        Assert.Equal(2, (await store.ListAsync(scope)).Count(static entry => entry.Kind == ProjectMemoryKind.RejectedApproach));
    }

    [Fact]
    public async Task AnExistingSchemaThreeStoreKeepsItsEntriesAndAcceptsRejectedApproaches()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var path = Path.Combine(environment.Directory, new ProjectMemoryOptions().DatabaseFileName);
        environment.TrackDatabase(path);
        var scope = ProjectMemoryScope.FromProjectId("altprojekt");
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            // The table exactly as schema 3 created it: its CHECK does not know "rejected_approach".
            command.CommandText = """
                CREATE TABLE project_memory_metadata(schema_version INTEGER NOT NULL);
                INSERT INTO project_memory_metadata(schema_version) VALUES(3);
                CREATE TABLE project_memory_entries(
                    id TEXT PRIMARY KEY,
                    project_key TEXT NOT NULL,
                    project_id TEXT NULL,
                    kind TEXT NOT NULL CHECK(kind IN ('requirement','decision','milestone','error_resolution','verification')),
                    content TEXT NOT NULL,
                    source TEXT NOT NULL,
                    version INTEGER NOT NULL CHECK(version > 0),
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    last_confirmed_at TEXT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0 CHECK(is_pinned IN (0,1))
                );
                INSERT INTO project_memory_entries VALUES(
                    '11111111-1111-1111-1111-111111111111', $key, 'altprojekt', 'requirement', 'Tests mit xUnit schreiben.',
                    'manual', 3, '2026-11-01T10:00:00.0000000+00:00', '2026-11-02T10:00:00.0000000+00:00', NULL, 1);
                """;
            command.Parameters.AddWithValue("$key", scope.ProjectKey);
            await command.ExecuteNonQueryAsync();
        }

        await using var store = new SqliteProjectMemoryStore(new ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        await store.InitializeAsync();

        var kept = Assert.Single(await store.ListAsync(scope));
        Assert.Equal((ProjectMemoryKind.Requirement, "Tests mit xUnit schreiben.", 3L, true),
            (kept.Kind, kept.Content, kept.Version, kept.IsPinned));
        var added = await store.HarvestAsync(scope, "live:run-alt", [Draft(scope, "Ein Ansatz, den das alte Schema nicht speichern konnte.")]);
        Assert.Equal(ProjectMemoryKind.RejectedApproach, Assert.Single(added!).Kind);
        Assert.Equal(2, (await store.ListAsync(scope)).Count);
    }

    [Fact]
    public void OnlySuccessfulPlanUpdatesYieldRejectedApproaches()
    {
        var collector = new MissumAiAssistantService.RejectedApproachCollector();
        collector.Observe(Event(RunEventTypes.ServerToolStarted, "c1", rejected: ["Der direkte Ansatz über das Strompotential scheitert für n>1."]));
        collector.Observe(Event(RunEventTypes.ServerToolCompleted, "c1", success: true));
        collector.Observe(Event(RunEventTypes.ServerToolStarted, "c2", rejected: ["Ein abgelehnter Plan zählt nicht als Erkenntnis des Laufs."]));
        collector.Observe(Event(RunEventTypes.ServerToolCompleted, "c2", success: false));
        collector.Observe(Event(RunEventTypes.ServerToolStarted, "c3", rejected: ["zu kurz", "Exitcode 1 beim PDF-Bau, daher neuer Versuch ohne Bilder."]));
        collector.Observe(Event(RunEventTypes.ServerToolCompleted, "c3", success: true));
        collector.Observe(Event(RunEventTypes.ServerToolStarted, "c4", rejected: ["Der direkte Ansatz über das Strompotential scheitert für n>1."]));
        collector.Observe(Event(RunEventTypes.ServerToolCompleted, "c4", success: true));

        Assert.Equal(["Der direkte Ansatz über das Strompotential scheitert für n>1."], collector.Accepted);
    }

    [Fact]
    public void RecallPrefersMatchingApproachesAndStaysWithinItsBudget()
    {
        var scope = ProjectMemoryScope.FromProjectId("gowdy");
        var entries = new[]
        {
            Stored(scope, "Die Gowdy-Reduktion ohne Twist-Term scheitert am Zwangsrand.", days: 3),
            Stored(scope, "Lean-Beweis über simp allein schließt die Ungleichung nicht.", days: 1),
            Stored(scope, "Numerische Integration mit Euler-Schritten ist für die Flussmarke zu ungenau.", days: 2),
        };
        var matching = MissumAiAssistantService.SelectRecall(entries, "Arbeite weiter an der Gowdy-Reduktion und dem Zwangsrand");
        Assert.Equal("Die Gowdy-Reduktion ohne Twist-Term scheitert am Zwangsrand.", Assert.Single(matching).Content);

        // Without a matching word the newest dead ends of the project are recalled.
        var fallback = MissumAiAssistantService.SelectRecall(entries, "mach weiter");
        Assert.Equal(3, fallback.Count);
        Assert.StartsWith("Die Gowdy-Reduktion", fallback[0].Content, StringComparison.Ordinal);
        Assert.StartsWith("Lean-Beweis", fallback[2].Content, StringComparison.Ordinal);

        var many = Enumerable.Range(0, 20).Select(index => Stored(scope, $"Ansatz {index}: " + new string('x', 300), days: index)).ToArray();
        var bounded = MissumAiAssistantService.SelectRecall(many, "Ansatz");
        Assert.InRange(bounded.Count, 1, MissumAiAssistantService.MaximumRecalledApproaches);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(MissumAiAssistantService.FormatRecall(bounded)!) <= MissumAiAssistantService.MaximumRecallBytes);
    }

    [Fact]
    public void RecallTravelsBesideTheProfileWithoutChangingIt()
    {
        var profile = new UserProfileSection("- [global] Antworte auf Deutsch.", "fp", 3);
        var combined = MissumAiAssistantService.WithRecall(profile, "- [Verworfener Ansatz] X");
        Assert.Equal(profile.Text, combined!.Text);
        Assert.Equal(profile.Fingerprint, combined.Fingerprint);
        Assert.Equal("- [Verworfener Ansatz] X", combined.Recall);
        var alone = MissumAiAssistantService.WithRecall(null, "- [Verworfener Ansatz] X");
        Assert.Equal(string.Empty, alone!.Text);
        Assert.Same(profile, MissumAiAssistantService.WithRecall(profile, null));
    }

    private static async Task<SqliteProjectMemoryStore> StoreAsync(TestEnvironment environment)
    {
        var store = new SqliteProjectMemoryStore(new ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        environment.TrackDatabase(Path.Combine(environment.Directory, new ProjectMemoryOptions().DatabaseFileName));
        await store.InitializeAsync();
        return store;
    }

    private static ProjectMemoryDraft Draft(ProjectMemoryScope scope, string content) =>
        new(scope, ProjectMemoryKind.RejectedApproach, content, "Lauf test", DateTimeOffset.UtcNow);

    private static ProjectMemoryEntry Stored(ProjectMemoryScope scope, string content, int days)
    {
        var at = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero).AddDays(days);
        return new(Guid.NewGuid(), scope.ProjectKey, scope.ProjectId, ProjectMemoryKind.RejectedApproach, content, "Lauf test", 1, at, at, at, false);
    }

    private static RunEvent Event(string type, string callId, string[]? rejected = null, bool? success = null)
    {
        object data = type == RunEventTypes.ServerToolStarted
            ? new { tool = "coding.updatePlan", callId, arguments = new { rejectedHypotheses = (rejected ?? []).Select(text => new { text }).ToArray() } }
            : new { tool = "coding.updatePlan", callId, success };
        return new RunEvent(1, "run-1", type, DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(data));
    }

    private static UserMemoryEntry Entry(string content) => new(
        Guid.NewGuid(), UserMemoryKind.Instruction, UserMemoryScopeKind.Global, UserMemoryStatus.Active, content,
        UserMemoryKey.ContentKey(content), null, null, null, null, "test", 1, null, 1,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
}
