using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Ai.Contracts;
using Missum.App.Services.Company;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.Tests;

/// <summary>Regression tests for the logic review of the mode „Unternehmensführung“ (governance, policy, ledger, project approvals).</summary>
public sealed class CompanyReviewFixTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "missum-company-review", Guid.NewGuid().ToString("N"));
    private string _headquarters = null!;
    private string _site = null!;
    private SqliteCompanyLedger _ledger = null!;
    private CompanyToolExecutor _executor = null!;
    private CompanySessionContext _management = null!;
    private CompanyDescriptor _descriptor = null!;
    private string _area = null!;
    private int _proposal;

    public async Task InitializeAsync()
    {
        _headquarters = Path.Combine(_root, "hq");
        Directory.CreateDirectory(_headquarters);
        var directory = new CompanyDirectory(Path.Combine(_root, "akte"));
        _ledger = await directory.CreateAsync("Beispiel GmbH", _headquarters);
        await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Firma, "Beispiel GmbH",
            CompanyDirectory.FoundingData("Beispiel GmbH", "Werkzeuge bauen")), CompanyActor.Owner);
        _executor = new CompanyToolExecutor(new CompanyService(null!, NullLogger<CompanyService>.Instance));
        _descriptor = directory.List().Single();
        _management = new CompanySessionContext(_ledger, _descriptor, true, null, null, "Geschäftsführung", [], false);

        // A website following the Missum website contract, with one published and one draft item.
        _site = Path.Combine(_headquarters, "webseite", "Seite");
        Directory.CreateDirectory(Path.Combine(_site, "tools"));
        await File.WriteAllTextAsync(Path.Combine(_site, "tools", "build-site.mjs"), "// generator");
        await File.WriteAllTextAsync(Path.Combine(_site, "index.html"), "<html></html>");
        Directory.CreateDirectory(Path.Combine(_site, "content", "artikel", "live"));
        await File.WriteAllTextAsync(Path.Combine(_site, "content", "artikel", "live", "meta.json"), """{"status":"veroeffentlicht"}""");
        Directory.CreateDirectory(Path.Combine(_site, "content", "artikel", "neu"));
        await File.WriteAllTextAsync(Path.Combine(_site, "content", "artikel", "neu", "meta.json"), """{"status":"entwurf"}""");
        await CompanyProjects.SetBindingsAsync(_ledger, [new CompanyProjectBinding("codex", _site, "Seite", "voll", false)], null, CancellationToken.None);
        _area = (await CompanyProjects.BoundAsync(_ledger, CancellationToken.None)).Single().Id;
    }

    public async Task DisposeAsync()
    {
        await _ledger.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private Task<ClientToolResult> Call(CompanySessionContext context, string tool, string json) => _executor.ExecuteAsync(context,
        new ToolProposal("p-" + (++_proposal).ToString(System.Globalization.CultureInfo.InvariantCulture), "run-1", tool,
            JsonDocument.Parse(json).RootElement.Clone(), CompanyToolNames.RiskOf(tool), "Test", DateTimeOffset.UtcNow.AddMinutes(5)),
        "test-model", null, CancellationToken.None, Guid.NewGuid());

    private static string Id(ClientToolResult result) => result.Result.GetProperty("id").GetString()!;

    private CompanyPolicyContext SiteTask() =>
        new(false, new CompanyArea("BER-0001", "Seite", _site, "voll", "codex"), [new CompanyArea("BER-0001", "Seite", _site, "voll", "codex")], @"C:\Code\Missum", true, Path.Combine(_root, "akte"));

    private string? Check(CompanyPolicyContext context, string tool, string json) => CompanyPolicy.Check(context, tool, Args(json), _site);

    // ── Policy ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("workspace.open")]
    [InlineData("computer.act")]
    [InlineData("browser.use")]
    [InlineData("unreal.python")]
    [InlineData("selfImprovement.build")]
    [InlineData("unknown.tool")]
    public void AutonomousRunsGetNoDesktopControlOrUnknownTools(string tool) => Assert.NotNull(Check(SiteTask(), tool, "{}"));

    [Fact]
    public void AutonomousRunsUseTheCodexWorkspaceTools()
    {
        Assert.Null(Check(SiteTask(), "document.create", """{"operation":"create","reference":"bericht","format":"markdown","sectionId":"a","content":"x"}"""));
        Assert.Null(Check(SiteTask(), "image.input", """{"operation":"file","path":"index.html"}"""));
        Assert.Contains("Bildschirm", Check(SiteTask(), "image.input", """{"operation":"capture"}"""));
        Assert.Null(Check(SiteTask(), "coding.process", """{"executable":"node","arguments":["tools/build-site.mjs"]}"""));
        Assert.NotNull(Check(SiteTask(), "coding.process", """{"executable":"cmd.exe","arguments":["/c","dir"]}"""));
    }

    [Fact]
    public void ResearchToolsStayAvailable()
    {
        Assert.Null(Check(SiteTask(), "web.search", """{"query":"x"}"""));
        var planning = new CompanyPolicyContext(true, null, [], null, true);
        Assert.Null(CompanyPolicy.Check(planning, "web.fetch", Args("""{"url":"https://example.org"}"""), _site));
        Assert.NotNull(CompanyPolicy.Check(planning, "math.lean", Args("{}"), _site));
    }

    [Theory]
    [InlineData("""{"executable":"python","arguments":["-c","open('C:/x','w')"]}""")]
    [InlineData("""{"executable":"python","arguments":["-W","ignore","-c","print(1)"]}""")]
    [InlineData("""{"executable":"node","arguments":["-e","require('fs')"]}""")]
    [InlineData("""{"executable":"node","arguments":["--eval=1"]}""")]
    [InlineData("""{"executable":"python","arguments":["C:\\Temp\\fremd.py"]}""")]
    [InlineData("""{"executable":"node","arguments":["-r","C:\\Temp\\hook.js","tools\\build-site.mjs"]}""")]
    [InlineData("""{"executable":"dotnet","arguments":["run","--project","C:\\Andere\\x.csproj"]}""")]
    [InlineData("""{"executable":"git","arguments":["-c","core.pager=calc","log"]}""")]
    [InlineData("""{"executable":"git","arguments":["diff","--output=C:\\Temp\\x"]}""")]
    [InlineData("""{"executable":"cmd.exe","arguments":["/c","dir"]}""")]
    [InlineData("""{"executable":"lake","arguments":["env","powershell"]}""")]
    public void CommandsCannotEscapeTheArea(string arguments) => Assert.NotNull(Check(SiteTask(), "coding.command", arguments));

    [Theory]
    [InlineData("""{"executable":"node","arguments":["tools/build-site.mjs"]}""")]
    [InlineData("""{"executable":"python","arguments":["-m","pytest"]}""")]
    [InlineData("""{"executable":"git","arguments":["log","--oneline"]}""")]
    public void OrdinaryCommandsInTheAreaWork(string arguments) => Assert.Null(Check(SiteTask(), "coding.command", arguments));

    [Fact]
    public void CommandsNeedAnAssignedArea()
    {
        var withoutArea = new CompanyPolicyContext(false, null, [], null, true);
        Assert.Contains("zugewiesenem Bereich", CompanyPolicy.Check(withoutArea, "coding.command", Args("""{"executable":"node","arguments":["x.mjs"]}"""), _site));
    }

    [Fact]
    public void WebsiteGeneratorDesignAndPublishedContentAreProtected()
    {
        var task = SiteTask();
        Assert.Contains("Git-Verzeichnis", Check(task, "coding.write", """{"path":".git/hooks/pre-commit","content":"x"}"""));
        Assert.Contains("eingefroren", Check(task, "coding.write", """{"path":"tools/build-site.mjs","content":"x"}"""));
        Assert.Contains("eingefroren", Check(task, "coding.write", """{"path":"templates/index.html","content":"x"}"""));
        Assert.Contains("Generierte", Check(task, "coding.edit", """{"path":"index.html","oldText":"a","newText":"b"}"""));
        Assert.Contains("Design", Check(task, "coding.write", """{"path":"assets/css/missum.css","content":"x"}"""));
        Assert.Contains("veroeffentlicht", Check(task, "coding.write", """{"path":"content/artikel/live/body.de.md","content":"x"}"""));
        Assert.Contains("_", Check(task, "coding.write", """{"path":"content/_altbestand.json","content":"[]"}"""));
        Assert.Contains("entwurf", Check(task, "coding.write", """{"path":"content/artikel/neu/meta.json","content":"{\"status\":\"veroeffentlicht\"}"}"""));
        Assert.NotNull(Check(task, "coding.edit", """{"path":"content/artikel/neu/meta.json","oldText":"entwurf","newText":"veroeffentlicht"}"""));
        Assert.Null(Check(task, "coding.write", """{"path":"content/artikel/neu/meta.json","content":"{\"status\":\"entwurf\"}"}"""));
        Assert.Null(Check(task, "coding.write", """{"path":"content/artikel/neu/body.de.md","content":"# Titel"}"""));
    }

    // ── Executor ───────────────────────────────────────────────────────

    private async Task<string> DirectiveAsync() =>
        (await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "Werkzeug bauen", new JsonObject { ["text"] = "Werkzeug bauen" }), CompanyActor.Owner)).Value.Id;

    [Fact]
    public async Task OnlyTheTasksOwnRunClosesIt()
    {
        var directive = await DirectiveAsync();
        var task = Id(await Call(_management, CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Bauen","weisung":"{{directive}}","bereich":"{{_area}}"}"""));
        Assert.Contains("startet Missum selbst", (await Call(_management, CompanyToolNames.Task, $$"""{"aktion":"starten","id":"{{task}}"}""")).Message);
        await _ledger.UpdateAsync(new CompanyUpdateRequest(task, Status: "laeuft"), CompanyActor.Host());
        Assert.Contains("schließt keine Aufgaben", (await Call(_management, CompanyToolNames.Task, $$"""{"aktion":"erledigt","id":"{{task}}","ergebnis":"x"}""")).Message);
        var run = new CompanySessionContext(_ledger, _descriptor, false, task, null, "Ausführung", [], true);
        Assert.Equal("completed", (await Call(run, CompanyToolNames.Task, $$"""{"aktion":"erledigt","id":"{{task}}","ergebnis":"Gebaut"}""")).Status);
    }

    [Fact]
    public async Task ObjectionPeriodAndCriteriaCannotBeBypassed()
    {
        var large = await Call(_management, CompanyToolNames.Initiative, """{"aktion":"anlegen","titel":"Groß","ziel":"z","wert":"w","erfolgskriterium":"k","pruefer":"inhaber","abbruchkriterium":"a","budget_stunden":40}""");
        Assert.Equal("einspruchsfrist", large.Result.GetProperty("status").GetString());
        Assert.Contains("Einspruchsfrist", (await Call(_management, CompanyToolNames.Initiative, $$"""{"aktion":"fortsetzen","id":"{{Id(large)}}"}""")).Message);
        Assert.Contains("aktive Vorhaben", (await Call(_management, CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"x","vorhaben":"{{Id(large)}}","bereich":"{{_area}}"}""")).Message);

        var small = await Call(_management, CompanyToolNames.Initiative, """{"aktion":"anlegen","titel":"Klein","ziel":"z","wert":"w","erfolgskriterium":"k","pruefer":"inhaber","abbruchkriterium":"a","budget_stunden":5}""");
        Assert.Contains("vorab festgelegt", (await Call(_management, CompanyToolNames.Initiative, $$"""{"aktion":"aendern","id":"{{Id(small)}}","pruefer":"host"}""")).Message);
        Assert.Contains("großen Vorhaben", (await Call(_management, CompanyToolNames.Initiative, $$"""{"aktion":"aendern","id":"{{Id(small)}}","budget_stunden":200}""")).Message);
    }

    [Fact]
    public async Task ToolsCheckTheKindOfTheirTarget()
    {
        var decision = Id(await Call(_management, CompanyToolNames.Decide, """{"titel":"A","kontext":"k","optionen":["A","B"],"wahl":"A","begruendung":"b"}"""));
        Assert.Contains("erwartet", (await Call(_management, CompanyToolNames.Layout, $$"""{"aktion":"archivieren","ziel":"modul","id":"{{decision}}","begruendung":"weg"}""")).Message);
        Assert.Contains("erwartet", (await Call(_management, CompanyToolNames.Initiative, $$"""{"aktion":"abbrechen","id":"{{decision}}"}""")).Message);
        Assert.Contains("erwartet", (await Call(_management, CompanyToolNames.PublishRequest, $$"""{"titel":"x","art":"artikel","realitaet":"real","aussagen":[],"inhalt":"{{decision}}"}""")).Message);
        Assert.False((await _ledger.GetAsync(decision))!.Archived);
    }

    [Fact]
    public async Task FactsNeedObservedEvidence()
    {
        var claim = Id(await Call(_management, CompanyToolNames.Learn, """{"aussage":"Der Generator ist deterministisch.","unterart":"behauptung"}"""));
        Assert.Contains("kein Beleg", (await Call(_management, CompanyToolNames.Learn, $$"""{"aussage":"Alle Seiten sind bytegleich.","unterart":"fakt","belege":["{{claim}}"]}""")).Message);
        Assert.Contains("weder", (await Call(_management, CompanyToolNames.Learn, """{"aussage":"Alle Seiten sind bytegleich.","unterart":"fakt","belege":["mein Gedächtnis"]}""")).Message);
    }

    [Fact]
    public async Task ApprovedProjectsAreOnlyChangedByTheOwner()
    {
        Assert.Contains("Inhaber", (await Call(_management, CompanyToolNames.Layout, $$"""{"aktion":"aendern","ziel":"bereich","id":"{{_area}}","titel":"Anders"}""")).Message);
        Assert.Contains("Inhaber", (await Call(_management, CompanyToolNames.Layout, """{"aktion":"anlegen","ziel":"bereich","titel":"Doppelt"}""")).Message);
        Assert.Equal("Seite", (await _ledger.GetAsync(_area))!.Title);
    }

    [Fact]
    public async Task AutonomyLevelZeroPutsEveryTaskBeforeTheOwner()
    {
        await _ledger.UpdateAsync(new CompanyUpdateRequest("FIRMA", Data: new JsonObject { ["autonomiestufe"] = 0 }), CompanyActor.Owner);
        var directive = await DirectiveAsync();
        var task = Id(await Call(_management, CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"Bauen","weisung":"{{directive}}","bereich":"{{_area}}"}"""));
        var request = (await _ledger.ListAsync(CompanyKinds.Anfrage, status: "offen")).Single();
        Assert.Equal("zustimmung", request.Text("art"));
        var service = new CompanyService(null!, NullLogger<CompanyService>.Instance);
        await service.AnswerRequestAsync(_ledger, request.Id, "angenommen", null);
        Assert.True((await _ledger.GetAsync(task))!.Flag("freigegeben"));
        await Assert.ThrowsAsync<CompanyValidationException>(() => service.AnswerRequestAsync(_ledger, request.Id, "angenommen", null));
    }

    [Fact]
    public async Task OwnerConfirmationReachesAnInitiative()
    {
        var initiative = Id(await Call(_management, CompanyToolNames.Initiative, """{"aktion":"anlegen","titel":"Klein","ziel":"z","wert":"w","erfolgskriterium":"k","pruefer":"inhaber","abbruchkriterium":"a"}"""));
        var request = Id(await Call(_management, CompanyToolNames.Initiative, $$"""{"aktion":"erreicht","id":"{{initiative}}","begruendung":"fertig"}"""));
        await new CompanyService(null!, NullLogger<CompanyService>.Instance).AnswerRequestAsync(_ledger, request, "angenommen", null);
        Assert.Equal("erreicht", (await _ledger.GetAsync(initiative))!.Status);
    }

    [Fact]
    public async Task AutonomyProposalsNeedTheOwnersYes()
    {
        var proposal = await Call(_management, CompanyToolNames.Ask, """{"art":"vorschlag","gegenstand":"Mehr Autonomie","vorschlag_art":"autonomie","vorschlag_daten":"{\"autonomiestufe\":2}"}""");
        Assert.Equal("completed", proposal.Status);
        var stored = (await _ledger.GetAsync(Id(proposal)))!;
        Assert.Null(stored.Text("frist"));
        Assert.Null(await CompanyService.ApplyProposalAsync(_ledger, stored, "Frist", byOwner: false));
        await CompanyService.ApplyProposalAsync(_ledger, stored, "Inhaber", byOwner: true);
        Assert.Equal(2, (await _ledger.GetAsync("FIRMA"))!.Number("autonomiestufe"));
    }

    // ── Ledger ─────────────────────────────────────────────────────────

    [Fact]
    public async Task LinksAreJournaledAndInternalMetaIsNot()
    {
        var directive = await DirectiveAsync();
        var decision = Id(await Call(_management, CompanyToolNames.Decide, $$"""{"titel":"A","kontext":"k","optionen":["A","B"],"wahl":"A","begruendung":"b","bezug":"{{directive}}"}"""));
        var entry = (await _ledger.JournalAsync(objectId: decision)).Single();
        Assert.Contains("basiert_auf", entry.AfterJson, StringComparison.Ordinal);
        Assert.NotNull(entry.SessionId);
        var before = (await _ledger.VerifyChainAsync()).Entries;
        await _ledger.WriteMetaAsync("_export_seq", "17", CompanyActor.Host());
        Assert.Equal(before, (await _ledger.VerifyChainAsync()).Entries);
        await _ledger.WriteMetaAsync("betrieb", "laeuft", CompanyActor.Owner);
        Assert.Equal(before + 1, (await _ledger.VerifyChainAsync()).Entries);
    }

    [Fact]
    public async Task QueryValuesFollowTheFieldType()
    {
        var directive = await DirectiveAsync();
        await Call(_management, CompanyToolNames.Task, $$"""{"aktion":"anlegen","titel":"A","weisung":"{{directive}}","bereich":"{{_area}}","rang":3}""");
        var result = await _ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"aufgabe","filter":[{"feld":"rang","op":"ist","wert":"3"}],"mass":"anzahl"}"""));
        Assert.Equal(1, result.Value);
    }

    [Fact]
    public async Task GermanDatesAreNotMisread()
    {
        await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Ziel, "Ziel",
            new JsonObject { ["beschreibung"] = "b", ["faellig"] = "05.12.2026" }), CompanyActor.Owner));
    }

    [Fact]
    public async Task RecurringFindingsStayOne()
    {
        await CompanySitePipeline.RecordFindingAsync(_ledger, null, "export", "Export schlug fehl", CancellationToken.None);
        await CompanySitePipeline.RecordFindingAsync(_ledger, null, "export", "Export schlug fehl", CancellationToken.None);
        Assert.Single(await _ledger.ListAsync(CompanyKinds.Befund, status: "offen"));
    }
}
