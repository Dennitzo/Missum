using System.Text.Json;

namespace Missum.Core.Extensions;

public interface IExtensionActionCatalog
{
    IReadOnlyList<ExtensionActionDescriptor> GetActions(ExtensionChatMode mode);
    IReadOnlyList<ExtensionGroupDescriptor> GetGroups();
    bool TryGetAction(string actionId, out ExtensionActionDescriptor? descriptor);
    bool TryGetTool(string actionId, out ExtensionToolDescriptor? descriptor);
    bool TryGetTools(string actionId, out IReadOnlyList<ExtensionToolDescriptor>? descriptors);
    bool TryGetToolByModelName(string modelToolName, out ExtensionToolDescriptor? descriptor);
    void Register(ExtensionManifest manifest);
}

public sealed class ExtensionActionCatalog : IExtensionActionCatalog
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ExtensionActionDescriptor> _actions = new(StringComparer.Ordinal);
    // A selected action can unlock several model tools for the same run. The first entry keeps
    // working for integrations that were written against a single tool per action.
    private readonly Dictionary<string, List<ExtensionToolDescriptor>> _toolsByAction = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _actionsByToolName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExtensionGroupDescriptor> _groups =
        BuiltInExtensionCatalog.Groups.ToDictionary(static group => group.GroupId, StringComparer.Ordinal);

    public static ExtensionActionCatalog CreateWithBuiltIns()
    {
        var catalog = new ExtensionActionCatalog();
        catalog.RegisterDescriptors(BuiltInExtensionCatalog.Actions, BuiltInExtensionCatalog.Tools,
            BuiltInExtensionCatalog.Groups);
        return catalog;
    }

    public IReadOnlyList<ExtensionActionDescriptor> GetActions(ExtensionChatMode mode)
    {
        lock (_gate)
        {
            return _actions.Values
                .Where(action => action.SupportedChatModes.Contains(mode))
                .OrderBy(static action => action.GroupOrder)
                .ThenBy(static action => action.ItemOrder)
                .ThenBy(static action => action.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(CloneAction)
                .ToArray();
        }
    }

    public IReadOnlyList<ExtensionGroupDescriptor> GetGroups()
    {
        lock (_gate)
        {
            return _groups.Values
                .OrderBy(static group => group.GroupOrder)
                .ThenBy(static group => group.GroupId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public bool TryGetAction(string actionId, out ExtensionActionDescriptor? descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionId);
        lock (_gate)
        {
            if (_actions.TryGetValue(actionId, out var found))
            {
                descriptor = CloneAction(found);
                return true;
            }
        }

        descriptor = null;
        return false;
    }

    public bool TryGetTool(string actionId, out ExtensionToolDescriptor? descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionId);
        lock (_gate)
        {
            if (_toolsByAction.TryGetValue(actionId, out var found) && found.Count > 0)
            {
                descriptor = CloneTool(found[0]);
                return true;
            }
        }

        descriptor = null;
        return false;
    }

    public bool TryGetTools(string actionId, out IReadOnlyList<ExtensionToolDescriptor>? descriptors)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionId);
        lock (_gate)
        {
            if (_toolsByAction.TryGetValue(actionId, out var found) && found.Count > 0)
            {
                descriptors = found.Select(CloneTool).ToArray();
                return true;
            }
        }

        descriptors = null;
        return false;
    }

    public bool TryGetToolByModelName(string modelToolName, out ExtensionToolDescriptor? descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelToolName);
        lock (_gate)
        {
            if (_actionsByToolName.TryGetValue(modelToolName, out var actionId)
                && _toolsByAction.TryGetValue(actionId, out var registered)
                && registered.FirstOrDefault(tool => string.Equals(tool.ModelToolName, modelToolName, StringComparison.Ordinal)) is { } found)
            {
                descriptor = CloneTool(found);
                return true;
            }
        }

        descriptor = null;
        return false;
    }

    public void Register(ExtensionManifest manifest)
    {
        ExtensionManifestValidator.Validate(manifest).ThrowIfInvalid();
        RegisterDescriptors(manifest.Actions, manifest.Tools, manifest.Groups ?? []);
    }

    private void RegisterDescriptors(
        IReadOnlyCollection<ExtensionActionDescriptor> actions,
        IReadOnlyCollection<ExtensionToolDescriptor> tools,
        IReadOnlyCollection<ExtensionGroupDescriptor> groups)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(groups);
        var groupCopies = groups.ToArray();

        var actionCopies = actions.Select(CloneAction).ToArray();
        var toolCopies = tools.Select(CloneTool).ToArray();
        var incomingActionIds = new HashSet<string>(actionCopies.Select(static action => action.ActionId), StringComparer.Ordinal);
        if (incomingActionIds.Count != actionCopies.Length)
            throw new InvalidDataException("Der Action-Katalog enthält doppelte Action-IDs.");
        var incomingToolNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in actionCopies)
        {
            var separator = action.ActionId.IndexOf('/');
            var expectedExtensionId = separator > 0 ? action.ActionId[..separator] : string.Empty;
            ExtensionManifestValidator.ValidateAction(action, expectedExtensionId).ThrowIfInvalid();
        }
        foreach (var tool in toolCopies)
        {
            if (!incomingActionIds.Contains(tool.ActionId))
                throw new InvalidDataException($"Tool '{tool.ModelToolName}' verweist nicht auf eine gleichzeitig registrierte Action.");
            if (!ExtensionIdentifiers.TryValidateModelToolName(tool.ModelToolName, out var toolError))
                throw new InvalidDataException(toolError);
            if (!incomingToolNames.Add(tool.ModelToolName))
                throw new InvalidDataException($"Modell-Toolname '{tool.ModelToolName}' ist im Registrierungssatz doppelt.");
            if (tool.InputSchema.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"InputSchema von '{tool.ModelToolName}' muss ein JSON-Objekt sein.");
            if (!Enum.IsDefined(tool.RiskClass))
                throw new InvalidDataException($"RiskClass von '{tool.ModelToolName}' ist unbekannt.");
        }

        lock (_gate)
        {
            var actionCollision = actionCopies.FirstOrDefault(action => _actions.ContainsKey(action.ActionId));
            if (actionCollision is not null)
                throw new InvalidDataException($"Action-ID '{actionCollision.ActionId}' ist bereits registriert.");
            var toolNameCollision = toolCopies.FirstOrDefault(tool => _actionsByToolName.ContainsKey(tool.ModelToolName));
            if (toolNameCollision is not null)
                throw new InvalidDataException($"Modell-Toolname '{toolNameCollision.ModelToolName}' ist bereits registriert.");

            foreach (var action in actionCopies)
                _actions.Add(action.ActionId, action);
            foreach (var tool in toolCopies)
            {
                if (!_toolsByAction.TryGetValue(tool.ActionId, out var registered))
                {
                    registered = [];
                    _toolsByAction.Add(tool.ActionId, registered);
                }
                registered.Add(tool);
                _actionsByToolName.Add(tool.ModelToolName, tool.ActionId);
            }
            // A package may rename or add a group. The first declaration wins so the built-in
            // purpose labels stay authoritative and a package cannot overwrite another package.
            foreach (var group in groupCopies.Where(static group => group is not null))
                _groups.TryAdd(group.GroupId, group);
        }
    }

    private static ExtensionActionDescriptor CloneAction(ExtensionActionDescriptor action) =>
        action with { SupportedChatModes = [.. action.SupportedChatModes] };

    private static ExtensionToolDescriptor CloneTool(ExtensionToolDescriptor tool) =>
        tool with { InputSchema = tool.InputSchema.Clone() };
}

