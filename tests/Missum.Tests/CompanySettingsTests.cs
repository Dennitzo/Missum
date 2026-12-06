using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.App.Services.Company;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.Tests;

/// <summary>The settings tab: founding choices are changeable later, booked as owner changes, with the rules of procedure kept in step.</summary>
public sealed class CompanySettingsTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "missum-company-settings", Guid.NewGuid().ToString("N"));
    private string _headquarters = null!;
    private SqliteCompanyLedger _ledger = null!;
    private static CompanyService Service => new(null!, NullLogger<CompanyService>.Instance);

    public async Task InitializeAsync()
    {
        _headquarters = Path.Combine(_root, "hq");
        Directory.CreateDirectory(_headquarters);
        _ledger = await new CompanyDirectory(Path.Combine(_root, "akte")).CreateAsync("Beispiel GmbH", _headquarters);
        await _ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Firma, "Beispiel GmbH",
            CompanyDirectory.FoundingData("Beispiel GmbH", "Werkzeuge bauen")), CompanyActor.Owner);
    }

    public async Task DisposeAsync()
    {
        await _ledger.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<CompanySettings> CurrentAsync() => CompanyService.SettingsOf((await _ledger.GetAsync("FIRMA"))!);

    [Fact]
    public async Task ChangedSettingsAreBookedAndTheRulesFollow()
    {
        var settings = await CurrentAsync();
        Assert.Empty(await Service.UpdateSettingsAsync(_ledger, settings with { }));

        var changed = await Service.UpdateSettingsAsync(_ledger, settings with { Name = "Beispiel Labs", Autonomy = 2, ContentLicense = "CC0 1.0", PublicationsPerWeek = 5 });
        Assert.Contains("Name", changed);
        Assert.Contains("Autonomiestufe", changed);
        Assert.Contains("Geschäftsordnung v1", changed);
        var firm = (await _ledger.GetAsync("FIRMA"))!;
        Assert.Equal("Beispiel Labs", firm.Title);
        Assert.Equal(2, firm.Number("autonomiestufe"));
        Assert.Equal("CC0 1.0", firm.Text("lizenz_inhalte"));
        var journal = await _ledger.JournalAsync(objectId: "FIRMA");
        var entry = journal[^1];
        Assert.Equal(CompanyActorClass.Owner, entry.ActorClass);
        Assert.Contains("Autonomiestufe", entry.Rationale, StringComparison.Ordinal);

        // A change that alters the rules writes v2 and replaces v1; a limit alone keeps the wording.
        await Service.UpdateSettingsAsync(_ledger, (await CurrentAsync()) with { Autonomy = 0 });
        var rules = await _ledger.ListAsync(CompanyKinds.Richtlinie);
        Assert.Equal("ersetzt", rules.Single(rule => rule.Title == "Geschäftsordnung v1").Status);
        var second = rules.Single(rule => rule.Title == "Geschäftsordnung v2");
        Assert.Equal("gueltig", second.Status);
        Assert.Contains("Freigabe des Inhabers", second.Text("text"), StringComparison.Ordinal);
        var onlyLimit = await Service.UpdateSettingsAsync(_ledger, (await CurrentAsync()) with { DeadMansDays = 14 });
        Assert.Equal(["Tage bis zum Pflegebetrieb"], onlyLimit);
        Assert.Equal(2, (await _ledger.ListAsync(CompanyKinds.Richtlinie)).Count);
    }

    [Fact]
    public async Task InvalidSettingsAreRejected()
    {
        var settings = await CurrentAsync();
        await Assert.ThrowsAsync<CompanyValidationException>(() => Service.UpdateSettingsAsync(_ledger, settings with { Purpose = " " }));
        await Assert.ThrowsAsync<CompanyValidationException>(() => Service.UpdateSettingsAsync(_ledger, settings with { Website = Path.Combine(_root, "fehlt") }));
        await Assert.ThrowsAsync<CompanyValidationException>(() => Service.UpdateSettingsAsync(_ledger, settings with { DeadMansDays = 0 }));
    }

    [Fact]
    public async Task ApprovedProjectsBecomeAreasWithTheirRights()
    {
        string Folder(string name) { var path = Path.Combine(_root, "projekte", name); Directory.CreateDirectory(path); return path; }
        var site = Folder("Seite");
        var study = Folder("Studie");
        var meeting = Folder("Runde");
        var repository = Folder("Missum");
        var research = Folder("Recherche");
        var changes = await CompanyProjects.SetBindingsAsync(_ledger,
        [
            new CompanyProjectBinding("codex", site, "Seite", "voll", false),
            new CompanyProjectBinding("science", study, "Studie", "voll", true),
            new CompanyProjectBinding("meetings", meeting, "Runde", "voll", true),
            new CompanyProjectBinding("codex", repository, "Missum", "voll", true),
            new CompanyProjectBinding("chatgpt", research, "Recherche", "voll", true),
        ], repository, CancellationToken.None);
        Assert.Equal(5, changes.Count);
        var bound = await CompanyProjects.BoundAsync(_ledger, CancellationToken.None);
        CompanyObject Of(string title) => bound.Single(item => item.Title == title);
        Assert.Equal("chatgpt", bound[0].Text("modus"));
        Assert.Equal(("voll", false), (Of("Seite").Text("rechte"), Of("Seite").Flag("commit")));
        Assert.Equal(("voll", true), (Of("Studie").Text("rechte"), Of("Studie").Flag("commit")));
        Assert.Equal(("lesen", false), (Of("Runde").Text("rechte"), Of("Runde").Flag("commit")));
        Assert.Equal(("lesen", false), (Of("Missum").Text("rechte"), Of("Missum").Flag("commit")));
        Assert.Equal(("voll", false), (Of("Recherche").Text("rechte"), Of("Recherche").Flag("commit")));
        Assert.All((await _ledger.JournalAsync(objectId: Of("Seite").Id)), entry => Assert.Equal(CompanyActorClass.Owner, entry.ActorClass));

        // The website must be an approved Codex project; withdrawing that project clears it.
        var current = await CurrentAsync();
        await Assert.ThrowsAsync<CompanyValidationException>(() => Service.UpdateSettingsAsync(_ledger, current with { Website = study }));
        await Service.UpdateSettingsAsync(_ledger, (await CurrentAsync()) with { Website = site });
        Assert.Equal(CompanyDirectory.Normalize(site), (await _ledger.GetAsync("FIRMA"))!.Text("webseite"));
        var withdrawn = await Service.SetProjectBindingsAsync(_ledger, [new CompanyProjectBinding("science", study, "Studie", "lesen", true)]);
        Assert.Contains("Webseite zurückgesetzt", withdrawn);
        Assert.Null((await _ledger.GetAsync("FIRMA"))!.Text("webseite"));
        Assert.True((await _ledger.GetAsync(Of("Seite").Id))!.Archived);
        var studyNow = (await _ledger.GetAsync(Of("Studie").Id))!;
        Assert.Equal(("lesen", false), (studyNow.Text("rechte"), studyNow.Flag("commit")));

        // A returning approval restores the same area instead of creating a second one.
        await Service.SetProjectBindingsAsync(_ledger, [new CompanyProjectBinding("codex", site, "Seite", "voll", true)]);
        var back = (await _ledger.GetAsync(Of("Seite").Id))!;
        Assert.False(back.Archived);
        Assert.True(back.Flag("commit"));
        await Assert.ThrowsAsync<CompanyValidationException>(() => Service.SetProjectBindingsAsync(_ledger, [new CompanyProjectBinding("codex", Path.Combine(_root, "fehlt"), "Fehlt", "voll", false)]));
    }

    [Fact]
    public async Task NewProjectsAreCreatedInTheCompanyRepositoryPerModeWithoutCommits()
    {
        var created = await CompanyProjects.CreateAsync(_ledger, "codex", "Neues Werkzeug", "Ein Werkzeug", CompanyActor.Owner, "Test", CancellationToken.None);
        Assert.True(Directory.Exists(created.Text("pfad")));
        Assert.Equal(CompanyDirectory.Normalize(Path.Combine(_headquarters, "Codex", "Neues Werkzeug")), created.Text("pfad"));
        var research = await CompanyProjects.CreateAsync(_ledger, "science", "Studie: A/B", null, CompanyActor.Owner, "Test", CancellationToken.None);
        Assert.Equal(CompanyDirectory.Normalize(Path.Combine(_headquarters, "Claude Science", "Studie A B")), research.Text("pfad"));
        Assert.Equal(("voll", false, "codex"), (created.Text("rechte"), created.Flag("commit"), created.Text("modus")));
        await Assert.ThrowsAsync<CompanyValidationException>(() => CompanyProjects.CreateAsync(_ledger, "meetings", "Runde", null, CompanyActor.Owner, "Test", CancellationToken.None));
        await File.WriteAllTextAsync(Path.Combine(created.Text("pfad")!, "a.txt"), "x");
        await Assert.ThrowsAsync<CompanyValidationException>(() => CompanyProjects.CreateAsync(_ledger, "codex", "Neues Werkzeug", null, CompanyActor.Owner, "Test", CancellationToken.None));
    }
}
