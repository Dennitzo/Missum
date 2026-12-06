namespace Missum.Core.Company;

public enum CompanyFieldType { Text, LongText, Number, WholeNumber, Boolean, Date, TextList, Json, Reference, ReferenceList }

public sealed record CompanyFieldSpec(
    string Name,
    CompanyFieldType Type,
    string Description,
    bool Required = false,
    int MaxLength = 400,
    IReadOnlyList<string>? Allowed = null,
    CompanyWriters Writers = CompanyWriters.All,
    double? Minimum = null,
    double? Maximum = null);

public sealed record CompanyKindSpec(
    string Kind,
    string Prefix,
    string Title,
    string Description,
    CompanyWriters CreateWriters,
    CompanyWriters UpdateWriters,
    string InitialStatus,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Transitions,
    IReadOnlyList<CompanyFieldSpec> Fields,
    bool Singleton = false,
    bool PublicOnWebsite = false)
{
    public IEnumerable<string> Statuses => Transitions.Keys;

    public CompanyFieldSpec? Field(string name) => Fields.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.Ordinal));
}

/// <summary>
/// The fixed catalogue of object kinds of the company record. Kinds, fields and status transitions are data
/// in this registry; the ledger stores every object generically and validates it here. Firm-specific
/// content (divisions, modules, metrics) is never code – it is created as objects of these kinds.
/// </summary>
public static class CompanyKinds
{
    public const string Firma = "firma";
    public const string Richtlinie = "richtlinie";
    public const string Sparte = "sparte";
    public const string Rolle = "rolle";
    public const string Ziel = "ziel";
    public const string Weisung = "weisung";
    public const string Bereich = "bereich";
    public const string Entscheidung = "entscheidung";
    public const string Vorhaben = "vorhaben";
    public const string Aufgabe = "aufgabe";
    public const string Erkenntnis = "erkenntnis";
    public const string Aussage = "aussage";
    public const string Quelle = "quelle";
    public const string Beleg = "beleg";
    public const string Anfrage = "anfrage";
    public const string Inhalt = "inhalt";
    public const string Produkt = "produkt";
    public const string Experiment = "experiment";
    public const string Publikation = "publikation";
    public const string Befund = "befund";
    public const string Ansicht = "ansicht";
    public const string Modul = "modul";
    public const string Kennzahl = "kennzahl";
    public const string Lauf = "lauf";
    public const string Schritt = "schritt";
    public const string Ruecknahme = "ruecknahme";
    public const string Bericht = "bericht";
    public const string Risiko = "risiko";

    /// <summary>Missum modes whose projects the company may use. Meetings are read-only (the company reads the files).</summary>
    public static IReadOnlyList<string> ProjectModes { get; } = ["chatgpt", "codex", "science", "meetings"];

    public static IReadOnlyList<string> Relations { get; } =
    [
        "basiert_auf", "setzt_um", "gehoert_zu", "ersetzt", "gleich_wie", "beleg_fuer", "erzeugt",
        "prueft", "verwendet_in", "ausgeloest_durch", "betrifft", "widerlegt", "beantwortet",
    ];

    public static IReadOnlyList<string> RealityStates { get; } = ["real", "konzept", "fiktion_altbestand"];

    private static readonly CompanyKindSpec[] All = Build();
    private static readonly Dictionary<string, CompanyKindSpec> ByKind = All.ToDictionary(static spec => spec.Kind, StringComparer.Ordinal);
    private static readonly Dictionary<string, CompanyKindSpec> ByPrefix = All.ToDictionary(static spec => spec.Prefix, StringComparer.Ordinal);

    public static IReadOnlyList<CompanyKindSpec> Specs => All;

    public static CompanyKindSpec? Find(string? kind) =>
        kind is not null && ByKind.TryGetValue(kind.Trim().ToLowerInvariant(), out var spec) ? spec : null;

    public static CompanyKindSpec Require(string? kind) => Find(kind)
        ?? throw new CompanyValidationException($"Unbekannte Objektart „{kind}“. Erlaubt: {string.Join(", ", All.Select(static item => item.Kind))}.");