public static class BuiltInExtensionCatalog
{
    private static readonly ExtensionChatMode[] AllModes =
        [ExtensionChatMode.General, ExtensionChatMode.Coding, ExtensionChatMode.ClaudeScience];

    /// <summary>
    /// Every mode except ChatGPT (General). ChatGPT stays limited to text answers, research and
    /// memory, so tools that create files or media, control the computer or build code are absent there.
    /// </summary>
    public static IReadOnlyList<ExtensionChatMode> ModesWithoutChatGpt { get; } =
        [ExtensionChatMode.Coding, ExtensionChatMode.ClaudeScience];

    // Purpose groups for the composer tool menu. Every tool sits in the group that matches what it
    // does, so an empty group simply disappears from the menu in the current chat mode.
    public const string GroupFiles = "files";
    public const string GroupPlanning = "planning";
    public const string GroupResearch = "research";
    public const string GroupAnalysis = "analysis";
    public const string GroupGeneration = "generation";
    public const string GroupIntegrations = "integrations";

    public static IReadOnlyList<ExtensionGroupDescriptor> Groups { get; } =
    [
        new(GroupFiles, "Dateien und Dokumente", 10),
        new(GroupPlanning, "Planung und Kontext", 20),
        new(GroupResearch, "Recherche", 30),
        new(GroupAnalysis, "Analysieren", 40),
        new(GroupGeneration, "Generierung", 50),
        new(GroupIntegrations, "Programmintegrationen", 60),
    ];

