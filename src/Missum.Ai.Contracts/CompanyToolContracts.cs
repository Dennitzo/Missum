using System.Text.Json;

namespace Missum.Ai.Contracts;

/// <summary>
/// Fixed tools of the mode „Unternehmen“, shared by the app (which executes them against the company of the run's
/// folder) and the Missum AI Server (which offers them). A run asks for them with the client capability
/// <see cref="Capability"/>; they do not count against the limit of dynamic client tools. Such a run orchestrates:
/// besides these tools it gets reading tools only (<see cref="OrchestratorClientTools"/> and reading server tools).
/// </summary>
public static class CompanyToolContracts
{
    /// <summary>Client capability of a company run: the server offers the company tools and only reading tools besides.</summary>
    public const string Capability = "company";
    public const string Prefix = "company.";
    public const string Status = "company.status";
    public const string Overview = "company.overview";
    public const string Goals = "company.goals";
    public const string Log = "company.log";
    public const string Site = "company.site";
    public const string CreateProject = "company.createproject";
    public const string Delegate = "company.delegate";

    /// <summary>Mode names of company.createproject and company.delegate.</summary>
    public static IReadOnlyList<string> Modes { get; } = ["ChatGPT", "Codex", "Claude Science"];

    public static bool IsCompanyTool(string? name) => name is Status or Overview or Goals or Log or Site or CreateProject or Delegate;