    public static CompanyKindSpec? FromId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var dash = id.IndexOf('-', StringComparison.Ordinal);
        var prefix = dash > 0 ? id[..dash] : id;
        return ByPrefix.TryGetValue(prefix, out var spec) ? spec : null;
    }

    private static Dictionary<string, IReadOnlyList<string>> States(params (string Status, string[] Next)[] items) =>
        items.ToDictionary(static item => item.Status, static item => (IReadOnlyList<string>)item.Next, StringComparer.Ordinal);

    private static CompanyFieldSpec T(string name, string description, bool required = false, int max = 400, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.Text, description, required, max, Writers: writers);
    private static CompanyFieldSpec L(string name, string description, bool required = false, int max = 6000, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.LongText, description, required, max, Writers: writers);
    private static CompanyFieldSpec E(string name, string description, string[] allowed, bool required = false, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.Text, description, required, 64, allowed, writers);
    private static CompanyFieldSpec N(string name, string description, double? min = null, double? max = null, bool required = false, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.Number, description, required, Writers: writers, Minimum: min, Maximum: max);
    private static CompanyFieldSpec I(string name, string description, double? min = null, double? max = null, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.WholeNumber, description, Writers: writers, Minimum: min, Maximum: max);
    private static CompanyFieldSpec B(string name, string description, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.Boolean, description, Writers: writers);
    private static CompanyFieldSpec D(string name, string description, bool required = false, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.Date, description, required, 40, Writers: writers);
    private static CompanyFieldSpec TL(string name, string description, bool required = false, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.TextList, description, required, 600, Writers: writers);
    private static CompanyFieldSpec R(string name, string description, bool required = false, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.Reference, description, required, 40, Writers: writers);
    private static CompanyFieldSpec RL(string name, string description, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.ReferenceList, description, false, 40, Writers: writers);
    private static CompanyFieldSpec J(string name, string description, bool required = false, CompanyWriters writers = CompanyWriters.All) =>
        new(name, CompanyFieldType.Json, description, required, 8000, Writers: writers);

    private static CompanyKindSpec[] Build()
    {
        const CompanyWriters O = CompanyWriters.Owner;
        const CompanyWriters H = CompanyWriters.Host;
        const CompanyWriters OH = CompanyWriters.OwnerHost;
        const CompanyWriters MH = CompanyWriters.ModelHost;
        const CompanyWriters A = CompanyWriters.All;

        return
        [
            new(Firma, "FIRMA", "Firma", "Stammdaten der Firma.", OH, OH, "aktiv", States(("aktiv", [])),
            [
                L("zweck", "Unternehmensgegenstand", required: true, max: 1200), L("mission", "Mission", max: 1200), L("vision", "Vision", max: 1200),
                T("rechtsstatus", "Tatsächlicher Rechtsstatus, z. B. lokales Projekt ohne Rechtsträger", required: true),
                T("webseite", "Ordner der Webseite (ein freigegebenes Codex-Projekt)", max: 400), T("autor", "Autorname aller Inhalte"),
                T("lizenz_inhalte", "Lizenz der Inhalte"), T("lizenz_code", "Lizenz des Codes"),
                I("autonomiestufe", "0 beratend, 1 intern autonom, 2 Redaktion nach Richtlinie", 0, 2),
                I("totmann_tage", "Tage ohne Reaktion des Inhabers bis zum Pflegebetrieb", 1, 365),
                I("max_eigene_vorhaben", "Höchstzahl offener selbst initiierter Vorhaben", 0, 20),
                I("max_module_je_ansicht", "Höchstzahl Module je Ansicht", 1, 40),
                I("veroeffentlichungen_je_woche", "Wochengrenze für Veröffentlichungen", 0, 500),
            ], Singleton: true),
            new(Richtlinie, "RIL", "Richtlinie", "Geschäftsordnung und weitere Richtlinien des Inhabers.", OH, OH, "gueltig",
                States(("entwurf", ["gueltig"]), ("gueltig", ["ersetzt"]), ("ersetzt", [])),
            [L("text", "Wortlaut", required: true, max: 20000), T("version", "Version")]),
            new(Sparte, "SPA", "Sparte", "Geschäftsbereich oder Produktsparte der Firma.", OH, OH, "aktiv",
                States(("aktiv", ["aufgeloest"]), ("aufgeloest", [])),
            [L("zweck", "Wofür die Sparte steht", required: true, max: 1200), T("symbol", "Symbol aus dem Katalog"), B("auf_webseite", "Auf der Webseite zeigen")], PublicOnWebsite: true),
            new(Rolle, "ROL", "Rolle", "Mandat einer Rolle der KI.", OH, OH, "aktiv",
                States(("aktiv", ["aufgeloest"]), ("aufgeloest", [])),
            [L("mandat", "Zuständigkeit", required: true, max: 2000), RL("bereiche", "Bereiche, in denen die Rolle arbeitet"), TL("werkzeuge", "Erlaubte Werkzeugfamilien"), N("budgetanteil", "Anteil am Budget", 0, 1)]),
            new(Ziel, "ZIE", "Ziel", "Ziel der Firma.", OH, OH, "offen",
                States(("offen", ["erreicht", "verfehlt", "verworfen"]), ("erreicht", []), ("verfehlt", []), ("verworfen", [])),
            [L("beschreibung", "Beschreibung", required: true, max: 2000), T("messgroesse", "Woran es gemessen wird"), T("zielwert", "Zielwert"), D("faellig", "Fälligkeit")]),
            new(Weisung, "W", "Weisung", "Bindende Weisung des Inhabers.", O, OH, "offen",
                States(("offen", ["in_arbeit", "erledigt", "verworfen"]), ("in_arbeit", ["erledigt", "verworfen", "offen"]), ("erledigt", []), ("verworfen", [])),
            [L("text", "Wortlaut", required: true, max: 4000), I("prioritaet", "1 höchste bis 5", 1, 5),
             T("sitzung", "Firmensitzung, in der der Inhaber den Auftrag per Prompt gab (dort wird er fortgesetzt)", max: 60, writers: H)]),
            new(Bereich, "BER", "Bereich", "Für die Firma freigegebenes Projekt eines Missum-Modus (ChatGPT, Codex, Claude Science, Claude Meetings).", A, A, "aktiv",
                States(("aktiv", ["archiviert"]), ("archiviert", ["aktiv"])),
            [
                T("pfad", "Projektordner", required: true, max: 400),
                E("modus", "Modus des Projekts", [.. ProjectModes], required: true),
                E("rechte", "Rechte der Firma im Projekt", ["lesen", "voll"], required: true),
                B("commit", "Missum darf Ergebnisse der Firma im Projekt committen", OH),
                T("gruppe", "Gruppe in der Seitenleiste", max: 60), T("symbol", "Symbol aus dem Katalog", max: 40),
                I("reihenfolge", "Position", 0, 10000), L("zweck", "Wofür die Firma das Projekt nutzt", max: 600),
                B("inhaber_angeheftet", "Vom Inhaber angeheftet", O), B("inhaber_ausgeblendet", "Vom Inhaber ausgeblendet", O),
            ]),
            new(Entscheidung, "ENT", "Entscheidung", "Getroffene Entscheidung mit Optionen und Begründung.", A, A, "angenommen",
                States(("angenommen", ["ersetzt", "bewertet"]), ("bewertet", ["ersetzt"]), ("ersetzt", [])),
            [
                L("kontext", "Ausgangslage", required: true, max: 3000), TL("optionen", "Betrachtete Optionen", required: true),
                T("wahl", "Gewählte Option", required: true, max: 600), L("begruendung", "Begründung", required: true, max: 3000),
                N("prognose_p", "Wahrscheinlichkeit 0–1, dass das Kriterium eintritt", 0, 1), T("prognose_kriterium", "Prüfbares Kriterium der Prognose", max: 600),
                D("wiedervorlage", "Datum der Wiedervorlage"), E("ergebnis", "Ob die Prognose eintrat", ["eingetreten", "nicht_eingetreten"], writers: OH),
                N("brier", "Brier-Wert der Prognose", 0, 1, writers: H),
            ]),
            new(Vorhaben, "VOR", "Vorhaben", "Zusammenhängende Arbeit mit Ziel und Kriterien.", A, A, "aktiv",
                States(("einspruchsfrist", ["aktiv", "verworfen"]), ("aktiv", ["erreicht", "abgebrochen", "pausiert"]), ("pausiert", ["aktiv", "abgebrochen"]),
                    ("erreicht", []), ("abgebrochen", []), ("verworfen", [])),
            [
                L("ziel", "Was erreicht werden soll", required: true, max: 2000), L("wert", "Warum es sich lohnt", required: true, max: 2000),
                L("erfolgskriterium", "Vorab festgelegtes, prüfbares Kriterium", required: true, max: 1200),
                E("pruefer", "Wer das Kriterium prüft", ["host", "inhaber"], required: true),
                L("abbruchkriterium", "Wann abgebrochen wird", required: true, max: 1200),
                N("budget_stunden", "GPU-Stunden-Deckel", 0, 10000), R("bereich", "Bereich"), R("sparte", "Sparte"),
                B("eigeninitiiert", "Von der KI selbst initiiert"), D("frist_ende", "Ende der Einspruchsfrist", writers: H),
                D("verbrauch_bis", "Bis wann ein Ergebnis einen Abnehmer braucht"),
            ]),
            new(Aufgabe, "AUF", "Aufgabe", "Konkrete Arbeit für einen Lauf.", A, A, "offen",
                States(("offen", ["laeuft", "blockiert", "abgebrochen"]), ("laeuft", ["offen", "erledigt", "blockiert", "abgebrochen"]),
                    ("blockiert", ["offen", "abgebrochen"]), ("erledigt", []), ("abgebrochen", [])),
            [
                L("beschreibung", "Auftrag", required: true, max: 4000), R("vorhaben", "Vorhaben"), R("weisung", "Weisung"), R("entscheidung", "Entscheidung"),
                T("rolle", "Ausführende Rolle", max: 80), R("bereich", "Freigegebenes Projekt (BER), in dem die Aufgabe läuft"),
                R("fortsetzung_von", "Frühere Aufgabe im selben Projekt, an die diese anknüpft"),
                I("rang", "1 Weisung, 2 Reparatur, 3 Pflege, 4 Ersatz, 5 Ausbau, 6 Erfindung, 7 Shop", 1, 7),
                TL("akzeptanz", "Akzeptanzkriterien"), I("versuche", "Bisherige Versuche", 0, 100, H), T("sitzung", "Gebundene Sitzung", writers: H),
                L("ergebnis", "Ergebnis laut Abschlussmeldung", max: 6000), L("offene_punkte", "Offene Punkte", max: 3000),
                L("selbsteinschaetzung", "Selbsteinschätzung gegenüber der Prognose", max: 1200),
                B("freigegeben", "Vom Inhaber freigegeben (nötig bei Autonomiestufe 0)", OH),
            ]),
            new(Erkenntnis, "ERK", "Erkenntnis", "Wissen der Firma.", A, A, "aktiv",
                States(("aktiv", ["ersetzt", "widerlegt"]), ("ersetzt", []), ("widerlegt", [])),
            [
                L("aussage", "Die Erkenntnis", required: true, max: 3000),
                E("unterart", "Art der Erkenntnis", ["behauptung", "annahme", "fakt", "verfahren", "verworfener_ansatz", "erfindung", "lektion"], required: true),
                N("konfidenz", "Konfidenz 0–1", 0, 1), TL("belege", "Beleg-IDs oder Quellen"), R("quelle", "Quelle"),
                R("gleich_wie", "Gleiche Erkenntnis wie"), R("ersetzt_objekt", "Ersetzt diese Erkenntnis"),
                E("erfindung_status", "Lebenszyklus einer Erfindung", ["gemeldet", "stand_der_technik_geprueft", "vorgestellt", "verworfen"]),
            ]),
            new(Aussage, "AUS", "Aussage", "Öffentlich verwendete Aussage mit Belegen.", MH, MH, "ungeprueft",
                States(("ungeprueft", ["gestuetzt", "strittig", "widerlegt"]), ("gestuetzt", ["strittig", "widerlegt"]), ("strittig", ["gestuetzt", "widerlegt"]), ("widerlegt", [])),
            [L("wortlaut", "Wortlaut", required: true, max: 1200), TL("belege", "Beleg-IDs"), R("inhalt", "Inhalt, in dem sie steht"), L("pruefung", "Ergebnis der Gegenprüfung", max: 1200, writers: H)]),
            new(Quelle, "QUE", "Quelle", "Abgerufene externe Quelle.", H, H, "aktiv", States(("aktiv", [])),
            [T("url", "Kanonische URL", required: true, max: 2000), D("abgerufen", "Abrufzeit"), T("hash", "SHA-256 des Inhalts", max: 80), T("snapshot", "Snapshot im Belegspeicher", max: 400), B("extern", "Externer Inhalt")]),
            new(Beleg, "BEL", "Beleg", "Beleg im Belegspeicher.", H, H, "aktiv", States(("aktiv", [])),
            [E("art", "Art des Belegs", ["werkzeug", "datei", "commit", "build", "lean", "simulation", "pruefung", "quelle", "antwort"], required: true), T("hash", "SHA-256", required: true, max: 80), T("pfad", "Pfad im Belegspeicher", max: 400), T("lauf", "Lauf", max: 120), T("herkunft", "Ursprungspfad oder Werkzeug", max: 600)]),
            new(Anfrage, "ANF", "Anfrage", "Frage, Vorschlag oder Antrag an den Inhaber.", A, OH, "offen",
                States(("offen", ["angenommen", "abgelehnt", "beantwortet", "fristablauf_angenommen", "zurueckgezogen"]),
                    ("angenommen", []), ("abgelehnt", []), ("beantwortet", []), ("fristablauf_angenommen", []), ("zurueckgezogen", [])),
            [
                E("art", "Art der Anfrage", ["frage", "vorschlag", "zustimmung", "veroeffentlichung"], required: true),
                L("gegenstand", "Worum es geht", required: true, max: 4000), TL("optionen", "Optionen"), L("empfehlung", "Empfehlung", max: 1200),
                E("vorschlag_art", "Was vorgeschlagen wird", ["sparte", "rolle", "ziel", "richtlinie", "projekt", "vorhaben", "autonomie"]),
                J("vorschlag_daten", "Felder des vorgeschlagenen Objekts"), T("gebundener_hash", "Hash, an den eine Zustimmung gebunden ist", max: 120, writers: H),
                D("frist", "Ende der Einspruchsfrist", writers: H), L("antwort", "Antwort des Inhabers", max: 4000, writers: O),
                T("berechtigung", "Berechtigung, um die ein Firmenlauf bittet (gilt nach Zustimmung)", max: 600, writers: H),
            ]),
            new(Inhalt, "INH", "Inhalt", "Inhalt der Webseite.", A, A, "entwurf",
                States(("entwurf", ["geprueft", "archiviert"]), ("geprueft", ["veroeffentlicht", "entwurf"]), ("veroeffentlicht", ["entwurf", "zurueckgenommen", "archiviert"]),
                    ("zurueckgenommen", ["entwurf", "archiviert"]), ("archiviert", [])),
            [
                T("art", "Art des Inhalts nach dem Inhaltsmodell der Webseite (Ordner unter content/)", required: true, max: 40),
                T("slug", "Kurzname/Pfad", max: 200), R("sparte", "Sparte"), TL("sprachen", "Vorhandene Sprachen"),
                E("realitaet", "Realitätsstatus", ["real", "konzept", "fiktion_altbestand"], required: true),
                T("hash", "Inhalts-Hash", max: 80, writers: H), T("commit", "Commit der Veröffentlichung", max: 80, writers: H),
                T("geprueft_hash", "Hash, für den die Gegenprüfung gilt", max: 80, writers: H), T("ersatz_fuer", "Ersetztes Altbestands-Element", max: 200),
                T("fundstelle", "Stelle auf der Webseite", max: 400),
                T("freigabe", "Freigabe des Inhabers, mit der zuletzt veröffentlicht wurde (verbraucht)", max: 40, writers: H),
            ], PublicOnWebsite: true),
            new(Produkt, "PRD", "Produkt", "Produkt einer Sparte.", A, A, "aktiv",
                States(("aktiv", ["eingestellt"]), ("eingestellt", [])),
            [R("sparte", "Sparte", required: true), L("beschreibung", "Beschreibung", required: true, max: 3000),
             E("lebenszyklus", "Lebenszyklus", ["idee", "forschung", "prototyp", "experiment", "beta", "produkt", "eingestellt"], required: true),
             T("seite", "Seite auf der Webseite", max: 400), E("realitaet", "Realitätsstatus", ["real", "konzept", "fiktion_altbestand"])], PublicOnWebsite: true),
            new(Experiment, "EXP", "Experiment", "Labs-Experiment mit Abbruchkriterium.", A, A, "laeuft",
                States(("laeuft", ["abgeschlossen", "eingestellt", "graduiert"]), ("abgeschlossen", []), ("eingestellt", []), ("graduiert", [])),
            [R("sparte", "Sparte"), L("hypothese", "Hypothese", required: true, max: 2000), T("messgroesse", "Messgröße"), L("abbruchkriterium", "Abbruchkriterium", required: true, max: 1200),
             D("laufzeit_bis", "Spätestes Ende"), L("ergebnis", "Ergebnis", max: 3000)], PublicOnWebsite: true),
            new(Publikation, "PUB", "Publikation", "Wissenschaftliche Publikation.", A, A, "entwurf",
                States(("entwurf", ["veroeffentlicht"]), ("veroeffentlicht", ["entwurf", "zurueckgezogen"]), ("zurueckgezogen", [])),
            [R("bereich", "Forschungsbereich"), T("version", "Version"), T("pdf_hash", "SHA-256 des PDF", max: 80, writers: H), T("build_status", "Ergebnis des Publikationsbaus", writers: H),
             T("autor", "Autor"), T("lizenz", "Lizenz"), L("zusammenfassung", "Zusammenfassung", max: 3000)], PublicOnWebsite: true),
            new(Befund, "INT", "Befund", "Integritätsbefund.", H, OH, "offen",
                States(("offen", ["behoben", "akzeptiert"]), ("behoben", []), ("akzeptiert", [])),
            [T("regel", "Verletzte Regel", required: true, max: 120), R("objekt", "Betroffenes Objekt"), E("schwere", "Schwere", ["info", "warnung", "fehler"], required: true), L("beschreibung", "Beschreibung", required: true, max: 2000)]),
            new(Ansicht, "ANS", "Ansicht", "Tab im Hauptfenster des Modus.", A, A, "aktiv",
                States(("aktiv", ["archiviert"]), ("archiviert", ["aktiv"])),
            [T("symbol", "Symbol aus dem Katalog", max: 40), I("reihenfolge", "Position", 0, 10000), L("zweck", "Wofür die Ansicht da ist", required: true, max: 600),
             B("inhaber_angeheftet", "Vom Inhaber angeheftet", O), B("inhaber_ausgeblendet", "Vom Inhaber ausgeblendet", O)]),
            new(Modul, "MOD", "Modul", "Modul einer Ansicht.", A, A, "aktiv",
                States(("aktiv", ["archiviert"]), ("archiviert", ["aktiv"])),
            [
                R("ansicht", "Ansicht", required: true), E("typ", "Bausteintyp", [.. CompanyLayout.Primitives], required: true),
                J("datenquelle", "Deklarative Abfrage"), J("darstellung", "Darstellungsoptionen"), I("spalten", "Breite in Spalten 1–12", 1, 12), I("position", "Position", 0, 10000),
                L("zweck", "Wofür das Modul da ist", required: true, max: 600), L("inhalt", "Text für den Bausteintyp text", max: 4000),
                R("objekt", "Objekt für den Bausteintyp herkunft"), R("kennzahl", "Kennzahl für kennzahl und diagramm"),
                B("inhaber_angeheftet", "Vom Inhaber angeheftet", O), B("inhaber_ausgeblendet", "Vom Inhaber ausgeblendet", O),
                D("leer_seit", "Zeigt seit diesem Tag keine Daten (Host, tägliche Pflege)", writers: H),
            ]),
            new(Kennzahl, "KEN", "Kennzahl", "Benannte Abfrage mit täglich gespeichertem Wert.", A, A, "aktiv",
                States(("aktiv", ["archiviert"]), ("archiviert", ["aktiv"])),
            [J("abfrage", "Deklarative Abfrage mit mass", required: true), T("einheit", "Einheit", max: 40), N("zielwert", "Zielwert"), E("richtung", "Was besser ist", ["hoch", "niedrig"]), L("zweck", "Bedeutung", max: 600)]),
            new(Lauf, "LAU", "Lauf", "Agentenlauf im Firmenkontext.", H, H, "laeuft",
                States(("laeuft", ["beendet", "abgebrochen", "fehlgeschlagen", "pausiert"]), ("pausiert", ["laeuft", "abgebrochen"]), ("beendet", []), ("abgebrochen", []), ("fehlgeschlagen", [])),
            [T("gateway_lauf", "Lauf-ID im Gateway", max: 120), T("sitzung", "Sitzung", max: 120), R("aufgabe", "Aufgabe"), T("rolle", "Rolle", max: 80), T("modell", "Modell", max: 200),
             T("modus", "Modus", max: 40), I("werkzeugaufrufe", "Werkzeugaufrufe", 0, 1000000), L("ergebnis", "Ergebnis", max: 2000)]),
            new(Schritt, "SCH", "Werkzeugschritt", "Gebuchter Werkzeugaufruf.", H, H, "erfolgreich",
                States(("erfolgreich", []), ("fehlgeschlagen", []), ("abgelehnt", []), ("unbekannt", [])),
            [T("lauf", "Lauf-ID", max: 120), T("werkzeug", "Werkzeug", required: true, max: 120), T("argumente_hash", "SHA-256 der Argumente", max: 80), T("ergebnis_hash", "SHA-256 des Ergebnisses", max: 80),
             T("risiko", "Risikoklasse", max: 40), TL("dateien", "Berührte Dateien"), L("kurz", "Kurzbeschreibung", max: 600), R("aufgabe", "Aufgabe"), T("beleg", "Beleg-Hash", max: 80)]),
            new(Ruecknahme, "R", "Rücknahme", "Vom Inhaber zurückgenommene Veröffentlichung.", OH, OH, "ausgefuehrt",
                States(("ausgefuehrt", [])),
            [R("inhalt", "Zurückgenommener Inhalt", required: true), T("commit", "Revert-Commit", max: 80), L("grund", "Grund", max: 1200)]),
            new(Bericht, "BRT", "Bericht", "Tagesprotokoll, Wochenbrief oder Rückblick.", A, A, "fertig",
                States(("fertig", [])),
            [E("art", "Art", ["tag", "woche", "quartal", "sonstiges"], required: true), T("zeitraum", "Zeitraum", max: 80), L("text", "Text", max: 20000), T("pfad", "Exportpfad", max: 400)]),
            new(Risiko, "RSK", "Risiko", "Eintrag im Risikoregister.", A, A, "offen",
                States(("offen", ["beherrscht", "eingetreten", "erledigt"]), ("beherrscht", ["offen", "erledigt"]), ("eingetreten", ["erledigt"]), ("erledigt", [])),
            [L("beschreibung", "Beschreibung", required: true, max: 2000), E("eintritt", "Wahrscheinlichkeit", ["niedrig", "mittel", "hoch"]), E("auswirkung", "Auswirkung", ["niedrig", "mittel", "hoch"]), L("massnahme", "Gegenmaßnahme", max: 2000)]),
        ];
    }
}
