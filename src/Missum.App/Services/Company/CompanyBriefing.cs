using System.Globalization;
using System.Text;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.App.Services.Company;

/// <summary>
/// The deterministic situation report („Lagebild“) every planning run of the management starts with. It is
/// built from the company record only, bounded in size, and lists IDs so the model never needs to invent them.
/// </summary>
public static class CompanyBriefing
{
    public const int MaximumCharacters = 14_000;

    public static async Task<string> BuildAsync(SqliteCompanyLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var text = new StringBuilder();
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        var operation = await ledger.ReadMetaAsync("betrieb", cancellationToken).ConfigureAwait(false) ?? "angehalten";
        text.Append("# Lagebild ").Append(firm?.Title ?? ledger.CompanyId).Append(" · ").Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append('\n');
        if (firm is not null)
        {
            Line(text, "Zweck", firm.Text("zweck"));
            Line(text, "Mission", firm.Text("mission"));
            Line(text, "Rechtsstatus", firm.Text("rechtsstatus"));
            Line(text, "Autor", firm.Text("autor"));
            Line(text, "Lizenz Inhalte", firm.Text("lizenz_inhalte"));
            Line(text, "Lizenz Code", firm.Text("lizenz_code"));
            Line(text, "Autonomiestufe", firm.Number("autonomiestufe")?.ToString(CultureInfo.InvariantCulture));
            Line(text, "Webseite", firm.Text("webseite"));
            if (CompanyDirectory.ReadDescriptor(ledger.DirectoryPath)?.Headquarters is { } home)
                Line(text, "Neue Projekte entstehen in", home + "\\<ChatGPT|Codex|Claude Science>\\<Projektname>");
        }
        Line(text, "Betrieb", operation);

        await SectionAsync(text, ledger, "Weisungen des Inhabers (bindend, zuerst)", CompanyKinds.Weisung, item => item.Status is "offen" or "in_arbeit", 10,
            item => $"{item.Id} [{item.Status}] {item.Text("text")}", cancellationToken).ConfigureAwait(false);
        await SectionAsync(text, ledger, "Offene Befunde (Reparatur)", CompanyKinds.Befund, static item => item.Status == "offen", 10,
            static item => $"{item.Id} {item.Text("regel")}: {Short(item.Text("beschreibung"), 220)}", cancellationToken).ConfigureAwait(false);
        await SectionAsync(text, ledger, "Anfragen an den Inhaber", CompanyKinds.Anfrage, static item => item.Status != "zurueckgezogen", 10,
            static item => $"{item.Id} [{item.Status}] {item.Title}{(item.Text("antwort") is { } answer ? " · Antwort: " + Short(answer, 200) : string.Empty)}", cancellationToken, newestFirst: true).ConfigureAwait(false);
        await SectionAsync(text, ledger, "Sparten", CompanyKinds.Sparte, static item => item.Status == "aktiv", 20,
            static item => $"{item.Id} {item.Title}: {Short(item.Text("zweck"), 160)}", cancellationToken).ConfigureAwait(false);
        var openTasks = (await ledger.ListAsync(CompanyKinds.Aufgabe, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(static item => item.Status is "offen" or "laeuft" or "blockiert").ToList();
        var projects = await CompanyProjects.BoundAsync(ledger, cancellationToken).ConfigureAwait(false);
        text.Append("\n## Freigegebene Projekte (Bereiche)\n");
        foreach (var item in projects)
        {
            var mode = item.Text("modus") ?? "codex";
            text.Append("- ").Append(item.Id).Append(' ').Append(item.Title).Append(" · ").Append(CompanyProjects.ModeTitle(mode))
                .Append(" · Rechte ").Append(item.Text("rechte")).Append(" · Commits ").Append(item.Flag("commit") ? "erlaubt" : "aus")
                .Append(" · offene Aufgaben ").Append(openTasks.Count(task => task.Text("bereich") == item.Id).ToString(CultureInfo.InvariantCulture))
                .Append(" · ").Append(item.Text("pfad")).Append('\n');
        }
        if (projects.Count == 0) text.Append("- keine; der Inhaber gibt Projekte in den Einstellungen frei. Ohne Projekt laufen keine Aufgaben.\n");
        text.Append("- Sitzungen des Inhabers sind nicht einsehbar; Wissen über ein Projekt steht in seinen Dateien. Meetings-Projekte sind nur lesbar.\n");
        await SectionAsync(text, ledger, "Ziele", CompanyKinds.Ziel, static item => item.Status == "offen", 10,
            static item => $"{item.Id} {item.Title}: {Short(item.Text("beschreibung"), 160)}", cancellationToken).ConfigureAwait(false);
        await SectionAsync(text, ledger, "Vorhaben", CompanyKinds.Vorhaben, static item => item.Status is "aktiv" or "einspruchsfrist" or "pausiert", 15,
            static item => $"{item.Id} [{item.Status}{(item.Flag("eigeninitiiert") ? ", eigen" : string.Empty)}] {item.Title} · Kriterium: {Short(item.Text("erfolgskriterium"), 140)}", cancellationToken).ConfigureAwait(false);

        var tasks = (await ledger.ListAsync(CompanyKinds.Aufgabe, cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(static item => item.Status is "offen" or "laeuft" or "blockiert")
            .OrderBy(static item => item.Number("rang") ?? 5).ThenBy(static item => item.CreatedSeq).ToList();
        text.Append("\n## Offene Aufgaben (").Append(tasks.Count.ToString(CultureInfo.InvariantCulture)).Append(")\n");
        foreach (var item in tasks.Take(20))
            text.Append("- ").Append(item.Id).Append(" [").Append(item.Status).Append(", Rang ").Append((item.Number("rang") ?? 5).ToString(CultureInfo.InvariantCulture))
                .Append("] ").Append(item.Title).Append(item.Text("bereich") is { } area ? " · " + area : string.Empty).Append('\n');
        if (tasks.Count == 0) text.Append("- keine\n");

        await SectionAsync(text, ledger, "Letzte Entscheidungen", CompanyKinds.Entscheidung, static _ => true, 6,
            static item => $"{item.Id} {item.Title} → {Short(item.Text("wahl"), 120)}", cancellationToken, newestFirst: true).ConfigureAwait(false);

        var contents = await ledger.ListAsync(CompanyKinds.Inhalt, cancellationToken: cancellationToken).ConfigureAwait(false);
        var real = contents.Count(static item => item.Text("realitaet") is "real" or "konzept" && item.Status == "veroeffentlicht");
        text.Append("\n## Webseite\n");
        if (firm?.Text("webseite") is null) text.Append("- Die Firma hat keine Webseite.\n");
        else
        {
            text.Append("- In der Akte als veröffentlicht geführt: ").Append(real.ToString(CultureInfo.InvariantCulture)).Append(" Inhalt(e)\n");
            // Figures of the deterministic site check, not of the record: the record only knows what was booked.
            if (await ledger.ReadMetaAsync("_webseitenpruefung", cancellationToken).ConfigureAwait(false) is { } raw
                && System.Text.Json.Nodes.JsonNode.Parse(raw) is System.Text.Json.Nodes.JsonObject check)
            {
                text.Append("- Letzte Webseitenprüfung (").Append(check["zeit"]?.ToString()).Append("): ")
                    .Append(check["erfolgreich"]?.ToString() == "true" ? "sauber" : check["fehler"] + " Fehler");
                if (check["inhalte"] is System.Text.Json.Nodes.JsonObject items)
                    text.Append(" · Inhalte: ").Append(items["veroeffentlicht"]).Append(" veröffentlicht, ").Append(items["entwurf"]).Append(" Entwürfe");
                if (check["fiktion"] is System.Text.Json.Nodes.JsonObject fiction)
                    text.Append(" · fiktiver Altbestand: ").Append(fiction["offen"]).Append(" von ").Append(fiction["gesamt"]).Append(" noch zu ersetzen");
                text.Append('\n');
            }
            else text.Append("- Noch keine Webseitenprüfung; site.check in einer Aufgabe im Webseiten-Projekt liefert Bestand und fiktiven Altbestand.\n");
            if (contents.Count == 0)
                text.Append("- Die Akte führt noch keine Inhalte der Webseite. Eine Inventur des Bestands (Inhalte als Objekte, fiktiver Altbestand mit realitaet fiktion_altbestand) ist eine sinnvolle erste Aufgabe.\n");
        }
        var queue = await CompanySitePipeline.QueueAsync(ledger, cancellationToken).ConfigureAwait(false);
        if (queue.Count > 0) text.Append("- In Prüfung zur Veröffentlichung: ").Append(string.Join(", ", queue)).Append('\n');

        var views = await ledger.ListAsync(CompanyKinds.Ansicht, cancellationToken: cancellationToken).ConfigureAwait(false);
        var modules = await ledger.ListAsync(CompanyKinds.Modul, cancellationToken: cancellationToken).ConfigureAwait(false);
        text.Append("\n## Cockpit\n");
        if (views.Count == 0) text.Append("- Noch keine Ansichten. Richte mit company.layout ein kleines Cockpit ein.\n");
        var today = DateOnly.FromDateTime(DateTime.Now);
        foreach (var view in views)
        {
            var own = modules.Where(module => module.Text("ansicht") == view.Id).ToList();
            text.Append("- ").Append(view.Id).Append(' ').Append(view.Title).Append(": ")
                .Append(string.Join(", ", own.Select(module => module.Id + " " + module.Title + ModuleNote(module, today))))
                .Append('\n');
        }
        var stale = modules.Where(module => CompanyModules.EmptyDays(module, today) >= CompanyModules.StaleDays && !module.Flag("inhaber_angeheftet")).ToList();
        if (stale.Count > 0)
            text.Append("- Seit mindestens ").Append(CompanyModules.StaleDays.ToString(CultureInfo.InvariantCulture))
                .Append(" Tagen leer (anpassen oder archivieren): ").Append(string.Join(", ", stale.Select(static module => module.Id))).Append('\n');
        var result = text.ToString();
        return result.Length <= MaximumCharacters ? result : result[..MaximumCharacters] + "\n[Lagebild gekürzt; Details mit company.find und company.show]";
    }

    private static async Task SectionAsync(StringBuilder text, SqliteCompanyLedger ledger, string title, string kind, Func<CompanyObject, bool> filter, int limit,
        Func<CompanyObject, string> format, CancellationToken cancellationToken, bool newestFirst = false)
    {
        var items = (await ledger.ListAsync(kind, cancellationToken: cancellationToken).ConfigureAwait(false)).Where(filter).ToList();
        if (newestFirst) items.Reverse();
        text.Append("\n## ").Append(title).Append('\n');
        if (items.Count == 0) { text.Append("- keine\n"); return; }
        foreach (var item in items.Take(limit)) text.Append("- ").Append(format(item)).Append('\n');
        if (items.Count > limit) text.Append("- … ").Append((items.Count - limit).ToString(CultureInfo.InvariantCulture)).Append(" weitere\n");
    }

    private static string ModuleNote(CompanyObject module, DateOnly today) =>
        module.Flag("inhaber_ausgeblendet") ? " (vom Inhaber ausgeblendet)"
        : module.Flag("inhaber_angeheftet") ? " (angeheftet)"
        : CompanyModules.EmptyDays(module, today) is { } days ? $" (leer seit {days.ToString(CultureInfo.InvariantCulture)} Tagen)"
        : string.Empty;

    private static void Line(StringBuilder text, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) text.Append("- ").Append(label).Append(": ").Append(value).Append('\n');
    }

    private static string Short(string? text, int maximum) => text is null ? string.Empty : CompanyToolExecutor.Shorten(text, maximum);
}