    /// <summary>The client tools a company run may use besides its own: reading the folder, memory and documents.</summary>
    public static IReadOnlySet<string> OrchestratorClientTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        ClientToolNames.CodingList, ClientToolNames.CodingSearch, ClientToolNames.CodingRead, ClientToolNames.CodingGitDiff,
        ClientToolNames.CodingReadOutput, ClientToolNames.CodingSearchRunEvidence, ClientToolNames.CodingSearchHistory,
        ClientToolNames.CodingSearchKnowledge, ClientToolNames.CodingRenderHtml,
        SessionMemoryToolContract.Name, MemoryNoteToolContract.Name,
        ClientToolNames.DocumentRead, ClientToolNames.DocumentsList, ClientToolNames.DocumentsSearch, ClientToolNames.DocumentsReadPages,
    };

    public static IReadOnlyList<ToolDescriptor> All { get; } =
    [
        Tool(Status, "Liest den Stand des Unternehmens: Name, Ziel, eigene Ziele, Projekte, Aufträge, Kacheln der Übersicht, Ordner mit Änderungen, lokale Webseite und die letzten Prozesseinträge.",
            30, 256 * 1024, ToolRiskClass.ReadOnly, new { type = "object", properties = new { }, required = Array.Empty<string>(), additionalProperties = false }),
        Tool(Overview, "Legt die Kacheln des Tabs „Übersicht“ fest (ersetzt alle). Gruppen mit Titel; je Kachel Titel, Markdown-Inhalt, Breite 1-4 und Höhe 1-3. Inhalt und Aufbau bestimmst du selbst.",
            30, 64 * 1024, ToolRiskClass.LocalMutation, new
            {
                type = "object",
                properties = new
                {
                    groups = new
                    {
                        type = "array", maxItems = 12,
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                title = new { type = "string", maxLength = 80 },
                                tiles = new
                                {
                                    type = "array", maxItems = 16,
                                    items = new
                                    {
                                        type = "object",
                                        properties = new
                                        {
                                            title = new { type = "string", maxLength = 80 },
                                            content = new { type = "string", maxLength = 4000, description = "Markdown: kurzer Text, Listen, Kennzahlen." },
                                            width = new { type = "integer", minimum = 1, maximum = 4, description = "Spalten von 4." },
                                            height = new { type = "integer", minimum = 1, maximum = 3, description = "Höhenstufen." },
                                            accent = new { type = "string", @enum = new[] { "neutral", "info", "success", "warning", "danger" } },
                                        },
                                        required = new[] { "title", "content" }, additionalProperties = false,
                                    },
                                },
                            },
                            required = new[] { "title", "tiles" }, additionalProperties = false,
                        },
                    },
                },
                required = new[] { "groups" }, additionalProperties = false,
            }),
        Tool(Goals, "Setzt die eigenen Ziele des Unternehmens (ersetzt die Liste). Status: offen, aktiv, erreicht, verworfen. Ziele setzt und ändert du selbstständig.",
            30, 64 * 1024, ToolRiskClass.LocalMutation, new
            {
                type = "object",
                properties = new
                {
                    goals = new
                    {
                        type = "array", maxItems = 40,
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                title = new { type = "string", maxLength = 160 },
                                status = new { type = "string", @enum = new[] { "offen", "aktiv", "erreicht", "verworfen" } },
                                note = new { type = "string", maxLength = 600 },
                            },
                            required = new[] { "title", "status" }, additionalProperties = false,
                        },
                    },
                },
                required = new[] { "goals" }, additionalProperties = false,
            }),
        Tool(Log, "Dokumentiert einen abgeschlossenen Schritt in der Datenbank: kurzer Titel und eine Zusammenfassung in eigenen Worten. Die App hängt Zeitpunkt und den git diff aller Änderungen seit dem letzten Eintrag an.",
            120, 256 * 1024, ToolRiskClass.LocalMutation, new
            {
                type = "object",
                properties = new
                {
                    title = new { type = "string", maxLength = 160 },
                    summary = new { type = "string", maxLength = 4000, description = "Zusammenfassung des Schritts, frei formuliert; Markdown ist erlaubt." },
                },
                required = new[] { "title", "summary" }, additionalProperties = false,
            }),
        Tool(Site, "Lokale Webseite des Unternehmens: start hostet einen Ordner nur auf diesem Rechner und liefert die Adresse, stop beendet, status meldet den Stand.",
            60, 64 * 1024, ToolRiskClass.Process, new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "start", "stop", "status" } },
                    root = new { type = "string", maxLength = 260, description = "Ordner mit index.html: relativ zum Unternehmensordner (z. B. Codex/Webseite oder website), als absoluter Pfad in einem freigegebenen Projekt (auch außerhalb des Unternehmensordners) oder als Projektname/Unterordner eines freigegebenen Projekts." },
                },
                required = new[] { "action" }, additionalProperties = false,
            }),
        Tool(CreateProject, "Legt ein eigenes Projekt des Unternehmens an: im Unternehmensordner unter ChatGPT/, Codex/ oder Claude Science/, mit README.md (Ziel) und .gitignore, sofort committet, mit genau einer festen Sitzung „Unternehmensname - Projektname“. Danach mit company.delegate beauftragen.",
            120, 64 * 1024, ToolRiskClass.LocalMutation, new
            {
                type = "object",
                properties = new
                {
                    modus = new { type = "string", @enum = Modes,
                        description = "ChatGPT: Recherche und Texte. Codex: Code, Webseiten, Programme. Claude Science: Forschung und Publikationen." },
                    name = new { type = "string", maxLength = 80, description = "Kurzer Projektname; wird zum Ordnernamen." },
                    ziel = new { type = "string", maxLength = 2000, description = "Ziel des Projekts; steht in der README.md." },
                },
                required = new[] { "modus", "name", "ziel" }, additionalProperties = false,
            }),
        Tool(Delegate, "Beauftragt ein eigenes oder freigegebenes Projekt: Der Prompt läuft in der festen Sitzung des Projekts wie ein Prompt des Nutzers, mit Werkzeugerkennung. fortsetzen=true führt den unterbrochenen Auftrag weiter. Das Ergebnis steht im nächsten Block [UNTERNEHMEN].",
            60, 64 * 1024, ToolRiskClass.LocalMutation, new
            {
                type = "object",
                properties = new
                {
                    modus = new { type = "string", @enum = Modes },
                    projekt = new { type = "string", maxLength = 260, description = "Name des Projekts, wie im Block [UNTERNEHMEN] aufgeführt." },
                    prompt = new { type = "string", maxLength = 20000, description = "Der Auftrag in eigenen Worten: Ziel, Rahmen, erwartetes Ergebnis." },
                    fortsetzen = new { type = "boolean", description = "true: den unterbrochenen Auftrag dieser Sitzung fortsetzen statt einen neuen zu geben." },
                },
                required = new[] { "modus", "projekt" }, additionalProperties = false,
            }),
    ];

    public static ToolDescriptor Get(string name) => All.Single(tool => tool.Name == name);

    private static ToolDescriptor Tool(string name, string description, int timeoutSeconds, int maximumOutputBytes,
        ToolRiskClass risk, object schema) =>
        new(name, description, risk, JsonSerializer.SerializeToElement(schema), timeoutSeconds, maximumOutputBytes);
}