    /// <summary>
    /// Kinds of <c>computer.act</c>. navigate, back, forward and select act on the page of the Missum browser over its
    /// DOM; the others act on the surface of the current observation (a web page or a program window).
    /// </summary>
    public static readonly string[] ComputerActionKinds =
    [
        "navigate", "back", "forward", "click", "double_click", "right_click", "middle_click", "type", "set_value", "select",
        "keypress", "scroll", "drag", "move", "inspect", "focus", "window", "launch", "wait",
    ];

    /// <summary>windowAction values of the kind window: for program windows and the window of the Missum browser.</summary>
    public static readonly string[] ComputerWindowActions = ["focus", "maximize", "resize", "restore", "minimize", "close"];

    /// <summary>Most steps one <c>computer.act</c> call may chain.</summary>
    public const int ComputerMaximumBatchActions = 24;

    public static IReadOnlyDictionary<string, string> GroupLabels { get; } =
        Groups.ToDictionary(static group => group.GroupId, static group => group.Label, StringComparer.Ordinal);

    public static IReadOnlyList<ExtensionActionDescriptor> Actions { get; } =
    [
        Immediate(BuiltInActionIds.AttachFilesAndFolders, "Dateien und Ordner", "Dateien oder Ordner zum aktuellen Chat hinzufügen", "attachment", GroupFiles, 10, 10),
        Selectable(BuiltInActionIds.CreateDocument, "Dokumente erstellen", "Word, PDF, Tabellen und Präsentationen erstellen", "document", GroupFiles, 10, 20,
            [.. ModesWithoutChatGpt]),
        Immediate(BuiltInActionIds.ExportChatPdf, "Chat als PDF exportieren", "Den vollständigen Chat über den Speicherdialog als PDF exportieren", "pdf", GroupFiles, 10, 30),
        Selectable(BuiltInActionIds.PlanMode, "Planmodus", "Projekt schreibgeschützt analysieren und vor Änderungen einen umsetzbaren Plan abstimmen", "plan", GroupPlanning, 20, 10,
            [ExtensionChatMode.Coding, ExtensionChatMode.ClaudeScience]),
        Selectable(BuiltInActionIds.ComputerUse, "Computer-Use", "Windows und beliebige Programme sehen und mit Maus und Tastatur bedienen; Webseiten steuert es ohne Auswahl im Missum-Browser", "computer", GroupIntegrations, 60, 30),
        // Self-improvement builds Missum's own source code: a Codex task only, not offered in the other modes.
        Selectable(BuiltInActionIds.SelfImprovement, "Selbstverbesserung", "Den zugeordneten Anwendungsquellcode bauen und prüfen", "computer", GroupIntegrations, 60, 40,
            [ExtensionChatMode.Coding]),
        Selectable(BuiltInActionIds.WebSearch, "Websuche", "Aktuelle Quellen im Web durchsuchen", "web", GroupResearch, 30, 10),
        Selectable(BuiltInActionIds.DeepResearch, "Deep Research", "Eine mehrstufige, quellenbasierte Recherche starten", "research", GroupResearch, 30, 20),
        Selectable(BuiltInActionIds.Lean, "Lean", "Mathematische Aussagen mit Lean 4 und Mathlib formalisieren und Beweise prüfen", "lean", GroupResearch, 30, 30,
            [.. ModesWithoutChatGpt]),
        // Vorlesen is no tool of its own: Missum reads answers automatically (settings) or from the message footer.
        // Translation needs no tool either; the AI translates when the prompt asks for it.
        Selectable(BuiltInActionIds.ImageAnalysis, "Bild analysieren", "Bilder inhaltlich untersuchen", "image", GroupAnalysis, 40, 10),
        Selectable(BuiltInActionIds.VideoAnalysis, "Video analysieren", "Videodateien inhaltlich untersuchen", "video", GroupAnalysis, 40, 20),
        Selectable(BuiltInActionIds.AudioAnalysis, "Audio analysieren", "Audiodateien inhaltlich untersuchen", "audio", GroupAnalysis, 40, 30),
        Selectable(BuiltInActionIds.GenerateImage, "Bild erstellen",
            "Bilder aus einer Beschreibung erzeugen oder vorhandene Bilder bearbeiten: Upscale, Filter, Format und Auflösung", "image", GroupGeneration, 50, 10,
            [.. ModesWithoutChatGpt]),
    ];

