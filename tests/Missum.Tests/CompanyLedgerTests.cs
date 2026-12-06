using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.Tests;

public sealed class CompanyLedgerTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "missum-company-tests", Guid.NewGuid().ToString("N"));
    private SqliteCompanyLedger _ledger = null!;
    private static readonly CompanyActor Model = CompanyActor.ModelRole("Geschäftsführung", "run-1", "session-1", "test-model");

    public async Task InitializeAsync()
    {
        var directory = new CompanyDirectory(_root);
        _ledger = await directory.CreateAsync("Missum Labs", Path.Combine(_root, "hq"));
        await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Firma, "Missum Labs",
            CompanyDirectory.FoundingData("Missum Labs", "Labor für lokale KI-Werkzeuge")), CompanyActor.Owner);
    }

    public async Task DisposeAsync()
    {
        await _ledger.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task WritesAreJournaledAndTheChainVerifies()
    {
        var directive = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "Forschung sichtbar machen",
            new JsonObject { ["text"] = "Forschung wie Google Labs sichtbar machen." }), CompanyActor.Owner);
        var task = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Aufgabe, "Forschungsseite schreiben",
            new JsonObject { ["beschreibung"] = "Artikel über De-Broglie-Bohm", ["weisung"] = directive.Value.Id, ["rang"] = 1 },
            Rationale: "Weisung umsetzen"), Model);
        await _ledger.UpdateAsync(new CompanyUpdateRequest(task.Value.Id, Status: "laeuft"), CompanyActor.Host());

        Assert.Equal("W-0001", directive.Value.Id);
        Assert.Equal("AUF-0001", task.Value.Id);
        var status = await _ledger.VerifyChainAsync();
        Assert.True(status.Intact, status.Problem);
        Assert.Equal(4, status.Entries);
        var journal = await _ledger.JournalAsync(objectId: task.Value.Id);
        Assert.Equal(["anlegen", "status:laeuft"], journal.Select(static entry => entry.Operation));
        Assert.Equal(CompanyActorClass.Model, journal[0].ActorClass);
        Assert.Equal("Weisung umsetzen", journal[0].Rationale);
    }

    [Fact]
    public async Task JournalRowsCannotBeChangedOrDeleted()
    {
        await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "Test", new JsonObject { ["text"] = "Test" }), CompanyActor.Owner);
        await using var connection = new SqliteConnection("Data Source=" + _ledger.DatabasePath + ";Pooling=False");
        await connection.OpenAsync();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE journal SET rationale='x' WHERE seq=1;";
        Assert.Throws<SqliteException>(() => update.ExecuteNonQuery());
        using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM objects WHERE id='W-0001';";
        Assert.Throws<SqliteException>(() => delete.ExecuteNonQuery());
    }

    [Fact]
    public async Task TamperingIsDetectedByChainVerification()
    {
        await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "Test", new JsonObject { ["text"] = "Test" }), CompanyActor.Owner);
        await using (var connection = new SqliteConnection("Data Source=" + _ledger.DatabasePath + ";Pooling=False"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER journal_append_only_update; UPDATE journal SET rationale='manipuliert' WHERE seq=2;";
            command.ExecuteNonQuery();
        }
        var status = await _ledger.VerifyChainAsync();
        Assert.False(status.Intact);
        Assert.Equal(2, status.FirstBrokenSeq);
    }

    [Fact]
    public async Task ModelCannotWriteOwnerObjectsAndGetsAHint()
    {
        var error = await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.CreateAsync(
            new CompanyCreateRequest(CompanyKinds.Sparte, "Missum Research", new JsonObject { ["zweck"] = "Forschung" }), Model));
        Assert.Contains("company.ask", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelTasksNeedAReasonAndFactsNeedEvidence()
    {
        var task = await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.CreateAsync(
            new CompanyCreateRequest(CompanyKinds.Aufgabe, "Lose Aufgabe", new JsonObject { ["beschreibung"] = "ohne Bezug" }), Model));
        Assert.Contains("vorhaben", task.Message, StringComparison.Ordinal);
        var fact = await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.CreateAsync(
            new CompanyCreateRequest(CompanyKinds.Erkenntnis, "Benchmark", new JsonObject { ["aussage"] = "Carbon ist führend", ["unterart"] = "fakt" }), Model));
        Assert.Contains("behauptung", fact.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidTransitionsAndUnknownFieldsAreRejectedPrecisely()
    {
        var directive = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "W", new JsonObject { ["text"] = "t" }), CompanyActor.Owner);
        var task = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Aufgabe, "A",
            new JsonObject { ["beschreibung"] = "b", ["weisung"] = directive.Value.Id }), Model);
        var transition = await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.UpdateAsync(new CompanyUpdateRequest(task.Value.Id, Status: "erledigt"), Model));
        Assert.Contains("offen → erledigt", transition.Message, StringComparison.Ordinal);
        var field = await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.UpdateAsync(
            new CompanyUpdateRequest(task.Value.Id, Data: new JsonObject { ["farbe"] = "rot" }), Model));
        Assert.Contains("unbekanntes Feld", field.Message, StringComparison.Ordinal);
        var reference = await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.UpdateAsync(
            new CompanyUpdateRequest(task.Value.Id, Data: new JsonObject { ["vorhaben"] = "VOR-0099" }), Model));
        Assert.Contains("company.find", reference.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdempotencyKeyPreventsDoubleBooking()
    {
        var request = new CompanyCreateRequest(CompanyKinds.Weisung, "Einmal", new JsonObject { ["text"] = "t" }, IdempotencyKey: "proposal-1");
        var first = await _ledger.CreateAsync(request, CompanyActor.Owner);
        var second = await _ledger.CreateAsync(request, CompanyActor.Owner);
        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(first.Value.Id, second.Value.Id);
        Assert.Single(await _ledger.ListAsync(CompanyKinds.Weisung));
    }

    [Fact]
    public async Task ModulesAreValidatedAndOwnerAdjustmentsBindTheModel()
    {
        var view = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Ansicht, "Lage", new JsonObject { ["zweck"] = "Überblick" }), Model);
        var badType = await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Modul, "X",
            new JsonObject { ["ansicht"] = view.Value.Id, ["typ"] = "karussell", ["zweck"] = "z" }), Model));
        Assert.Contains("karussell", badType.Message, StringComparison.Ordinal);
        var badQuery = await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Modul, "X",
            new JsonObject { ["ansicht"] = view.Value.Id, ["typ"] = "liste", ["zweck"] = "z", ["datenquelle"] = new JsonObject { ["quelle"] = "aufgabe", ["sortierung"] = "farbe" } }), Model));
        Assert.Contains("sortierung", badQuery.Message, StringComparison.Ordinal);

        var module = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Modul, "Offene Aufgaben", new JsonObject
        {
            ["ansicht"] = view.Value.Id, ["typ"] = "liste", ["zweck"] = "Was als Nächstes ansteht", ["position"] = 1,
            ["datenquelle"] = new JsonObject { ["quelle"] = "aufgabe", ["filter"] = new JsonArray(new JsonObject { ["feld"] = "status", ["op"] = "ist", ["wert"] = "offen" }), ["sortierung"] = "rang", ["limit"] = 8 },
        }), Model);
        await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.UpdateAsync(
            new CompanyUpdateRequest(module.Value.Id, Data: new JsonObject { ["inhaber_angeheftet"] = true }), Model));
        await _ledger.UpdateAsync(new CompanyUpdateRequest(module.Value.Id, Data: new JsonObject { ["inhaber_angeheftet"] = true, ["position"] = 0 }), CompanyActor.Owner);
        await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.UpdateAsync(
            new CompanyUpdateRequest(module.Value.Id, Data: new JsonObject { ["position"] = 9 }), Model));
        await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.UpdateAsync(
            new CompanyUpdateRequest(module.Value.Id, Archive: true, Rationale: "aufräumen"), Model));
        var dataOnly = await _ledger.UpdateAsync(new CompanyUpdateRequest(module.Value.Id, Data: new JsonObject { ["zweck"] = "Nächste Schritte" }), Model);
        Assert.Equal("Nächste Schritte", dataOnly.Value.Text("zweck"));
    }

    [Fact]
    public async Task DeclarativeQueriesGroupCountAndList()
    {
        var directive = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "W", new JsonObject { ["text"] = "t" }), CompanyActor.Owner);
        for (var index = 1; index <= 5; index++)
        {
            await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Aufgabe, "Aufgabe " + index,
                new JsonObject { ["beschreibung"] = "b", ["weisung"] = directive.Value.Id, ["rang"] = index % 2 == 0 ? 3 : 4 }), Model);
        }
        var grouped = await _ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"aufgabe","gruppe":"rang","mass":"anzahl","sortierung":"gruppe"}"""));
        Assert.Equal(["3", "4"], grouped.Rows.Select(static row => row["gruppe"]!.GetValue<string>()));
        Assert.Equal([2d, 3d], grouped.Rows.Select(static row => row["wert"]!.GetValue<double>()));
        var count = await _ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"aufgabe","filter":[{"feld":"rang","op":"ist","wert":4}],"mass":"anzahl"}"""));
        Assert.Equal(3, count.Value);
        var list = await _ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"aufgabe","sortierung":"-titel","limit":2}"""));
        Assert.Equal(["Aufgabe 5", "Aufgabe 4"], list.Rows.Select(static row => row["titel"]!.GetValue<string>()));
        var journal = await _ledger.QueryAsync(CompanyQuery.Parse("""{"quelle":"journal","filter":[{"feld":"akteur","op":"ist","wert":"model"}],"mass":"anzahl"}"""));
        Assert.Equal(5, journal.Value);
    }

    [Fact]
    public async Task TraceFollowsReferencesUpwards()
    {
        var directive = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Weisung, "Forschung zeigen", new JsonObject { ["text"] = "t" }), CompanyActor.Owner);
        var decision = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Entscheidung, "DBB zuerst", new JsonObject
        {
            ["kontext"] = "k", ["optionen"] = new JsonArray("DBB", "Nichts tun"), ["wahl"] = "DBB", ["begruendung"] = "fertig",
        }, Links: [new CompanyLinkTarget("basiert_auf", directive.Value.Id)]), Model);
        var initiative = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Vorhaben, "Research sichtbar", new JsonObject
        {
            ["ziel"] = "z", ["wert"] = "w", ["erfolgskriterium"] = "Seite verlinkt", ["pruefer"] = "host", ["abbruchkriterium"] = "4 Wochen",
        }, Links: [new CompanyLinkTarget("setzt_um", decision.Value.Id)]), Model);
        var task = await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Aufgabe, "Artikel",
            new JsonObject { ["beschreibung"] = "b", ["vorhaben"] = initiative.Value.Id }), Model);

        var trace = await _ledger.TraceAsync(task.Value.Id);
        Assert.Equal([task.Value.Id, initiative.Value.Id, decision.Value.Id, directive.Value.Id], trace.Select(static step => step.Value.Id));
        Assert.Equal("vorhaben", trace[1].Relation);
    }

    [Fact]
    public async Task SearchFindsObjectsAndEvidenceIsContentAddressed()
    {
        await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Erkenntnis, "Blender-Export",
            new JsonObject { ["aussage"] = "Die Blender-Integration exportiert FBX über ein Bridge-Add-on.", ["unterart"] = "behauptung" }), Model);
        var hits = await _ledger.SearchAsync("blender fbx");
        Assert.Single(hits);
        var first = await _ledger.StoreEvidenceAsync("beleg"u8.ToArray(), "datei", "test.txt");
        var second = await _ledger.StoreEvidenceAsync("beleg"u8.ToArray(), "datei", "test.txt");
        Assert.Equal(first.Hash, second.Hash);
        Assert.True(File.Exists(first.StoredPath));
    }

    [Fact]
    public async Task FoundingRecordIsASingletonOwnedByTheOwner()
    {
        var firm = await _ledger.GetAsync("FIRMA");
        Assert.NotNull(firm);
        Assert.Equal("Missum Labs AI", firm!.Text("autor"));
        await Assert.ThrowsAsync<CompanyValidationException>(() => _ledger.UpdateAsync(
            new CompanyUpdateRequest("FIRMA", Data: new JsonObject { ["autonomiestufe"] = 0 }), Model));
    }
}
