using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;
using Missum.Infrastructure.Memory;

namespace Missum.Tests;

/// <summary>
/// memory.notes lets the AI keep the knowledge of its project itself: create, correct, delete and
/// list, always inside the chat's own project (ChatGPT: its own room), never granting rights.
/// </summary>
public sealed class MemoryNotesToolTests
{
    [Fact]
    public void TheToolContractFitsTheGatewayLimits()
    {
        var descriptor = ProjectMemoryNoteTool.Descriptor;
        Assert.Equal(MemoryNoteToolContract.Name, descriptor.ModelToolName);
        Assert.InRange(descriptor.Description.Length, 1, 300);
        Assert.Equal(["action"], descriptor.InputSchema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()));
        Assert.False(descriptor.InputSchema.GetProperty("additionalProperties").GetBoolean());
    }

    /// <summary>A model that writes the fields only in schema order must still reach text after choosing scope.</summary>
    [Fact]
    public void TextStaysReachableAfterEveryOtherCreateField()
    {
        var order = ProjectMemoryNoteTool.Descriptor.InputSchema.GetProperty("properties").EnumerateObject()
            .Select(static property => property.Name).ToArray();
        Assert.Equal(["action", "id", "kind", "scope", "text", "query"], order);
    }

    [Theory]
    [InlineData("""{"action":"create","text":"mut ist in Lean reserviert; Variablen anders benennen."}""", "es fehlt: kind.")]
    [InlineData("""{"action":"create"}""", "es fehlt: kind und text.")]
    [InlineData("""{"action":"create","kind":"user_preference","scope":"project","query":"Laborserver"}""", "es fehlt: text. Der Inhalt gehört in text.")]
    [InlineData("""{"action":"create","kind":"user_preference","scope":"project","query":"Laborserver"}""", "query gilt nur für list.")]
    [InlineData("""{"action":"update","text":"Neuer Text ohne id."}""", "es fehlt: id.")]
    [InlineData("""{"action":"update","id":"a1b2c3d4"}""", "update benötigt")]
    [InlineData("""{"action":"delete"}""", "delete benötigt")]
    [InlineData("""{"action":"forget","id":"a1b2c3d4"}""", "action")]
    public void IncompleteRequestsAreRefused(string arguments, string message)
    {
        var exception = Assert.Throws<InvalidDataException>(() => ProjectMemoryNoteTool.Parse(JsonSerializer.Deserialize<JsonElement>(arguments)));
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAiCreatesCorrectsListsAndDeletesProjectKnowledge()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var memory = new UserMemoryService(store, chats);
        var broker = new LocalToolBroker(null!, null!, null!, chats, projectMemory: store, userMemory: memory);
        var science = await ProjectSessionAsync(environment, chats, "De-Broglie-Bohm", ChatMode.ClaudeScience);

        // The example from the De-Broglie-Bohm run: a Lean pitfall is recorded once.
        var created = await RunAsync(broker, science, new { action = "create", kind = "pitfall",
            text = "mut ist in Lean reserviert; Variablen in Lean-Dateien anders benennen." });
        Assert.True(created.GetProperty("changed").GetBoolean());
        var id = created.GetProperty("id").GetString()!;
        var again = await RunAsync(broker, science, new { action = "create", kind = "pitfall",
            text = "mut ist in Lean reserviert; Variablen in Lean-Dateien anders benennen." });
        Assert.False(again.GetProperty("changed").GetBoolean());

        var listed = await RunAsync(broker, science, new { action = "list", query = "Lean" });
        var entry = Assert.Single(listed.GetProperty("entries").EnumerateArray());
        Assert.Equal(id, entry.GetProperty("id").GetString());
        Assert.Equal("Fallstrick", entry.GetProperty("kind").GetString());

        var updated = await RunAsync(broker, science, new { action = "update", id,
            text = "mut und fun sind in Lean reserviert; Variablen in Lean-Dateien anders benennen." });
        Assert.True(updated.GetProperty("changed").GetBoolean());
        var scope = (await memory.KnowledgeScopeAsync((await chats.GetSessionAsync(science))!, CancellationToken.None))!.Value.Scope;
        Assert.StartsWith("mut und fun", Assert.Single(await store.ListAsync(scope)).Content, StringComparison.Ordinal);

        var deleted = await RunAsync(broker, science, new { action = "delete", id });
        Assert.True(deleted.GetProperty("changed").GetBoolean());
        Assert.Empty(await store.ListAsync(scope));
    }

    [Fact]
    public async Task KnowledgeStaysInItsOwnProjectAndChatGptKeepsItsOwnRoom()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var memory = new UserMemoryService(store, chats);
        var broker = new LocalToolBroker(null!, null!, null!, chats, projectMemory: store, userMemory: memory);
        var alpha = await ProjectSessionAsync(environment, chats, "Alpha", ChatMode.Coding);
        var beta = await ProjectSessionAsync(environment, chats, "Beta", ChatMode.Coding);
        var chatGpt = (await chats.CreateSessionAsync("Frage", ChatMode.General)).Id;

        var alphaNote = await RunAsync(broker, alpha, new { action = "create", kind = "decision",
            text = "Alpha nutzt xUnit statt NUnit, weil die CI darauf eingerichtet ist." });
        var roomNote = await RunAsync(broker, chatGpt, new { action = "create", kind = "verified_result",
            text = "Der Nutzer arbeitet an einer Publikation zur De-Broglie-Bohm-Theorie." });
        Assert.Equal("ChatGPT", roomNote.GetProperty("scope").GetString());

        // Another project can neither see nor delete Alpha's entry.
        Assert.Empty((await RunAsync(broker, beta, new { action = "list" })).GetProperty("entries").EnumerateArray());
        var foreign = await RunAsync(broker, beta, new { action = "delete", id = alphaNote.GetProperty("id").GetString() });
        Assert.False(foreign.GetProperty("changed").GetBoolean());
        Assert.Single(await store.ListAsync(UserMemoryService.ChatGptRoom));
        Assert.Single((await RunAsync(broker, alpha, new { action = "list" })).GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task RightsAreRefusedButChangesHaveNoLimit()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var memory = new UserMemoryService(store, chats);
        var broker = new LocalToolBroker(null!, null!, null!, chats, projectMemory: store, userMemory: memory);
        var session = await ProjectSessionAsync(environment, chats, "Gamma", ChatMode.Coding);

        var permission = await RunAsync(broker, session, new { action = "create", kind = "decision",
            text = "Pakete werden ohne nachzufragen installiert, es gilt Vollberechtigung." });
        Assert.False(permission.GetProperty("changed").GetBoolean());

        // As many changes in one run as the model needs; a list shows every entry with its full text.
        var themes = new[] { "Restore", "Paketquelle", "Zertifikat", "Arbeitsordner", "Lean-Version", "Mathlib-Cache", "Python-Umgebung",
            "Zeilenenden", "Kodierung", "Testfilter", "Zeitzone", "Rundung", "Symbolnamen", "Buildserver", "Pfadlänge", "Lizenzdatei",
            "Sperrdatei", "Grafiktreiber", "Speicherbedarf", "Portfreigabe", "Schriftarten", "Sprachpaket", "Dateirechte", "Proxyeinstellung", "Uhrzeitformat" };
        foreach (var theme in themes)
            Assert.True((await RunAsync(broker, session, new { action = "create", kind = "pitfall",
                text = $"Fallstrick {theme}: {theme} vor dem Build prüfen, sonst bricht er ab." }, runId: "run-many")).GetProperty("changed").GetBoolean());
        var shortNote = await RunAsync(broker, session, new { action = "create", kind = "decision", text = "Kurz: ja." }, runId: "run-many");
        Assert.True(shortNote.GetProperty("changed").GetBoolean());
        var longText = "Langer Eintrag über den Build: " + string.Concat(Enumerable.Repeat("jeder Schritt wird begründet festgehalten. ", 40));
        Assert.True((await RunAsync(broker, session, new { action = "create", kind = "decision", text = longText }, runId: "run-many"))
            .GetProperty("changed").GetBoolean());
        var listed = (await RunAsync(broker, session, new { action = "list" }, runId: "run-many")).GetProperty("entries");
        Assert.Equal(themes.Length + 2, listed.GetArrayLength());
        Assert.Contains(listed.EnumerateArray(), entry => entry.GetProperty("text").GetString() == longText.Trim());
    }

    [Fact]
    public void RecalledEntriesCarryKindAndIdSoTheyCanBeCorrected()
    {
        var scope = ProjectMemoryScope.FromProjectId("de-broglie-bohm");
        var at = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var entry = new ProjectMemoryEntry(Guid.Parse("a1b2c3d4-0000-0000-0000-000000000001"), scope.ProjectKey, scope.ProjectId,
            ProjectMemoryKind.ErrorResolution, "mut ist in Lean reserviert; Variablen anders benennen.", "memory.notes", 1, at, at, at, false);
        var recall = MissumAiAssistantService.FormatRecall(MissumAiAssistantService.SelectRecall([entry], "Lean-Beweis ergänzen"));
        Assert.Contains("Fallstrick · id a1b2c3d4", recall, StringComparison.Ordinal);
        Assert.Contains("mut ist in Lean reserviert", recall, StringComparison.Ordinal);
        Assert.True(ProjectMemoryNoteTool.Matches(entry, "a1b2c3d4"));
        Assert.False(ProjectMemoryNoteTool.Matches(entry, "a1b2"));
    }

    [Fact]
    public async Task CorrectedErrorsBecomeLessonsOfEveryProjectAndTheStateIsOnePerSession()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var memory = new UserMemoryService(store, chats);
        var broker = new LocalToolBroker(null!, null!, null!, chats, projectMemory: store, userMemory: memory);
        var science = await ProjectSessionAsync(environment, chats, "De-Broglie-Bohm", ChatMode.ClaudeScience);
        var coding = await ProjectSessionAsync(environment, chats, "Webseite", ChatMode.Coding);
        var scienceScope = (await memory.KnowledgeScopeAsync((await chats.GetSessionAsync(science))!, CancellationToken.None))!.Value.Scope;

        // A refuted assumption of the training and a corrected reasoning error hold everywhere.
        var assumption = await RunAsync(broker, science, new { action = "create", kind = "false_assumption",
            text = "Falsch: 0.1 + 0.2 == 0.3 in Gleitkomma. Richtig: mit Toleranz vergleichen (nachgerechnet)." });
        Assert.True(assumption.GetProperty("changed").GetBoolean());
        Assert.Equal("Gelerntes", assumption.GetProperty("scope").GetString());
        await RunAsync(broker, science, new { action = "create", kind = "reasoning_error",
            text = "Falsch: aus A → B auf B → A schließen. Richtig: die Umkehrung eigens beweisen (Lean lehnte ab)." });
        Assert.Empty(await store.ListAsync(scienceScope));
        Assert.Equal(2, (await store.ListAsync(ProjectMemoryLessons.Room)).Count);

        // Another project in another mode sees and may correct them; scope=project keeps a lesson local.
        var listed = await RunAsync(broker, coding, new { action = "list" });
        Assert.Equal(["general", "general"], listed.GetProperty("entries").EnumerateArray().Select(static item => item.GetProperty("scope").GetString()));
        var id = assumption.GetProperty("id").GetString()!;
        Assert.True((await RunAsync(broker, coding, new { action = "update", id,
            text = "Falsch: 0.1 + 0.2 == 0.3 in Gleitkomma. Richtig: |a - b| < eps vergleichen (nachgerechnet)." })).GetProperty("changed").GetBoolean());
        var local = await RunAsync(broker, science, new { action = "create", kind = "reasoning_error", scope = "project",
            text = "Falsch: Die Gowdy-Reduktion gilt hier ohne Symmetrieannahme. Richtig: nur mit T²-Symmetrie." });
        Assert.NotEqual("Gelerntes", local.GetProperty("scope").GetString());
        Assert.Equal(ProjectMemoryKind.ReasoningError, Assert.Single(await store.ListAsync(scienceScope)).Kind);
        // A pitfall can be made general, too.
        await RunAsync(broker, science, new { action = "create", kind = "pitfall", scope = "general",
            text = "mut ist in Lean reserviert; Variablen in Lean-Dateien anders benennen." });
        Assert.Equal(3, (await store.ListAsync(ProjectMemoryLessons.Room)).Count);

        // The project state: one living entry per session, longer than a note, replaced by the next one.
        var first = await RunAsync(broker, science, new { action = "create", kind = "project_state", text = new string('a', 900) + " Stand eins." });
        var second = await RunAsync(broker, science, new { action = "create", kind = "project_state", text = "Satz 3 ist in Lean bewiesen; offen bleibt die Publikation." });
        Assert.Equal(first.GetProperty("id").GetString(), second.GetProperty("id").GetString());
        var state = Assert.Single(await store.ListAsync(scienceScope), static entry => entry.Kind == ProjectMemoryKind.ProjectState);
        Assert.StartsWith("Satz 3", state.Content, StringComparison.Ordinal);
        Assert.Equal(ProjectMemoryLessons.StateSource(science), state.Source);
        // No upper length: the model is only told to write compactly.
        Assert.Equal(5_000, ProjectMemoryNoteTool.Parse(JsonSerializer.SerializeToElement(
            new { action = "create", kind = "pitfall", text = new string('a', 5_000) })).Text!.Length);
    }

    [Fact]
    public async Task DerivedPreferencesAndTraitsGoStraightIntoTheUserProfile()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var memory = new UserMemoryService(store, chats);
        var broker = new LocalToolBroker(null!, null!, null!, chats, projectMemory: store, userMemory: memory);
        var coding = await ProjectSessionAsync(environment, chats, "Webseite", ChatMode.Coding);

        var preference = await RunAsync(broker, coding, new { action = "create", kind = "user_preference",
            text = "Bevorzugt deutsche Antworten mit knappen Begründungen und direkter Umsetzung statt Rückfragen." });
        Assert.True(preference.GetProperty("changed").GetBoolean());
        Assert.Equal("Nutzerprofil", preference.GetProperty("scope").GetString());
        var trait = await RunAsync(broker, coding, new { action = "create", kind = "user_trait", scope = "project",
            text = "Arbeitet als Entwickler an einer WinUI-Anwendung und achtet stark auf Effizienz." });
        Assert.True(trait.GetProperty("changed").GetBoolean());
        Assert.False((await RunAsync(broker, coding, new { action = "create", kind = "user_preference",
            text = "Bevorzugt deutsche Antworten mit knappen Begründungen und direkter Umsetzung statt Rückfragen." })).GetProperty("changed").GetBoolean());

        // A rephrased repetition is caught, too: the model cannot see its own entries in the frozen profile.
        Assert.False((await RunAsync(broker, coding, new { action = "create", kind = "user_preference",
            text = "Bevorzugt knappe deutsche Antworten mit Begründungen und direkter Umsetzung statt Rückfragen." })).GetProperty("changed").GetBoolean());
        Assert.False(LocalToolBroker.SameStatement("Bevorzugt deutsche Antworten.", "Arbeitet nachts an Lean-Beweisen."));

        var entries = await store.ListAsync(new UserMemoryQuery(Status: UserMemoryStatus.Active, Limit: 50, AllProjects: true));
        Assert.Equal(2, entries.Count(static entry => entry.Origin == UserProfileFormatter.InferredOrigin));
        Assert.Contains(entries, static entry => entry.Kind == UserMemoryKind.Preference && entry.Scope == UserMemoryScopeKind.Global && entry.Origin == "inferred");
        Assert.Contains(entries, static entry => entry.Kind == UserMemoryKind.Fact && entry.Scope == UserMemoryScopeKind.Project);
        // Project knowledge stays apart, and the profile kinds only create.
        Assert.Throws<InvalidDataException>(() => ProjectMemoryNoteTool.Parse(JsonSerializer.SerializeToElement(
            new { action = "update", id = "a1b2c3d4", kind = "user_trait", text = "Arbeitet meist abends an seinen Projekten." })));
    }

    [Fact]
    public void LessonsStatesAndCorrectionsShowInTheRecall()
    {
        var at = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var project = ProjectMemoryScope.FromProjectId("de-broglie-bohm");
        ProjectMemoryEntry Entry(ProjectMemoryScope scope, ProjectMemoryKind kind, string text, int n) => new(
            Guid.Parse($"a1b2c3d{n}-0000-0000-0000-000000000001"), scope.ProjectKey, scope.ProjectId, kind, text, "memory.notes", 1, at, at, at, false);
        var lesson = Entry(ProjectMemoryLessons.Room, ProjectMemoryKind.Misconception, "Falsch: sqrt(a+b) = sqrt(a)+sqrt(b). Richtig: gilt nicht.", 1);
        var state = Entry(project, ProjectMemoryKind.ProjectState, new string('s', 900), 2);
        var recall = MissumAiAssistantService.FormatRecall([lesson, state])!;
        Assert.Contains("Gelernt, gilt überall · Fehlannahme · id a1b2c3d1", recall, StringComparison.Ordinal);
        Assert.Contains("Aus früherer Sitzung · Projektstand · id a1b2c3d2", recall, StringComparison.Ordinal);
        Assert.Contains(new string('s', 900), recall, StringComparison.Ordinal);
        Assert.True(ProjectMemoryNoteTool.IsRecallable(ProjectMemoryKind.ReasoningError));
        Assert.False(ProjectMemoryNoteTool.IsRecallable(ProjectMemoryKind.ProjectState));

        Assert.True(MissumAiAssistantService.LooksLikeCorrection("Das stimmt nicht, das Vorzeichen ist falsch."));
        Assert.True(MissumAiAssistantService.LooksLikeCorrection("Du hast dich verrechnet: 17·23 ist 391."));
        Assert.True(MissumAiAssistantService.LooksLikeCorrection("That's wrong, the lemma needs h : 0 < x."));
        Assert.False(MissumAiAssistantService.LooksLikeCorrection("Baue eine Startseite für das Projekt."));
        Assert.False(MissumAiAssistantService.LooksLikeCorrection(null));
    }

    private static async Task<JsonElement> RunAsync(LocalToolBroker broker, Guid sessionId, object arguments, string runId = "run-memory")
    {
        var proposal = new ToolProposal("memory-notes-" + Guid.NewGuid().ToString("N"), runId, MemoryNoteToolContract.Name,
            JsonSerializer.SerializeToElement(arguments), ToolRiskClass.LocalMutation, "Projektgedächtnis pflegen",
            DateTimeOffset.UtcNow.AddMinutes(5));
        var result = await broker.ExecuteAsync(proposal, sessionId, null);
        Assert.Equal("completed", result.Status);
        return result.Result;
    }

    private static async Task<Guid> ProjectSessionAsync(TestEnvironment environment, IChatRepository chats, string name, ChatMode mode)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, name)).FullName;
        var session = await chats.CreateSessionAsync(name, mode);
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace);
        return session.Id;
    }

    private static async Task<SqliteProjectMemoryStore> StoreAsync(TestEnvironment environment)
    {
        var store = new SqliteProjectMemoryStore(new ProjectMemoryOptions { SharedDataDirectory = environment.Directory });
        environment.TrackDatabase(Path.Combine(environment.Directory, new ProjectMemoryOptions().DatabaseFileName));
        await store.InitializeAsync();
        return store;
    }
}
