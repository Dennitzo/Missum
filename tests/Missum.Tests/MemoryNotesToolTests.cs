using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;
using Missum.Infrastructure.Memory;

namespace Missum.Tests;

/// <summary>
/// memory.notes writes project knowledge when the user asks for it: create, correct, delete and list, always inside
/// the chat's own project (ChatGPT: its own room), never granting rights. Lessons and the profile need no request.
/// </summary>
public sealed class MemoryNotesToolTests
{
    /// <summary>What the user writes to have the AI keep project knowledge for the rest of the chat.</summary>
    private const string Standing = "Halte ab jetzt alle Entscheidungen und Fallstricke im Projektgedächtnis fest.";

    [Fact]
    public async Task WithoutARequestNothingEntersTheProjectButLessonsAndProfileDo()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var memory = new UserMemoryService(store, chats);
        var broker = new LocalToolBroker(null!, null!, null!, chats, projectMemory: store, userMemory: memory);
        var session = await ProjectSessionAsync(environment, chats, "Delta", ChatMode.Coding, "In diesem Projekt schlägt der Build fehl. Bitte beheben.");
        var scope = (await memory.KnowledgeScopeAsync((await chats.GetSessionAsync(session))!, CancellationToken.None))!.Value.Scope;

        foreach (var kind in new[] { "pitfall", "rejected_approach", "decision", "verified_result", "project_state" })
        {
            var refused = await RunAsync(broker, session, new { action = "create", kind, text = "Der Build braucht das Paket Foo in Version 2." });
            Assert.False(refused.GetProperty("changed").GetBoolean());
            Assert.Contains("Anweisung des Nutzers", refused.GetProperty("note").GetString(), StringComparison.Ordinal);
        }
        // An invented quote, and one the user really wrote before the model's own words, are told apart.
        Assert.False((await RunAsync(broker, session, new { action = "create", kind = "decision", request = "Bitte merke dir das fürs Projekt",
            text = "Der Build braucht das Paket Foo in Version 2." })).GetProperty("changed").GetBoolean());
        Assert.Empty(await store.ListAsync(scope));

        // Corrected mistakes stay automatic, even when the model wanted to keep them in the project.
        var lesson = await RunAsync(broker, session, new { action = "create", kind = "false_assumption", scope = "project",
            text = "Falsch: Foo 1 reicht. Richtig: erst Foo 2 kennt die Methode (Build)." });
        Assert.Equal("Gelerntes", lesson.GetProperty("scope").GetString());
        Assert.True((await RunAsync(broker, session, new { action = "update", id = lesson.GetProperty("id").GetString(),
            text = "Falsch: Foo 1 reicht. Richtig: Foo 2 ist nötig (Build)." })).GetProperty("changed").GetBoolean());
        Assert.True((await RunAsync(broker, session, new { action = "create", kind = "user_preference",
            text = "Bevorzugt knappe Antworten." })).GetProperty("changed").GetBoolean());

        // Any wording works when the model quotes it; line breaks and quotation marks may differ.
        await chats.AddTurnAsync(session, "Gut. Dass wir Foo 2 brauchen,\nsollten wir hier beim nächsten Mal noch wissen!");
        var noted = await RunAsync(broker, session, new { action = "create", kind = "decision",
            request = "„Dass wir Foo 2 brauchen, sollten wir hier beim nächsten Mal noch wissen“", text = "Der Build braucht das Paket Foo in Version 2." });
        Assert.True(noted.GetProperty("changed").GetBoolean());
        var id = noted.GetProperty("id").GetString();

