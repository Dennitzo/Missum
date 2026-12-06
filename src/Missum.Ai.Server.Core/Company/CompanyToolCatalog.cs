using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Core.Company;

/// <summary>
/// Schemas of the company tools. Every schema is flat and small on purpose: the local model only declares
/// intent; IDs, actor, time and evidence are set by Missum, and detailed validation of the company record
/// returns precise German errors the model can repair.
/// </summary>
public static class CompanyToolCatalog
{
    public static bool Enabled(IReadOnlyCollection<string>? capabilities) =>
        capabilities?.Contains(CompanyToolNames.Capability, StringComparer.OrdinalIgnoreCase) == true;

    public static bool SiteEnabled(IReadOnlyCollection<string>? capabilities) =>
        capabilities?.Contains(CompanyToolNames.SiteCapability, StringComparer.OrdinalIgnoreCase) == true;

    private const string IdProperty = """{"type":"string","minLength":1,"maxLength":40}""";
    private const string TextProperty = """{"type":"string","minLength":1,"maxLength":4000}""";
    private const string ShortProperty = """{"type":"string","minLength":1,"maxLength":400}""";
    private const string ListProperty = """{"type":"array","maxItems":20,"items":{"type":"string","minLength":1,"maxLength":600}}""";

    public static IEnumerable<AgentToolSpec> CreateTools()
    {
        yield return Spec(CompanyToolNames.Find,
            "Firmenakte durchsuchen: Entscheidungen, Vorhaben, Aufgaben, Erkenntnisse, Inhalte, Sparten, Bereiche, Module usw. "
            + "Ohne text kommen die zuletzt geänderten Objekte. Nutze das, bevor du Neues anlegst oder auf eine ID verweist.",
            Schema(("art", """{"type":"string","maxLength":40,"description":"Objektart, z. B. aufgabe, vorhaben, entscheidung, erkenntnis, inhalt, sparte, bereich, modul"}"""),
                ("text", """{"type":"string","maxLength":400}"""), ("status", """{"type":"string","maxLength":40}"""),
                ("limit", """{"type":"integer","minimum":1,"maximum":20}""")));
        yield return Spec(CompanyToolNames.Show,
            "Ein Objekt der Firmenakte mit Feldern, Beziehungen und Verlauf zeigen. herkunft=true liefert die Herkunftskette "
            + "(z. B. Inhalt → Aufgabe → Vorhaben → Entscheidung → Weisung).",
            Schema([("id", IdProperty), ("herkunft", """{"type":"boolean"}""")], "id"));
        yield return Spec(CompanyToolNames.Decide,
            "Eine Entscheidung festhalten: Kontext, mindestens zwei Optionen (sonst „Nichts tun“ als zweite), Wahl, Begründung und "
            + "eine prüfbare Prognose mit Wahrscheinlichkeit. bezug nennt die Weisung, das Vorhaben, die Erkenntnis oder den Befund, auf dem sie beruht. "
            + "Befunde verwaltest du selbst: mit bezug=<INT-ID> und befund_status behoben (Ursache beseitigt) oder akzeptiert (bewusst hingenommen) schließt die Entscheidung den Befund.",
            Schema([("titel", ShortProperty), ("kontext", TextProperty), ("optionen", ListProperty), ("wahl", ShortProperty), ("begruendung", TextProperty),
                ("prognose_p", """{"type":"number","minimum":0,"maximum":1}"""), ("prognose_kriterium", ShortProperty),
                ("wiedervorlage", """{"type":"string","maxLength":40,"description":"JJJJ-MM-TT"}"""), ("bezug", IdProperty), ("ersetzt", IdProperty),
                ("befund_status", """{"type":"string","enum":["behoben","akzeptiert"]}""")],
                "titel", "kontext", "optionen", "wahl", "begruendung"));
        yield return Spec(CompanyToolNames.Initiative,
            "Ein Vorhaben anlegen oder ändern. Neue Vorhaben brauchen ziel, wert, ein vorab festgelegtes prüfbares erfolgskriterium, "
            + "pruefer (host oder inhaber) und ein abbruchkriterium. Selbst initiierte Vorhaben sind begrenzt; große gehen in die Einspruchsfrist.",
            Schema([("aktion", """{"type":"string","enum":["anlegen","aendern","pausieren","fortsetzen","erreicht","abbrechen"]}"""), ("id", IdProperty), ("titel", ShortProperty),
                ("ziel", TextProperty), ("wert", TextProperty), ("erfolgskriterium", TextProperty), ("pruefer", """{"type":"string","enum":["host","inhaber"]}"""),
                ("abbruchkriterium", TextProperty), ("budget_stunden", """{"type":"number","minimum":0,"maximum":10000}"""), ("bereich", IdProperty), ("sparte", IdProperty),
                ("bezug", IdProperty), ("begruendung", TextProperty)], "aktion"));
        yield return Spec(CompanyToolNames.Task,
            "Aufgabe anlegen, starten, ändern, abschließen, blockieren oder abbrechen. Jede neue Aufgabe verweist auf ein vorhaben, "
            + "eine weisung oder eine entscheidung und nennt mit bereich das freigegebene Projekt (BER-ID aus company.projects), in dem sie läuft. "
            + "Missum führt alle Aufgaben eines Projekts nacheinander in dessen einer Firmensitzung „Firma · Projekt“ aus; fortsetzung_von (AUF-ID) "
            + "verknüpft eine Aufgabe inhaltlich mit einer früheren im selben Projekt. ChatGPT-Projekte sind für Recherche, Codex und Claude Science für Arbeit an Dateien; Meetings sind nur lesbar. "
            + "rang: 1 Weisung, 2 Reparatur, 3 Pflege, 4 Ersatz von fiktivem Altbestand, 5 Ausbau, 6 Erfindung, 7 Vertrieb/Shop. "
            + "Beim Abschluss ergebnis, offene_punkte und selbsteinschaetzung angeben; Missum prüft den Erfolg selbst anhand der Belege.",
            Schema([("aktion", """{"type":"string","enum":["anlegen","starten","aendern","erledigt","blockiert","abbrechen"]}"""), ("id", IdProperty), ("titel", ShortProperty),
                ("beschreibung", TextProperty), ("vorhaben", IdProperty), ("weisung", IdProperty), ("entscheidung", IdProperty), ("rolle", ShortProperty),
                ("bereich", IdProperty), ("fortsetzung_von", IdProperty), ("rang", """{"type":"integer","minimum":1,"maximum":7}"""), ("akzeptanz", ListProperty),
                ("ergebnis", TextProperty), ("offene_punkte", TextProperty), ("selbsteinschaetzung", TextProperty), ("begruendung", TextProperty)], "aktion"));
        yield return Spec(CompanyToolNames.Learn,
            "Eine Erkenntnis melden. unterart fakt nur mit belege (BEL-/QUE-/SCH-IDs, Werkzeugbelege ev-… dieser Sitzung oder Dateipfade im Projekt); ohne Beleg ist es eine behauptung. "
            + "Auch verworfene Ansätze, Verfahren, Lektionen und Erfindungen (unterart erfindung) gehören hierher. Bei Dubletten gleich_wie oder ersetzt angeben.",
            Schema([("aussage", TextProperty), ("unterart", """{"type":"string","enum":["behauptung","annahme","fakt","verfahren","verworfener_ansatz","erfindung","lektion"]}"""),
                ("titel", ShortProperty), ("konfidenz", """{"type":"number","minimum":0,"maximum":1}"""), ("belege", ListProperty), ("gleich_wie", IdProperty), ("ersetzt", IdProperty),
                ("erfindung_status", """{"type":"string","enum":["gemeldet","stand_der_technik_geprueft","vorgestellt","verworfen"]}"""), ("bezug", IdProperty)],
                "aussage", "unterart"));
        yield return Spec(CompanyToolNames.Ask,
            "Den Inhaber fragen oder ihm etwas vorschlagen. Vorschläge für Sparte, Rolle, Ziel, Richtlinie, ein neues Projekt, Autonomie "
            + "oder Budget gehen nur so. Sparten, Rollen und Ziele gelten nach 48 Stunden ohne Einspruch; anderes braucht seine Zustimmung.",
            Schema([("art", """{"type":"string","enum":["frage","vorschlag","zustimmung"]}"""), ("titel", ShortProperty), ("gegenstand", TextProperty), ("optionen", ListProperty),
                ("empfehlung", TextProperty), ("vorschlag_art", """{"type":"string","enum":["sparte","rolle","ziel","richtlinie","projekt","vorhaben","autonomie"]}"""),
                ("vorschlag_titel", ShortProperty), ("vorschlag_daten", """{"type":"string","maxLength":6000,"description":"JSON-Objekt mit den Feldern des vorgeschlagenen Objekts (z. B. Sparte: zweck, symbol, auf_webseite); den Namen gibt vorschlag_titel an"}""")],
                "art", "gegenstand"));
        yield return Spec(CompanyToolNames.PublishRequest,
            "Einen Inhalt der Webseite zur Veröffentlichung einreichen. art ist der Ordner unter content/ nach dem Inhaltsmodell der Webseite. "
            + "aussagen listet jede Tatsachenbehauptung des Inhalts mit ihren Belegen in eckigen Klammern, z. B. „Der Bericht enthält drei Messreihen [BEL-0012]“; statt einer BEL-ID geht auch ein Werkzeugbeleg ev-… dieser Sitzung oder ein Dateipfad im Projekt. "
            + "Die Gegenprüfung liest nur den Belegauszug: jede Einzelheit der Aussage muss darin wörtlich stehen. "
            + "Missum prüft Webseite, Belege und Hash und veröffentlicht lokal nach der Gegenprüfung. Einen veröffentlichten Inhalt öffnest du mit inhalt=<ID> und "
            + "ueberarbeiten=true; er ist dann bis zur erneuten Freigabe offline.",
            Schema([("titel", ShortProperty), ("art", """{"type":"string","maxLength":40}"""),
                ("slug", ShortProperty), ("realitaet", """{"type":"string","enum":["real","konzept"]}"""), ("aussagen", ListProperty), ("sparte", IdProperty), ("inhalt", IdProperty),
                ("ueberarbeiten", """{"type":"boolean"}"""), ("ersatz_fuer", ShortProperty), ("fundstelle", ShortProperty), ("begruendung", TextProperty)]));
        yield return Spec(CompanyToolNames.Layout,
            "Cockpit des Modus pflegen: Ansichten (Tabs), Module und Kennzahlen anlegen, ändern, verschieben oder archivieren. "
            + "Projekte (Bereiche) gibt nur der Inhaber frei; neue Projekte gehen über company.projects. "
            + "Bausteintypen: kennzahl, kennzahlreihe, liste, tabelle, karten, fortschritt, status, zeitleiste, diagramm, herkunft, text, aktionen. "
            + "datenquelle/abfrage ist eine JSON-Abfrage, z. B. {\"quelle\":\"aufgabe\",\"filter\":[{\"feld\":\"status\",\"op\":\"ist\",\"wert\":\"offen\"}],\"sortierung\":\"rang\",\"limit\":8}. "
            + "Vom Inhaber angeheftete oder ausgeblendete Elemente behalten Ort und Titel.",
            Schema([("aktion", """{"type":"string","enum":["anlegen","aendern","verschieben","archivieren"]}"""), ("ziel", """{"type":"string","enum":["ansicht","modul","kennzahl"]}"""),
                ("id", IdProperty), ("titel", ShortProperty), ("zweck", TextProperty), ("typ", """{"type":"string","maxLength":40}"""), ("ansicht", IdProperty),
                ("datenquelle", """{"type":"string","maxLength":4000}"""), ("darstellung", """{"type":"string","maxLength":2000}"""),
                ("spalten", """{"type":"integer","minimum":1,"maximum":12}"""), ("position", """{"type":"integer","minimum":0,"maximum":10000}"""),
                ("inhalt", TextProperty), ("objekt", IdProperty), ("kennzahl", IdProperty), ("gruppe", ShortProperty), ("symbol", """{"type":"string","maxLength":40}"""),
                ("abfrage", """{"type":"string","maxLength":4000}"""), ("einheit", """{"type":"string","maxLength":40}"""), ("zielwert", """{"type":"number"}"""),
                ("richtung", """{"type":"string","enum":["hoch","niedrig"]}"""), ("begruendung", TextProperty)], "aktion", "ziel"));
        yield return Spec(CompanyToolNames.Projects,
            "Die vom Inhaber freigegebenen Projekte der Firma (aktion liste) mit Modus, Rechten, Commit-Erlaubnis, offenen Aufgaben und Firmensitzungen, "
            + "oder ein neues Projekt (aktion anlegen, modus chatgpt, codex oder science). Ob es sofort entsteht oder als Vorschlag an den Inhaber geht, "
            + "bestimmt die Autonomiestufe. Sitzungen des Inhabers sind nicht einsehbar; mehr erfährst du aus den Projektdateien.",
            Schema([("aktion", """{"type":"string","enum":["liste","anlegen"]}"""), ("modus", """{"type":"string","enum":["chatgpt","codex","science"]}"""),
                ("name", ShortProperty), ("zweck", TextProperty), ("begruendung", TextProperty)], "aktion"));
    }