    public static IReadOnlyList<ExtensionToolDescriptor> Tools { get; } =
    [
        Tool(BuiltInActionIds.WebSearch, "web.search", "Aktuelle Quellen im Web durchsuchen", 120, 2 * 1024 * 1024),
        Tool(BuiltInActionIds.DeepResearch, "research.deep", "Mehrstufige Recherche mit Quellen ausführen", 1_800, 16 * 1024 * 1024),
        Tool(BuiltInActionIds.ImageAnalysis, "media.image.analyze", "Bildinhalte analysieren", 600, 16 * 1024 * 1024),
        Tool(BuiltInActionIds.AudioAnalysis, "media.audio.analyze", "Audioinhalte analysieren", 600, 16 * 1024 * 1024),
        Tool(BuiltInActionIds.VideoAnalysis, "media.video.analyze", "Videoinhalte analysieren", 600, 16 * 1024 * 1024),
        Tool(BuiltInActionIds.CreateDocument, "document.create", "Ein Dokument erzeugen", 600, 16 * 1024 * 1024),
        Tool(BuiltInActionIds.GenerateImage, "image.generate", "Ein Bild erzeugen oder bearbeiten", 600, 16 * 1024 * 1024),
        Tool(BuiltInActionIds.SelfImprovement, "selfimprovement.build", "Startet einen isolierten Missum-Build mit Pflichtprüfungen. Liefert die Kandidatenkennung für die Statusabfrage.", 60, 64 * 1024,
            ExtensionToolRiskClass.Process, new { type = "object", properties = new { }, required = Array.Empty<string>(), additionalProperties = false }),
        Tool(BuiltInActionIds.SelfImprovement, "selfimprovement.status", "Ruft den Build-Bericht ab. waitSeconds wartet bis zum nächsten abgeschlossenen Prüfschritt (ein Build dauert mehrere Minuten). logStep und lineOffset lesen das Protokoll eines Prüfschritts.", 330, 64 * 1024,
            schema: new { type = "object", properties = new
            {
                candidateId = new { type = "string" },
                waitSeconds = new { type = "integer", minimum = 0, maximum = 300 },
                logStep = new { type = "string", @enum = new[] { "portable", "app-tests", "ai-stack", "portable-smoke", "gateway-smoke" } },
                lineOffset = new { type = "integer", minimum = 0, maximum = 100000 },
            }, required = new[] { "candidateId" }, additionalProperties = false }),
        Tool(BuiltInActionIds.SelfImprovement, "selfimprovement.apply", "Prüft einen vollständig geprüften Kandidaten erneut und übernimmt ihn. Liefert bei Abweichungen einen konkreten Fehlerbericht.", 3600, 64 * 1024,
            ExtensionToolRiskClass.Process, new { type = "object", properties = new { candidateId = new { type = "string" } }, required = new[] { "candidateId" }, additionalProperties = false }),
        Tool(BuiltInActionIds.ComputerUse, "computer.observe", "Beobachtet das Arbeitsfenster (observationId). Webseite im Missum-Browser: Seitenzustand als Text (url, title, headings, elements mit i und Mitte at, graphics, text); query durchsucht sie, image liefert ein Bild. Programmfenster: Bild mit nummerierten Bedienelementen, Programm und Fensterliste.", 300, 4 * 1024 * 1024,
            schema: new
            {
                type = "object", properties = new
                {
                    scope = new { type = "string", @enum = new[] { "desktop", "window" }, description = "window: das Arbeitsfenster (Standard); desktop: gesamter Desktop mit Taskleiste, etwa um ein Fenster zu finden." },
                    image = new { type = "boolean", description = "Bild anhängen. Standard: bei Programmfenstern ja, bei Webseiten nein (nur für Bildinhalte, Canvas oder Layout nötig)." },
                    query = new { type = "string", description = "Nur Webseiten: Text wie auf der Seite. Sucht die ganze Seite ab, auch beim Scrollen nachgeladene und verborgene Bereiche; found sagt, ob er dort steht, Treffer mit i sind direkt klickbar." },
                    maxTextCharacters = new { type = "integer", minimum = 200, maximum = 20000, description = "Nur Webseiten: Höchstzahl an Textzeichen (Standard 3000)." },
                },
                required = Array.Empty<string>(), additionalProperties = false,
            }),
        Tool(BuiltInActionIds.ComputerUse, "computer.act", "Führt eine Aktion aus. Webseiten: navigate (url) im Missum-Browser, click, type (text, submit), select, keypress, scroll, back, forward; das Ergebnis nennt Änderungen. Programme: click, type, keypress, scroll, drag, window, launch, wait zur Beobachtung. actions: mehrere Schritte; image: Bild danach.", 300, 1024 * 1024,
            ExtensionToolRiskClass.LocalMutation, new
            {
                type = "object", properties = new
                {
                    observationId = new { type = "string", description = "Kennung der Beobachtung, auf die sich elementIndex oder x/y beziehen; für navigate, back, forward, launch und wait nicht nötig." },
                    kind = new { type = "string", @enum = ComputerActionKinds },
                    elementIndex = new { type = "integer", minimum = 1, description = "i eines Elements aus elements; zuverlässiger als Koordinaten." },
                    // Before x/y: the tool grammar of llama.cpp allows optional fields only in this order, so a coordinate
                    // space written first must not shut out the coordinates.
                    coordinateSpace = new { type = "string", @enum = new[] { "pixels", "normalized1000" },
                        description = "Vor x/y angeben; Pflicht bei Programmfenstern. pixels: Bild- bzw. Seitenpixel; normalized1000: je Achse 0 bis 999." },
                    x = new { type = "number", description = "Horizontale Koordinate (Webseite: at in Seitenpixeln; Programm: Bildpixel), wenn kein elementIndex passt." },
                    y = new { type = "number", description = "Vertikale Koordinate, wie x." },
                    endX = new { type = "number", description = "Zielpunkt bei drag." }, endY = new { type = "number", description = "Zielpunkt bei drag." },
                    button = new { type = "string", @enum = new[] { "left", "right", "middle" }, description = "Maustaste bei drag (Standard left). In 3D-Viewports: right schaut sich um, middle verschiebt die Sicht." },
                    modifiers = new { type = "string", description = "Gehaltene Tasten bei Mausaktionen: ctrl, shift, alt, verbunden mit + (alt+drag kreist im 3D-Viewport um das Ziel, ctrl+click wählt mehrere aus)." },
                    imageWidth = new { type = "integer" }, imageHeight = new { type = "integer" },
                    text = new { type = "string", description = "Text für type oder set_value (ersetzt den Inhalt), Option für select; bei scroll auf Webseiten die Textstelle, zu der gesprungen wird (auch in nachgeladenen Bereichen)." },
                    submit = new { type = "boolean", description = "Webseiten: bei type danach Enter drücken (Suche oder Formular abschicken)." },
                    url = new { type = "string", description = "Adresse für navigate." },
                    key = new { type = "string", description = "Taste oder Kombination, z. B. enter, tab, escape, ctrl+s, alt+f4, win, win+r, f5." },
                    scrollY = new { type = "integer", description = "Vertikal scrollen: positiv nach unten, negativ nach oben (Programme: 120 je Mausradrastung, Webseiten: Pixel)." },
                    scrollX = new { type = "integer", description = "Horizontal scrollen: positiv nach rechts." },
                    seconds = new { type = "integer", minimum = 1, maximum = 10, description = "Wartezeit bei wait (Standard 2)." },
                    windowId = new { type = "string", description = "Fenster aus windows für focus oder window. Ohne windowId gilt window dem Arbeitsfenster, auf Webseiten dem Fenster des Missum-Browsers." },
                    windowAction = new { type = "string", @enum = ComputerWindowActions,
                        description = "Für kind window: maximize füllt den Bildschirm, resize setzt die Größe mit width und height, restore stellt die vorige Größe her." },
                    width = new { type = "integer", minimum = 200, maximum = 16000, description = "Neue Fensterbreite in Bildschirmpixeln bei resize; höchstens die Arbeitsfläche." },
                    height = new { type = "integer", minimum = 150, maximum = 16000, description = "Neue Fensterhöhe bei resize." },
                    target = new { type = "string", description = "Für launch: Programm (notepad, calc, explorer, unreal), Pfad, Ordner oder .uproject-Datei. Webseiten öffnet navigate." },
                    arguments = new { type = "string", description = "Optionale Startparameter für launch." },
                    image = new { type = "boolean", description = "Nach der Aktion ein Bild des Arbeitsfensters anhängen (spart einen eigenen observe-Schritt)." },
                    actions = new
                    {
                        type = "array", minItems = 1, maxItems = ComputerMaximumBatchActions,
                        description = "Mehrere Schritte nacheinander zur selben Beobachtung (etwa Formular ausfüllen und absenden, Tasten einer Rechnung); bricht beim ersten Fehler ab. Jeder Schritt hat kind und dieselben Felder wie eine einzelne Aktion.",
                        items = new
                        {
                            type = "object", properties = new
                            {
                                kind = new { type = "string", @enum = ComputerActionKinds },
                                elementIndex = new { type = "integer", minimum = 1 },
                                coordinateSpace = new { type = "string", @enum = new[] { "pixels", "normalized1000" } },
                                x = new { type = "number" }, y = new { type = "number" },
                                endX = new { type = "number" }, endY = new { type = "number" }, button = new { type = "string" }, modifiers = new { type = "string" },
                                text = new { type = "string" }, submit = new { type = "boolean" }, url = new { type = "string" }, key = new { type = "string" },
                                scrollY = new { type = "integer" }, scrollX = new { type = "integer" }, seconds = new { type = "integer", minimum = 1, maximum = 10 },
                                windowId = new { type = "string" }, windowAction = new { type = "string", @enum = ComputerWindowActions },
                                width = new { type = "integer" }, height = new { type = "integer" }, target = new { type = "string" },
                                arguments = new { type = "string" },
                            },
                            required = new[] { "kind" }, additionalProperties = false,
                        },
                    },
                },
                required = Array.Empty<string>(), additionalProperties = false,
            }),
    ];

