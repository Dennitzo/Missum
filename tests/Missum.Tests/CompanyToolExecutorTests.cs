using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Ai.Contracts;
using Missum.App.Services.Company;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.Tests;

public sealed class CompanyToolExecutorTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "missum-company-tool-tests", Guid.NewGuid().ToString("N"));
    private SqliteCompanyLedger _ledger = null!;
    private CompanyToolExecutor _executor = null!;
    private CompanySessionContext _management = null!;
    private string _project = null!;
    private string _meetings = null!;
    private string _research = null!;
    private int _proposal;

    public async Task InitializeAsync()
    {
        var directory = new CompanyDirectory(Path.Combine(_root, "akte"));
        var headquarters = Path.Combine(_root, "hq");
        Directory.CreateDirectory(headquarters);
        _ledger = await directory.CreateAsync("Missum Labs", headquarters);
        await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Firma, "Missum Labs",
            CompanyDirectory.FoundingData("Missum Labs", "Labor")), CompanyActor.Owner);
        _executor = new CompanyToolExecutor(new CompanyService(null!, NullLogger<CompanyService>.Instance));
        var descriptor = directory.List().Single();
        _management = new CompanySessionContext(_ledger, descriptor, true, null, null, "Geschäftsführung", [], false);
        string Folder(string name) { var path = Path.Combine(_root, "projekte", name); Directory.CreateDirectory(path); return path; }
        await CompanyProjects.SetBindingsAsync(_ledger,
        [
            new CompanyProjectBinding("codex", Folder("Werk"), "Werk", "voll", false),
            new CompanyProjectBinding("meetings", Folder("Runde"), "Runde", "lesen", false),
            new CompanyProjectBinding("chatgpt", Folder("Recherche"), "Recherche", "voll", false),
        ], null, CancellationToken.None);
        var bound = await CompanyProjects.BoundAsync(_ledger, CancellationToken.None);
        _project = bound.Single(item => item.Title == "Werk").Id;
        _meetings = bound.Single(item => item.Title == "Runde").Id;
        _research = bound.Single(item => item.Title == "Recherche").Id;
    }

    public async Task DisposeAsync()
    {
        await _ledger.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Task<ClientToolResult> Call(string tool, string json) => _executor.ExecuteAsync(_management,
        new ToolProposal("proposal-" + (++_proposal).ToString(System.Globalization.CultureInfo.InvariantCulture), "run-1", tool,
            JsonDocument.Parse(json).RootElement.Clone(), CompanyToolNames.RiskOf(tool), "Test", DateTimeOffset.UtcNow.AddMinutes(5)),
        "test-model", null, CancellationToken.None);

    private static string Id(ClientToolResult result) => result.Result.GetProperty("id").GetString()!;

    [Fact]
    public async Task ABlockedStepBecomesOnePermissionRequestThatTheOwnerCanGrant()
    {
        var refusal = new CompanyPolicyRefusal("Python-Code direkt auf der Befehlszeile (-c) braucht die Zustimmung des Inhabers.", "inline-code", "Code direkt auf der Befehlszeile ausführen");
        var first = await CompanyService.RequestPermissionAsync(_management, refusal, "coding.command", """{"executable":"python","arguments":["-c","print(1)"]}""");
        var second = await CompanyService.RequestPermissionAsync(_management, refusal, "coding.command", """{"executable":"python","arguments":["-c","print(2)"]}""");
        var requests = (await _ledger.ListAsync(CompanyKinds.Anfrage)).Where(static item => item.Text("berechtigung") == "inline-code").ToList();
        var request = Assert.Single(requests);
        Assert.Equal("zustimmung", request.Text("art"));
        Assert.Contains(request.Id, first, StringComparison.Ordinal);
        Assert.Contains("bereits angefragt", second, StringComparison.Ordinal);
        Assert.Empty(await CompanyService.GrantsAsync(_ledger));

        await new CompanyService(null!, NullLogger<CompanyService>.Instance).AnswerRequestAsync(_ledger, request.Id, "angenommen", null);
        Assert.Contains("inline-code", await CompanyService.GrantsAsync(_ledger));
        Assert.Equal(1, await CompanyService.AutonomyAsync(_ledger));
    }

    [Fact]
    public async Task ToolEvidenceOfTheSessionAndProjectFilesBecomeEvidence()
    {
        var data = Path.Combine(_root, "daten");
        var profile = new Missum.App.Services.AssistantRuntimeProfile("test", "Missum", data, new Uri("http://localhost:1"), 1, 2, data, "llama", data, "test");
        var executor = new CompanyToolExecutor(new CompanyService(null!, NullLogger<CompanyService>.Instance, profile));
        var session = Guid.NewGuid();
        var store = new Missum.Core.Coding.CodingRunEvidenceStore(data, session, "run-ev");
        var reference = await store.RecordAsync("p-1", "coding.read", JsonDocument.Parse("""{"path":"bericht.txt"}""").RootElement,
            JsonDocument.Parse("""{"content":"Der Bericht enthält drei Messreihen."}""").RootElement);
        var project = (await CompanyProjects.BoundAsync(_ledger, CancellationToken.None)).Single(item => item.Id == _project).Text("pfad")!;
        await File.WriteAllTextAsync(Path.Combine(project, "notiz.txt"), "Messreihen vom Montag");
        Task<ClientToolResult> Learn(string statement, string evidence, Guid sessionId, string tool = CompanyToolNames.Learn, string? json = null) => executor.ExecuteAsync(_management,
            new ToolProposal("proposal-" + (++_proposal).ToString(System.Globalization.CultureInfo.InvariantCulture), "run-ev", tool,
                JsonDocument.Parse(json ?? $$"""{"aussage":"{{statement}}","unterart":"fakt","belege":["{{evidence}}"]}""").RootElement.Clone(),
                CompanyToolNames.RiskOf(tool), "Test", DateTimeOffset.UtcNow.AddMinutes(5)), "test-model", project, CancellationToken.None, sessionId);

        var learned = await Learn("Der Bericht enthält drei Messreihen", reference.EvidenceId, session);
        Assert.Equal("completed", learned.Status);
        var evidence = (await _ledger.GetAsync((await _ledger.GetAsync(Id(learned)))!.List("belege").Single()))!;
        Assert.Equal((CompanyKinds.Beleg, "werkzeug"), (evidence.Kind, evidence.Text("art")));
        Assert.Contains("drei Messreihen", await File.ReadAllTextAsync(Path.Combine(_ledger.DirectoryPath, evidence.Text("pfad")!)), StringComparison.Ordinal);

        // Another session cannot cite this run's evidence; an unknown ID is refused with the reason.
        var foreign = await Learn("Die Messreihen stammen aus dem Bericht", reference.EvidenceId, Guid.NewGuid());
        Assert.Equal("failed", foreign.Status);
        Assert.Contains("in dieser Sitzung nicht", foreign.Message, StringComparison.Ordinal);

        // A publication request accepts project files and tool evidence in its brackets, like company.learn.
        var published = await Learn("", "", session, CompanyToolNames.PublishRequest,
            $$"""{"titel":"Messbericht","art":"berichte","slug":"messbericht","realitaet":"real","aussagen":["Es gibt Messreihen vom Montag [notiz.txt]","Der Bericht enthält drei Messreihen [{{reference.EvidenceId}}]"]}""");
        Assert.DoesNotContain("gibt es nicht", published.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("kein Beleg", published.Message ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OwnerPromptsInAProjectSessionAreWorkOrdersSettledByTheRun()
    {
        var companies = new CompanyService(null!, NullLogger<CompanyService>.Instance);
        var areas = await CompanyService.AreasAsync(_ledger);
        var area = areas.Single(item => item.Id == _project);
        var project = new CompanySessionContext(_ledger, _management.Company, false, null, area, CompanyOperationsService.ProjectSessionRole, areas, false);
        var session = Guid.NewGuid();
        var first = await companies.IssueOwnerOrderAsync(project, session, "Kapitel 3 überarbeiten");
        var second = await companies.IssueOwnerOrderAsync(project, session, "Abbildungen prüfen");
        Assert.Equal((CompanyKinds.Weisung, "in_arbeit", 1d), (first.Kind, (await _ledger.GetAsync(first.Id))!.Status, (await _ledger.GetAsync(first.Id))!.Number("prioritaet")));
        Assert.Contains("Kapitel 3 überarbeiten", first.Text("text"), StringComparison.Ordinal);
        await companies.SettleOwnerOrderAsync(project, session, "beendet");
        await companies.SettleOwnerOrderAsync(project, session, "fehlgeschlagen");
        Assert.Equal("erledigt", (await _ledger.GetAsync(first.Id))!.Status);
        Assert.Equal("offen", (await _ledger.GetAsync(second.Id))!.Status);

        // The run of a project session has no task of its own: it neither closes nor changes tasks.
        var task = await Call(CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Werkstück","weisung":"{{second.Id}}","bereich":"{{_project}}"}""");
        var proposal = new ToolProposal("proposal-p" + (++_proposal).ToString(System.Globalization.CultureInfo.InvariantCulture), "run-1", CompanyToolNames.Task,
            JsonDocument.Parse($$"""{"aktion":"aendern","id":"{{Id(task)}}","rang":1}""").RootElement.Clone(), CompanyToolNames.RiskOf(CompanyToolNames.Task), "Test", DateTimeOffset.UtcNow.AddMinutes(5));
        var change = await _executor.ExecuteAsync(project, proposal, "test-model", null, CancellationToken.None);
        Assert.Equal("failed", change.Status);
        Assert.Contains("Projektsitzung", change.Message, StringComparison.Ordinal);
        Assert.Contains("Priorität 1", Missum.App.Services.MissumAiAssistantService.OwnerOrderPrompt(project), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInterruptedWorkOrderSurvivesARestartAndIsSettledThroughItsSession()
    {
        var areas = await CompanyService.AreasAsync(_ledger);
        var project = new CompanySessionContext(_ledger, _management.Company, false, null, areas.Single(item => item.Id == _project), CompanyOperationsService.ProjectSessionRole, areas, false);
        var session = Guid.NewGuid();
        var order = await new CompanyService(null!, NullLogger<CompanyService>.Instance).IssueOwnerOrderAsync(project, session, "Gleichung verallgemeinern");
        Assert.Equal(session.ToString("D"), (await _ledger.GetAsync(order.Id))!.Text("sitzung"));

        // After a restart (new service, empty memory): „Anhalten“ or closing Missum only interrupts the order.
        var restarted = new CompanyService(null!, NullLogger<CompanyService>.Instance);
        await restarted.SettleOwnerOrderAsync(project, session, "abgebrochen");
        Assert.Equal("in_arbeit", (await _ledger.GetAsync(order.Id))!.Status);
        Assert.Equal(order.Id, Assert.Single(await CompanyService.OwnerOrdersInProgressAsync(_ledger)).Id);
        // The continued run ends and settles the order found through its session.
        await restarted.SettleOwnerOrderAsync(project, session, "beendet");
        Assert.Equal("erledigt", (await _ledger.GetAsync(order.Id))!.Status);

        // The owner's own stop discards a work order.
        var dropped = await restarted.IssueOwnerOrderAsync(project, session, "Abbildungen prüfen");
        restarted.NoteOwnerCancel(session);
        await restarted.SettleOwnerOrderAsync(project, session, "abgebrochen");
        Assert.Equal("verworfen", (await _ledger.GetAsync(dropped.Id))!.Status);
        Assert.Empty(await CompanyService.OwnerOrdersInProgressAsync(_ledger));
    }

    [Fact]
    public async Task OrdersWhoseSessionTheOwnerDeletedAreWithdrawnNotHandedOver()
    {
        var areas = await CompanyService.AreasAsync(_ledger);
        var project = new CompanySessionContext(_ledger, _management.Company, false, null, areas.Single(item => item.Id == _project), CompanyOperationsService.ProjectSessionRole, areas, false);
        var companies = new CompanyService(null!, NullLogger<CompanyService>.Instance);
        var deleted = Guid.NewGuid();
        var kept = Guid.NewGuid();
        var gone = await companies.IssueOwnerOrderAsync(project, deleted, "Gleichung verallgemeinern");
        var alive = await companies.IssueOwnerOrderAsync(project, kept, "Abbildungen prüfen");

        var dropped = await CompanyService.DropOrdersOfDeletedSessionsAsync(_ledger, session => Task.FromResult(session == kept));
        Assert.Equal([gone.Id], dropped);
        Assert.Equal("verworfen", (await _ledger.GetAsync(gone.Id))!.Status);
        Assert.Equal("in_arbeit", (await _ledger.GetAsync(alive.Id))!.Status);
        // The management never sees the withdrawn order as open work.
        Assert.DoesNotContain(await _ledger.ListAsync(CompanyKinds.Weisung, status: "offen"), item => item.Id == gone.Id);
        // Idempotent: a second start changes nothing.
        Assert.Empty(await CompanyService.DropOrdersOfDeletedSessionsAsync(_ledger, session => Task.FromResult(session == kept)));
    }

    [Fact]
    public async Task AWeisungFromTheSessionWindowIsNotDuplicatedAndSettledByItsRun()
    {
        var companies = new CompanyService(null!, NullLogger<CompanyService>.Instance);
        var session = Guid.NewGuid();
        var first = await companies.IssueManagementDirectiveAsync(_management, session, "Webseite prüfen");
        Assert.True(companies.OwnerDirectiveRunActive(_ledger.CompanyId));
        // The owner stops the run: the Weisung stays binding (open) and the marker goes away.
        companies.NoteOwnerCancel(session);
        await companies.SettleOwnerOrderAsync(_management, session, "abgebrochen");
        Assert.Equal("offen", (await _ledger.GetAsync(first.Id))!.Status);
        Assert.False(companies.OwnerDirectiveRunActive(_ledger.CompanyId));
        // Sending the same text again continues it instead of creating a second Weisung.
        var again = await companies.IssueManagementDirectiveAsync(_management, session, "  Webseite prüfen ");
        Assert.Equal(first.Id, again.Id);
        Assert.Single(await _ledger.ListAsync(CompanyKinds.Weisung));
        await companies.SettleOwnerOrderAsync(_management, session, "beendet");
        Assert.Equal("erledigt", (await _ledger.GetAsync(first.Id))!.Status);

        // With open tasks of the Weisung, it closes with its last task instead of with the run.
        var withTasks = await companies.IssueManagementDirectiveAsync(_management, session, "Artikel schreiben");
        await Call(CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Artikel","weisung":"{{withTasks.Id}}","bereich":"{{_project}}"}""");
        await companies.SettleOwnerOrderAsync(_management, session, "beendet");
        Assert.Equal("in_arbeit", (await _ledger.GetAsync(withTasks.Id))!.Status);
    }

    [Fact]
    public async Task TheManagementClosesFindingsWithADecision()
    {
        await CompanySitePipeline.RecordFindingAsync(_ledger, null, "richtlinie", "Gesperrter Aufruf ohne Wirkung.", CancellationToken.None);
        var finding = (await _ledger.ListAsync(CompanyKinds.Befund, status: "offen")).Single();
        var noFinding = await Call(CompanyToolNames.Decide, $$"""{"titel":"t","kontext":"k","optionen":["a","b"],"wahl":"a","begruendung":"b","bezug":"{{_project}}","befund_status":"behoben"}""");
        Assert.Equal("failed", noFinding.Status);
        var closed = await Call(CompanyToolNames.Decide, $$"""{"titel":"Sperre ist harmlos","kontext":"Gesperrt vor jeder Wirkung","optionen":["Akzeptieren","Nichts tun"],"wahl":"Akzeptieren","begruendung":"Kein Schaden","bezug":"{{finding.Id}}","befund_status":"akzeptiert"}""");
        Assert.Equal("completed", closed.Status);
        var after = (await _ledger.GetAsync(finding.Id))!;
        Assert.Equal("akzeptiert", after.Status);
        var entry = (await _ledger.JournalAsync(objectId: finding.Id))[^1];
        Assert.Contains(Id(closed), entry.Rationale, StringComparison.Ordinal);
        Assert.Equal("failed", (await Call(CompanyToolNames.Decide, $$"""{"titel":"x","kontext":"k","optionen":["a","b"],"wahl":"a","begruendung":"b","bezug":"{{finding.Id}}","befund_status":"behoben"}""")).Status);
    }

    [Fact]
    public async Task ASparteProposalAcceptsItsNameAsTitle()
    {
        var asked = await Call(CompanyToolNames.Ask, """{"art":"vorschlag","gegenstand":"Neue Sparte","vorschlag_art":"sparte","vorschlag_daten":"{\"name\":\"Forschung\",\"zweck\":\"Forschen\"}"}""");
        Assert.Equal("completed", asked.Status);
        var proposal = (await _ledger.GetAsync(Id(asked)))!;
        Assert.Contains("Forschung", proposal.Data["vorschlag_daten"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"name\"", proposal.Data["vorschlag_daten"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecisionInitiativeAndTaskFormATraceableChain()
    {
        var directive = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "Forschung zeigen",
            new System.Text.Json.Nodes.JsonObject { ["text"] = "Forschung zeigen" }), CompanyActor.Owner);
        var decision = await Call(CompanyToolNames.Decide, $$"""{"titel":"DBB zuerst","kontext":"Keine Publikation online","optionen":["DBB","Nichts tun"],"wahl":"DBB","begruendung":"Fertig","prognose_p":0.7,"bezug":"{{directive.Value.Id}}"}""");
        Assert.Equal("completed", decision.Status);
        var initiative = await Call(CompanyToolNames.Initiative, $$"""{"aktion":"anlegen","titel":"Research sichtbar","ziel":"z","wert":"w","erfolgskriterium":"Seite verlinkt","pruefer":"host","abbruchkriterium":"4 Wochen","bezug":"{{Id(decision)}}"}""");
        Assert.Equal("completed", initiative.Status);
        var task = await Call(CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Artikel schreiben","vorhaben":"{{Id(initiative)}}","bereich":"{{_project}}","rang":5}""");
        var trace = await _ledger.TraceAsync(Id(task));
        Assert.Contains(trace, step => step.Value.Id == directive.Value.Id);
        var show = await Call(CompanyToolNames.Show, $$"""{"id":"{{Id(task)}}","herkunft":true}""");
        Assert.True(show.Result.GetProperty("herkunft").GetArrayLength() >= 3);
    }

    [Fact]
    public async Task SelfInitiatedInitiativesAreLimited()
    {
        for (var index = 0; index < 2; index++)
        {
            var created = await Call(CompanyToolNames.Initiative, """{"aktion":"anlegen","titel":"Idee","ziel":"z","wert":"w","erfolgskriterium":"k","pruefer":"host","abbruchkriterium":"a"}""");
            Assert.Equal("completed", created.Status);
        }
        var third = await Call(CompanyToolNames.Initiative, """{"aktion":"anlegen","titel":"Noch eine","ziel":"z","wert":"w","erfolgskriterium":"k","pruefer":"host","abbruchkriterium":"a"}""");
        Assert.Equal("failed", third.Status);
        Assert.Contains("Grenze", third.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DuplicateKnowledgeMustBeDeclared()
    {
        var first = await Call(CompanyToolNames.Learn, """{"aussage":"Die Blender-Integration exportiert Szenen als FBX über ein Bridge-Add-on.","unterart":"behauptung"}""");
        Assert.Equal("completed", first.Status);
        var duplicate = await Call(CompanyToolNames.Learn, """{"aussage":"Die Blender-Integration exportiert Szenen als FBX über ein Bridge-Add-on!","unterart":"behauptung"}""");
        Assert.Equal("failed", duplicate.Status);
        Assert.Contains(Id(first), duplicate.Message, StringComparison.Ordinal);
        var declared = await Call(CompanyToolNames.Learn, $$"""{"aussage":"Die Blender-Integration exportiert Szenen als FBX über ein Bridge-Add-on!","unterart":"behauptung","gleich_wie":"{{Id(first)}}"}""");
        Assert.Equal("completed", declared.Status);
    }

    [Fact]
    public async Task ProposalsForDivisionsGoThroughTheObjectionPeriod()
    {
        var proposal = await Call(CompanyToolNames.Ask, """{"art":"vorschlag","gegenstand":"Eigene Sparte für Forschung","vorschlag_art":"sparte","vorschlag_titel":"Missum Research","vorschlag_daten":"{\"zweck\":\"Grundlagenforschung und Publikationen\"}"}""");
        Assert.Equal("completed", proposal.Status);
        var stored = await _ledger.GetAsync(Id(proposal));
        Assert.NotNull(stored!.Text("frist"));
        var division = await CompanyService.ApplyProposalAsync(_ledger, stored, "Frist abgelaufen", byOwner: false);
        Assert.Equal(CompanyKinds.Sparte, division!.Kind);
        Assert.Equal("Missum Research", division.Title);
        var direct = await Call(CompanyToolNames.Ask, """{"art":"vorschlag","gegenstand":"x","vorschlag_art":"sparte","vorschlag_daten":"{\"farbe\":\"rot\"}"}""");
        Assert.Equal("failed", direct.Status);
    }

    [Fact]
    public async Task LayoutCreatesValidatedModulesButNoProjects()
    {
        var view = await Call(CompanyToolNames.Layout, """{"aktion":"anlegen","ziel":"ansicht","titel":"Lage","zweck":"Überblick","symbol":"tacho"}""");
        Assert.Equal("completed", view.Status);
        var module = await Call(CompanyToolNames.Layout, $$"""{"aktion":"anlegen","ziel":"modul","titel":"Offene Aufgaben","ansicht":"{{Id(view)}}","typ":"liste","zweck":"Nächste Schritte","datenquelle":"{\"quelle\":\"aufgabe\",\"filter\":[{\"feld\":\"status\",\"op\":\"ist\",\"wert\":\"offen\"}],\"sortierung\":\"rang\",\"limit\":8}"}""");
        Assert.Equal("completed", module.Status);
        var area = await Call(CompanyToolNames.Layout, """{"aktion":"anlegen","ziel":"bereich","titel":"Privat","gruppe":"Werkstatt"}""");
        Assert.Equal("failed", area.Status);
        Assert.Contains("Inhaber", area.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TasksRunInAnApprovedProjectAndContinueOnlyThere()
    {
        var directive = (await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "Bauen",
            new System.Text.Json.Nodes.JsonObject { ["text"] = "Bauen" }), CompanyActor.Owner)).Value.Id;
        var missing = await Call(CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Ohne Projekt","weisung":"{{directive}}"}""");
        Assert.Equal("failed", missing.Status);
        Assert.Contains("bereich fehlt", missing.Message, StringComparison.Ordinal);
        var meeting = await Call(CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Im Meeting","weisung":"{{directive}}","bereich":"{{_meetings}}"}""");
        Assert.Equal("failed", meeting.Status);
        Assert.Contains("nur lesbar", meeting.Message, StringComparison.Ordinal);
        var first = await Call(CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Erster Schritt","weisung":"{{directive}}","bereich":"{{_project}}"}""");
        Assert.Equal("completed", first.Status);
        var elsewhere = await Call(CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Woanders","weisung":"{{directive}}","bereich":"{{_research}}","fortsetzung_von":"{{Id(first)}}"}""");
        Assert.Equal("failed", elsewhere.Status);
        var next = await Call(CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Zweiter Schritt","weisung":"{{directive}}","bereich":"{{_project}}","fortsetzung_von":"{{Id(first)}}"}""");
        Assert.Equal("completed", next.Status);
        Assert.Equal(Id(first), (await _ledger.GetAsync(Id(next)))!.Text("fortsetzung_von"));
    }

    [Fact]
    public async Task NewProjectsFollowTheAutonomyLevel()
    {
        var list = await Call(CompanyToolNames.Projects, """{"aktion":"liste"}""");
        Assert.Equal(3, list.Result.GetProperty("projekte").GetArrayLength());
        Assert.Contains("nicht einsehbar", list.Result.GetProperty("hinweis").GetString(), StringComparison.Ordinal);
        Assert.Equal("failed", (await Call(CompanyToolNames.Projects, """{"aktion":"anlegen","modus":"meetings","name":"Runde 2","zweck":"z"}""")).Status);

        // Level 1: a proposal the owner accepts creates the project.
        var proposal = await Call(CompanyToolNames.Projects, """{"aktion":"anlegen","modus":"codex","name":"Rechner","zweck":"Ein Rechenwerkzeug"}""");
        Assert.Equal("completed", proposal.Status);
        var request = (await _ledger.GetAsync(Id(proposal)))!;
        Assert.Equal(CompanyKinds.Anfrage, request.Kind);
        Assert.Null(await CompanyService.ApplyProposalAsync(_ledger, request, "Frist", byOwner: false));
        var accepted = await CompanyService.ApplyProposalAsync(_ledger, request, "Inhaber", byOwner: true);
        Assert.Equal(CompanyKinds.Bereich, accepted!.Kind);
        Assert.Equal(("codex", "voll", false), (accepted.Text("modus"), accepted.Text("rechte"), accepted.Flag("commit")));
        Assert.True(Directory.Exists(accepted.Text("pfad")));

        // Level 2: the company creates it directly and reports it.
        await _ledger.UpdateAsync(new CompanyUpdateRequest("FIRMA", Data: new System.Text.Json.Nodes.JsonObject { ["autonomiestufe"] = 2 }), CompanyActor.Owner);
        var direct = await Call(CompanyToolNames.Projects, """{"aktion":"anlegen","modus":"chatgpt","name":"Marktlage","zweck":"Recherche zum Markt"}""");
        Assert.True(direct.Status == "completed", direct.Message);
        Assert.Equal(CompanyKinds.Bereich, (await _ledger.GetAsync(Id(direct)))!.Kind);
        Assert.Contains(await _ledger.ListAsync(CompanyKinds.Befund, status: "offen"), finding => finding.Text("regel") == "neues-projekt");
    }

    [Fact]
    public async Task PublishRequestsNeedEvidenceForEveryClaim()
    {
        var missing = await Call(CompanyToolNames.PublishRequest, """{"titel":"Artikel","art":"artikel","realitaet":"real","aussagen":["Die Publikation hat 4.746 Beweise."]}""");
        Assert.Equal("failed", missing.Status);
        Assert.Contains("eckigen Klammern", missing.Message, StringComparison.Ordinal);
        var unknown = await Call(CompanyToolNames.PublishRequest, """{"titel":"Artikel","art":"artikel","realitaet":"real","aussagen":["Die Publikation hat 4.746 Beweise. [BEL-0099]"]}""");
        Assert.Equal("failed", unknown.Status);
    }
}