    public static IEnumerable<AgentToolSpec> CreateSiteTools()
    {
        yield return Spec(CompanyToolNames.SiteBuild,
            "Webseite aus content/ neu erzeugen (deterministischer Generator der Firma). Danach immer site.check aufrufen. Generierte HTML-Dateien nie von Hand bearbeiten.",
            Schema());
        yield return Spec(CompanyToolNames.SiteCheck,
            "Webseite prüfen: Links, Pflichtfelder, Übersetzungen, Inhalte ↔ Seiten und das Inventar von fiktivem Altbestand. Liefert jeden Fehler mit Datei und Stelle.",
            Schema());
    }

    public static void Validate(string name, JsonElement value)
    {
        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString()!.Length > 20_000)
                throw new ArgumentException($"{name}: {property.Name} ist zu lang.");
        }
        if (name is CompanyToolNames.Layout)
        {
            foreach (var json in new[] { "datenquelle", "darstellung", "abfrage" })
            {
                if (!value.TryGetProperty(json, out var text) || text.ValueKind != JsonValueKind.String) continue;
                try
                {
                    using var document = JsonDocument.Parse(text.GetString()!);
                    if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{name}: {json} muss ein JSON-Objekt sein.");
                }
                catch (JsonException exception)
                {
                    throw new ArgumentException($"{name}: {json} ist kein gültiges JSON ({exception.Message}).", exception);
                }
            }
        }
    }

    private static AgentToolSpec Spec(string name, string description, JsonElement schema)
    {
        var required = schema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        var allowed = schema.GetProperty("properties").EnumerateObject().Select(static item => item.Name).ToHashSet(StringComparer.Ordinal);
        return new AgentToolSpec(name, description, CompanyToolNames.RiskOf(name), false, schema, required, allowed);
    }

    private static JsonElement Schema(params (string Name, string Schema)[] properties) => Schema(properties, []);

    private static JsonElement Schema((string Name, string Schema)[] properties, params string[] required)
    {
        var body = string.Join(",", properties.Select(static property => JsonSerializer.Serialize(property.Name) + ":" + property.Schema));
        var json = "{\"type\":\"object\",\"properties\":{" + body + "},\"required\":" + JsonSerializer.Serialize(required) + ",\"additionalProperties\":false}";
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