    private static ExtensionActionDescriptor Immediate(
        string actionId,
        string name,
        string description,
        string icon,
        string group,
        int groupOrder,
        int itemOrder) =>
        new(actionId, name, description, icon, group, groupOrder, itemOrder, [.. AllModes],
            ExtensionActionKind.Immediate, ExtensionSelectionBehavior.None);

    private static ExtensionActionDescriptor Selectable(
        string actionId,
        string name,
        string description,
        string icon,
        string group,
        int groupOrder,
        int itemOrder,
        ExtensionChatMode[]? supportedModes = null) =>
        new(actionId, name, description, icon, group, groupOrder, itemOrder, [.. (supportedModes ?? AllModes)],
            ExtensionActionKind.SelectableTool, ExtensionSelectionBehavior.Toggle);

    private static ExtensionToolDescriptor Tool(
        string actionId,
        string modelToolName,
        string description,
        int timeoutSeconds,
        int maximumOutputBytes,
        ExtensionToolRiskClass riskClass = ExtensionToolRiskClass.ReadOnly,
        object? schema = null) =>
        new(actionId, modelToolName, description,
            JsonSerializer.SerializeToElement(schema ?? new { type = "object", additionalProperties = true }),
            timeoutSeconds, maximumOutputBytes, riskClass);
}