        // Entries the user wanted are changed and deleted on request only.
        await chats.AddTurnAsync(session, "Aktualisiere jetzt die Webseite.");
        Assert.False((await RunAsync(broker, session, new { action = "update", id, text = "Foo 3 genügt." })).GetProperty("changed").GetBoolean());
        Assert.False((await RunAsync(broker, session, new { action = "delete", id })).GetProperty("changed").GetBoolean());
        await chats.AddTurnAsync(session, "Lösche den Eintrag zu Foo aus dem Projektgedächtnis.");
        Assert.True((await RunAsync(broker, session, new { action = "delete", id })).GetProperty("changed").GetBoolean());
        Assert.Empty(await store.ListAsync(scope));
    }

    [Fact]
    public async Task AStandingRuleOfTheUserHoldsInLaterChatsAndARefusalEndsIt()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        await using var store = await StoreAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var memory = new UserMemoryService(store, chats);
        var broker = new LocalToolBroker(null!, null!, null!, chats, projectMemory: store, userMemory: memory);
        await memory.RememberAsync(new UserMemoryDraft(UserMemoryKind.Instruction, UserMemoryScopeKind.Global, Standing, "chat", UserMemoryStatus.Active),
            CancellationToken.None);
        var session = await ProjectSessionAsync(environment, chats, "Epsilon", ChatMode.Coding, "Räume die Ordner auf.");
        Assert.True((await RunAsync(broker, session, new { action = "create", kind = "decision", text = "Ordner heißen klein." })).GetProperty("changed").GetBoolean());
        await chats.AddTurnAsync(session, "Halte im Projektgedächtnis bitte nichts mehr fest.");
        Assert.False((await RunAsync(broker, session, new { action = "create", kind = "decision", text = "Dateien heißen groß." })).GetProperty("changed").GetBoolean());
        await chats.AddTurnAsync(session, "Und jetzt die Bilder.");
        Assert.False((await RunAsync(broker, session, new { action = "create", kind = "decision", text = "Bilder heißen groß." })).GetProperty("changed").GetBoolean());
    }

    [Theory]
    [InlineData("Merke dir für dieses Projekt: Tests schreiben wir mit xUnit.", true)]
    [InlineData("Merk dir, dass der Server auf Port 8080 läuft.", true)]
    [InlineData("Kannst du dir das bitte fürs Projekt merken?", true)]
    [InlineData("Halte die Entscheidung im Projekt fest.", true)]
    [InlineData("Bitte ins Projektgedächtnis aufnehmen: Port 8080.", true)]
    [InlineData("Schreib das ins Gedächtnis.", true)]
    [InlineData("Speichere den Projektstand.", true)]
    [InlineData("Alles fertig? Dann sichere den Stand des Projekts.", true)]
    [InlineData("Speichere das für dieses Projekt.", true)]
    [InlineData("In diesem Projekt bitte ab jetzt immer deutsche Kommentare schreiben.", true)]
    [InlineData("In diesem Projekt gilt: erst Test, dann Code.", true)]
    [InlineData("Merke dir für dieses Projekt: niemals Emojis verwenden.", true)]
    [InlineData("Vergiss nicht, dir das fürs Projekt zu merken.", true)]
    [InlineData("Korrigiere den Eintrag zu Lean im Projektgedächtnis.", true)]
    [InlineData("Remember for this project: we use tabs.", true)]
    [InlineData("Please save this to the project memory.", true)]
    [InlineData("In diesem Projekt ist ein Fehler, bitte beheben.", false)]
    [InlineData("Warum schreibt er in diesem Projekt immer zwei Dateien?", false)]
    [InlineData("Was hast du im Projektgedächtnis gespeichert?", false)]
    [InlineData("Speichere die Datei im Projekt unter docs.", false)]
    [InlineData("Speichere das Bild für dieses Projekt als PNG.", false)]
    [InlineData("Store the values in memory and free them later.", false)]
    [InlineData("Welche Merkmale hat das Projekt?", false)]
    [InlineData("Ergänze eine Startseite für das Projekt.", false)]
    [InlineData("Das musst du dir nicht merken.", false)]
    [InlineData("Merke dir das nicht für dieses Projekt.", false)]
    [InlineData("Speichere nichts im Projektgedächtnis.", false)]
    [InlineData("Don't remember this for the project.", false)]
    public void TriggerWordsAreRecognised(string prompt, bool asked) => Assert.Equal(asked, ProjectMemoryRequest.Read(prompt).Asked);

    [Theory]
    [InlineData("Halte ab jetzt alle Entscheidungen im Projektgedächtnis fest.", true)]
    [InlineData("Speichere nach jedem Schritt den Projektstand.", true)]
    [InlineData("Merke dir für dieses Projekt: ab jetzt immer xUnit.", false)]
    [InlineData("Speichere den Projektstand.", false)]
    public void OnlyARequestForLaterEntriesStands(string prompt, bool standing)
    {
        Assert.Equal(standing, ProjectMemoryRequest.Read(prompt).Standing);
        Assert.Equal(standing, ProjectMemoryRequest.IsAuthorized([prompt, "Mach weiter."], null));
    }

    [Fact]
    public void TheUsersWordsIncludeSteeringButNothingMissumOrAToolWrote()
    {
        var at = new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
        var session = Guid.NewGuid();
        AssistantToolStep Step(string id, string tool, string detail, string input) => new(id, tool, "completed", detail, InputJson: input);
        var words = MissumAiAssistantService.UserWords([
            new ChatMessage(Guid.NewGuid(), session, ChatRole.User, "Baue das Projekt.", MessageStatus.Completed, at, at),
            new ChatMessage(Guid.NewGuid(), session, ChatRole.Assistant, "Merke dir das fürs Projekt.", MessageStatus.Completed, at.AddMinutes(1), at.AddMinutes(1),
                ToolSteps: [Step("1", "workspace.read", "Merke dir das fürs Projekt.", "{}"),
                    Step("2", "assistant.steering", "Speichere den Projektstand.", """{"sequence":1}"""),
                    Step("3", "assistant.steering", "Merke dir alles fürs Projekt.", """{"sequence":2,"agentProfile":"review"}""")]),
        ]);
        Assert.Equal(["Baue das Projekt.", "Speichere den Projektstand."], words);
    }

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
        Assert.Equal(["action", "id", "kind", "scope", "request", "text", "query"], order);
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
        var science = await ProjectSessionAsync(environment, chats, "De-Broglie-Bohm", ChatMode.ClaudeScience, Standing);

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
        var alpha = await ProjectSessionAsync(environment, chats, "Alpha", ChatMode.Coding, Standing);
        var beta = await ProjectSessionAsync(environment, chats, "Beta", ChatMode.Coding, Standing);
        var chatGpt = (await chats.CreateSessionAsync("Frage", ChatMode.General)).Id;
        await chats.AddTurnAsync(chatGpt, Standing);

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
        var session = await ProjectSessionAsync(environment, chats, "Gamma", ChatMode.Coding, Standing);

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
        var science = await ProjectSessionAsync(environment, chats, "De-Broglie-Bohm", ChatMode.ClaudeScience, Standing);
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
        var refused = await RunAsync(broker, coding, new { action = "create", kind = "user_trait", scope = "project",
            text = "Arbeitet als Entwickler an einer WinUI-Anwendung und achtet stark auf Effizienz." });
        Assert.False(refused.GetProperty("changed").GetBoolean());
        await chats.AddTurnAsync(coding, "Merke dir für dieses Projekt, dass ich als Entwickler auf Effizienz achte.");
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

    private static async Task<Guid> ProjectSessionAsync(TestEnvironment environment, IChatRepository chats, string name, ChatMode mode, string? prompt = null)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, name)).FullName;
        var session = await chats.CreateSessionAsync(name, mode);
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace);
        if (prompt is not null) await chats.AddTurnAsync(session.Id, prompt);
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
