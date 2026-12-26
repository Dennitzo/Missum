using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Research;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class AgentToolCatalog
{
    public const string SelectorToolName = "assistant.selectTool";
    public const string LegacySelectorToolName = "go.selectTool";
    private static readonly string[] SelectorRequiredProperties = ["name"];
    private static readonly string[] ProcessOutputStreams = ["stdout", "stderr", "both"];
    internal const int MaximumProcessOutputCharacters = 4 * 1024 * 1024;
    private static readonly string[] DefaultServerTools =
    [
        "web.search", "web.fetch", "media.inspect", "media.analyze",
        "image.generate", "speech.synthesize", "math.evaluate", "context.embed", "context.retrieve",
    ];
    private readonly Dictionary<string, AgentToolSpec> _tools = CreateTools();

    /// <summary>
    /// The complete tool list of a run. It depends only on the request, never on the age of the chat or the state of the
    /// GPUs.
    /// </summary>
    public IReadOnlyList<AgentToolSpec> GetAvailableTools(RunRequest request)
    {
        var requestedServerTools = request.AllowedServerTools ?? (request.Mode == RunMode.Coding ? [] : DefaultServerTools);
        if (requestedServerTools.Contains(CodingDeepResearchPipeline.ToolName, StringComparer.Ordinal)
            && (!requestedServerTools.Contains("web.search", StringComparer.Ordinal)
                || !requestedServerTools.Contains("web.fetch", StringComparer.Ordinal)))
            throw new ArgumentException("web.deepResearch requires explicit web.search/web.fetch permission.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in requestedServerTools)
        {
            if (SubagentToolNames.All.Contains(name, StringComparer.Ordinal)) continue; // Offered by capability only.
            if (!_tools.TryGetValue(name, out var tool) || !tool.ServerSide)
            {
                throw new ArgumentException($"Unknown or unavailable server tool: {name}");
            }
            names.Add(name);
        }
        names.ExceptWith(BackgroundProcessPolicy.ToolNames);
        if (names.Contains(CodingWorkingStateTools.PlanTool))
            throw new ArgumentException("Coding state tools are selected by coding capabilities/options, not server-tool permissions.");
        var capabilities = request.ClientCapabilities ?? [];
        var codingEnabled = HasCapability(capabilities, "coding")
            && (request.Mode == RunMode.Coding || HasCapability(capabilities, "workspace"));
        if (codingEnabled)
        {
            names.UnionWith(CodingToolCatalog.CreateTools().Where(tool => tool.RiskClass != ToolRiskClass.Process
                && (tool.Name is not ("coding.readOutput" or "coding.searchRunEvidence")
                    || HasCapability(capabilities, "coding.evidence"))).Select(static tool => tool.Name));
            names.Add(CodingWorkingStateTools.PlanTool);
        }
        if (codingEnabled && HasCapability(capabilities, "coding.process"))
        {
            names.UnionWith(CodingToolCatalog.CreateTools().Where(static tool => tool.RiskClass == ToolRiskClass.Process)
                .Select(static tool => tool.Name));
            // Long-running processes continue in the background; these server tools
            // observe and stop only the calling run's own background processes.
            names.UnionWith(BackgroundProcessPolicy.ToolNames);
        }
        if (HasCapability(capabilities, "math.lean")) names.Add(ClientToolNames.MathFormalProof);
        // Claude Science builds its publication only through this tool; the app no longer renders it in the background.
        if (codingEnabled && ScienceSkill.Enabled(request)) names.Add(ClientToolNames.SciencePublicationBuild);
        if (HasCapability(capabilities, "documentIo"))
        {
            names.UnionWith([ClientToolNames.DocumentRead, ClientToolNames.DocumentCreate]);
        }
        if (HasCapability(capabilities, "documents"))
        {
            names.UnionWith([ClientToolNames.DocumentsList, ClientToolNames.DocumentsSearch, ClientToolNames.DocumentsReadPages]);
        }
        if (HasCapability(capabilities, "visual-tools")) names.Add(WorkspaceTools.ImageInput);
        if (HasCapability(capabilities, "workspace") && HasCapability(capabilities, "image.edit")) names.Add(WorkspaceTools.ImageEdit);
        if (HasCapability(capabilities, "workspace") && HasCapability(capabilities, "workspace.open")) names.Add(WorkspaceTools.Open);
        // PDF bytes are never model-generated. document.create edits a bounded
        // canonical source and delegates rendering to Missum's deterministic path.
        var result = names
            .OrderBy(static name => name, StringComparer.Ordinal)
            .Select(name => _tools[name])
            .ToList();
        // The main agent and a subagent call the client's tools (Computer-Use, extensions) themselves.
        foreach (var descriptor in request.ClientTools ?? [])
        {
            if (IsReservedToolName(descriptor.Name)
                || result.Any(tool => string.Equals(tool.Name, descriptor.Name, StringComparison.Ordinal)))
                throw new ArgumentException($"Dynamic client tool collides with a reserved tool: {descriptor.Name}");
            result.Add(CreateDynamicClientTool(descriptor));
        }
        if (OffersSubagents(request)) result.AddRange([SpawnTool, WaitTool]);
        // A subagent gets a fixed list for its access level; the skills below follow from the tools that are left.
        if (request.Subagent is { } relation)
            result.RemoveAll(tool => !SubagentAccess.AllowsTool(relation.Access, tool.Name, tool.RiskClass));
        // A loaded skill with reference files gets skill.read (its schema lists exactly those files).
        if (CreateSkillReadTool(result.Select(static tool => tool.Name)) is { } skillRead) result.Add(skillRead);
        // Delegated tools execute in the parent's local session/workspace. The
        // child's private conversation/cache identity must not change either
        // the permitted Lean project or the already evaluated tool prefix.
        var ownerSessionId = request.Subagent?.ParentSessionId ?? request.SessionId;
        var leanProjectId = Guid.TryParse(ownerSessionId, out var sessionId) ? "research-" + sessionId.ToString("N") : null;
        if (leanProjectId is not null)
        {
            var index = result.FindIndex(static tool => tool.Name == ClientToolNames.MathFormalProof);
            if (index >= 0)
            {
                var tool = result[index];
                var schema = JsonNode.Parse(tool.Schema.GetRawText())!.AsObject();
                schema["properties"]!["projectId"]!["enum"] = new JsonArray(leanProjectId);
                result[index] = tool with { Schema = JsonSerializer.SerializeToElement(schema) };
            }
        }
        if (ScienceSkill.Enabled(request))
        {
            var planIndex = result.FindIndex(tool => tool.Name == CodingWorkingStateTools.PlanTool);
            if (planIndex >= 0) result[planIndex] = ScienceSkill.DescribePlanTool(result[planIndex]);
        }
        // Plan mode advertises the same tool set as the implementation run: tool definitions
        // open the native prompt, so any difference forced a full re-evaluation of the whole
        // plan conversation once the plan was accepted. Mutating tools are refused at
        // execution instead (PlanModeAllowsTool).
        // Desktop control is an ordinary tool next to every other one the run offers.
        return result.OrderBy(static tool => tool.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Plan mode only inspects: no writes, processes or generated media. Subagents may inspect as well;
    /// <see cref="GrantedAccess"/> keeps them reading. coding.updatePlan is accepted without storing anything.
    /// </summary>
    public static bool PlanModeAllowsTool(RunRequest request, AgentToolSpec tool) =>
        request.ConversationProfile != ConversationProfile.PlanMode
        // Looking at web pages: the app allows only opening, scrolling and waiting there (computer.act). Notes go to the
        // memory, never to the project.
        || tool.Name is ComputerUseTools.Act or MemoryNoteToolContract.Name
        || (tool.RiskClass == ToolRiskClass.ReadOnly
            && tool.Name is not ("image.generate" or "speech.synthesize" or "context.embed"));

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Resolution intentionally stays on the catalog service API.")]
    public AgentToolSpec Resolve(string name, IReadOnlyList<AgentToolSpec> available)
    {
        _ = _tools; // Keep resolution on the catalog instance so future registrations remain scoped to it.
        var registered = available.SingleOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));
        if (registered is null)
            throw new InvalidOperationException($"Unknown or unavailable structured tool: {name}");
        return registered;
    }

    public static LmToolDefinition CreateSelectorDefinition(IReadOnlyList<AgentToolSpec> available)
    {
        ArgumentNullException.ThrowIfNull(available);
        if (available.Count == 0)
        {
            throw new ArgumentException("A tool selector requires at least one available tool.", nameof(available));
        }
        var ordered = available.OrderBy(static tool => tool.Name, StringComparer.Ordinal).ToArray();
        var catalog = string.Join("\n", ordered.Select(static tool => $"- {tool.Name}: {tool.Description[..Math.Min(180, tool.Description.Length)]}"));
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                name = new
                {
                    type = "string",
                    @enum = ordered.Select(static tool => tool.Name).ToArray(),
                    description = "Name des Werkzeugs, dessen vollständiges Schema im nächsten Modellturn benötigt wird.",
                },
            },
            required = SelectorRequiredProperties,
        }, MissumAiProtocol.CreateJsonOptions());
        return new LmToolDefinition(
            SelectorToolName,
            "Wähle genau einen Werkzeugnamen. Der Assistent stellt im nächsten Modellturn ausschließlich Beschreibung und vollständiges Schema dieses Werkzeugs bereit.\n" + catalog,
            schema);
    }

    public AgentToolSpec ResolveSelection(JsonElement arguments, IReadOnlyList<AgentToolSpec> available)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || arguments.EnumerateObject().Any(static property => property.Name != "name")
            || !arguments.TryGetProperty("name", out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new ArgumentException("assistant.selectTool requires exactly one non-empty string property named 'name'.");
        }
        return Resolve(value.GetString()!, available);
    }

    public static bool IsSelectorToolName(string? name) =>
        string.Equals(name, SelectorToolName, StringComparison.Ordinal)
        || string.Equals(name, LegacySelectorToolName, StringComparison.Ordinal);

    public static bool IsReservedToolName(string? name) =>
        IsSelectorToolName(name) || name is not null && (name.StartsWith("research.", StringComparison.Ordinal)
            || SubagentToolNames.All.Contains(name, StringComparer.Ordinal)
            || CreateTools().ContainsKey(name));

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Validation intentionally stays on the catalog service API.")]
    public void Validate(AgentToolSpec tool, JsonElement arguments)
    {
        _ = _tools; // Validation belongs to the same catalog instance as discovery and resolution.
        if (tool.Name == CodingWorkingStateTools.PlanTool) return; // The plan accepts every call (CodingPlanInput).
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"Tool {tool.Name} requires an object argument.");
        }
        if (tool.Name == "web.fetch") ValidateFetchUrl(arguments);

        var allowed = tool.AllowedProperties;
        foreach (var property in arguments.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) && !IsFormerSpawnArgument(tool.Name, property.Name))
            {
                throw new ArgumentException($"Tool {tool.Name} received unknown property '{property.Name}'.");
            }
        }

        foreach (var required in tool.RequiredProperties)
        {
            if (!arguments.TryGetProperty(required, out _))
            {
                throw new ArgumentException($"Tool {tool.Name} is missing required property '{required}'.");
            }
        }

        ValidateToolSpecific(tool.Name, arguments);
    }

    private static AgentToolSpec CreateDynamicClientTool(ToolDescriptor descriptor)
    {
        var schema = descriptor.InputSchema;
        var required = schema.TryGetProperty("required", out var requiredElement)
            ? requiredElement.EnumerateArray().Select(static item => item.GetString()!).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var allowed = schema.TryGetProperty("properties", out var propertiesElement)
            ? propertiesElement.EnumerateObject().Select(static property => property.Name).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        return new AgentToolSpec(
            descriptor.Name,
            descriptor.Description,
            descriptor.RiskClass,
            ServerSide: false,
            schema.Clone(),
            required,
            allowed);
    }

    private static void ValidateToolSpecific(string name, JsonElement value)
    {
        if (WorkspaceTools.IsLocal(name)) { WorkspaceTools.Validate(name, value); return; }
        if (name.StartsWith("coding.", StringComparison.Ordinal))
        {
            CodingToolCatalog.Validate(name, value);
            return;
        }
        if (name is ClientToolNames.MathSymbolic or ClientToolNames.MathNumeric or ClientToolNames.MathSmt
            or ClientToolNames.MathFormalProof or ClientToolNames.ResearchCodeWrite
            or ClientToolNames.ResearchCodeExecute or ClientToolNames.ResearchCodeTest
            or ClientToolNames.ResearchCodeBenchmark or ClientToolNames.ResearchCodeRestore)
        {
            CodingToolCatalog.Validate(name, value);
            return;
        }
        switch (name)
        {
            case SubagentToolNames.Spawn:
                RequireString(value, "task", 1, SubagentToolNames.MaximumTaskCharacters);
                OptionalEnum(value, "access", SubagentAccess.All);
                OptionalString(value, "resumeRunId", 1, 128);
                break;
            case SubagentToolNames.Wait:
                RequireString(value, "runId", 1, 128);
                break;
            case BackgroundProcessPolicy.StatusTool:
                OptionalString(value, "processId", 1, 200);
                break;
            case BackgroundProcessPolicy.OutputTool:
                RequireString(value, "processId", 1, 200);
                OptionalEnum(value, "stream", ProcessOutputStreams);
                OptionalInteger(value, "maximumCharacters", 1, MaximumProcessOutputCharacters);
                break;
            case BackgroundProcessPolicy.StopTool:
                RequireString(value, "processId", 1, 200);
                RequireString(value, "reason", 1, 2000);
                break;
            case BackgroundProcessPolicy.WaitTool:
                OptionalString(value, "reason", 1, 500);
                break;
            case ClientToolNames.ResearchDeliverablesVerify:
                RequireString(value, "projectId", 1, 128);
                break;
            case ClientToolNames.SciencePublicationBuild:
                if (value.TryGetProperty("checkOnly", out var checkOnly) && checkOnly.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new ArgumentException("checkOnly must be a boolean.");
                break;
            case CodingDeepResearchPipeline.ToolName:
                RequireString(value, "task", 1, RunProcessor.MaximumResearchTaskCharacters);
                OptionalInteger(value, "maximumSearches", 1, 12);
                OptionalInteger(value, "maximumSources", 1, 12);
                OptionalInteger(value, "maximumWorks", 1, 10_000);
                OptionalInteger(value, "maximumFullTexts", 1, 1_000);
                OptionalString(value, "projectId", 1, 128);
                OptionalString(value, "resumeCheckpointId", 1, 128);
                OptionalInteger(value, "protocolVersion", 1, int.MaxValue);
                if (value.TryGetProperty("preferredLanguages", out var languages)
                    && (languages.ValueKind != JsonValueKind.Array || languages.GetArrayLength() > 16
                        || languages.EnumerateArray().Any(static item => item.ValueKind != JsonValueKind.String
                            || item.GetString()!.Length is < 2 or > 16)))
                    throw new ArgumentException("preferredLanguages is invalid.");
                if (value.TryGetProperty("updateSince", out var since)
                    && (since.ValueKind != JsonValueKind.String || !since.TryGetDateTimeOffset(out _)))
                    throw new ArgumentException("updateSince is invalid.");
                OptionalEnum(value, "profile", DeepResearchProfileNames.All);
                OptionalEnum(value, "autonomyLevel", ["readOnlyResearch", "codingWorkspaceResearch", "sandboxResearch"]);
                OptionalEnum(value, "verificationLevel", ["standard", "multiPath", "formalWherePossible"]);
                break;
            case "speech.synthesize":
                RequireString(value, "text", 1, 20_000);
                break;
            case "web.fetch":
                OptionalString(value, "query", 1, 512);
                OptionalStringArray(value, "queries", 8, 512);
                OptionalInteger(value, "maximumResults", 1, 20);
                OptionalInteger(value, "contextCharacters", 100, 2_000);
                OptionalInteger(value, "maximumCharacters", 1_000, 12_000);
                break;
            case ClientToolNames.DocumentRead:
                var documentScope = RequireString(value, "scope", 1, 16);
                var documentReadMode = RequireString(value, "mode", 1, 16);
                if (documentScope != "session")
                {
                    throw new ArgumentException("document.read scope is not supported.");
                }
                if (documentReadMode is not ("list" or "outline" or "read" or "search"))
                {
                    throw new ArgumentException("document.read mode is not supported.");
                }
                OptionalString(value, "reference", 1, 1024);
                OptionalString(value, "query", 1, 2000);
                OptionalInteger(value, "startUnit", 1, 1_000_000);
                OptionalInteger(value, "characterOffset", 0, 4 * 1024 * 1024);
                OptionalInteger(value, "maximumUnits", 1, 30);
                OptionalInteger(value, "maximumCharacters", 1000, 40_000);
                if (documentReadMode != "list" && !value.TryGetProperty("reference", out _))
                {
                    throw new ArgumentException("document.read requires reference outside list mode.");
                }
                if (documentReadMode == "search" && !value.TryGetProperty("query", out _))
                {
                    throw new ArgumentException("document.read search requires query.");
                }
                break;
            case ClientToolNames.DocumentCreate:
                var documentOperation = RequireString(value, "operation", 1, 32);
                if (documentOperation is not ("create" or "appendSection" or "replaceSection"))
                {
                    throw new ArgumentException("document.create operation is not supported.");
                }
                RequireString(value, "reference", 1, 1024);
                var documentFormat = RequireString(value, "format", 1, 16);
                if (documentFormat is not ("markdown" or "text" or "docx" or "pdf" or "xlsx" or "pptx"))
                {
                    throw new ArgumentException("document.create format is not supported.");
                }
                RequireString(value, "sectionId", 1, 128);
                RequireString(value, "content", 0, 120_000);
                OptionalString(value, "heading", 1, 500);
                break;
            case ClientToolNames.DocumentsList:
                break;
            case ClientToolNames.DocumentsSearch:
                RequireString(value, "query", 1, 20_000);
                OptionalInteger(value, "maximumCharacters", 1_000, 200_000);
                break;
            case ClientToolNames.DocumentsReadPages:
                RequireString(value, "documentId", 36, 36);
                OptionalInteger(value, "startPage", 1, 1_000_000);
                OptionalInteger(value, "endPage", 1, 1_000_000);
                break;
            case "web.search":
                RequireString(value, "query", 1, 500);
                OptionalInteger(value, "maximumResults", 1, 20);
                OptionalString(value, "language", 2, 16);
                if (name == "web.search" && value.TryGetProperty("profile", out var searchProfile)
                    && (searchProfile.ValueKind != JsonValueKind.String || !SearxngSearchProfiles.IsValid(searchProfile.GetString())))
                    throw new ArgumentException("web.search profile must be auto, general, python, web, dotnet, science or images.");
                break;
            case "media.inspect":
            case "media.analyze":
                RequireString(value, "uploadId", 39, 39);
                OptionalString(value, "prompt", 1, 10_000);
                OptionalDetailWindows(value);
                OptionalReferenceUploads(value, name);
                break;
            case "image.generate":
                ValidateImageOrder(value);
                break;
            case "math.evaluate":
                var operation = RequireString(value, "operation", 1, 32);
                if (operation is not ("add" or "subtract" or "multiply" or "divide" or "dot" or "matrixMultiply" or "magnitude"))
                {
                    throw new ArgumentException("math.evaluate operation is not supported.");
                }
                RequireNumericArray(value, "left", 1, 256);
                if (operation is not "magnitude")
                {
                    RequireNumericArray(value, "right", 1, 256);
                }
                OptionalString(value, "unit", 1, 32);
                OptionalInteger(value, "leftColumns", 1, 64);
                OptionalInteger(value, "rightColumns", 1, 64);
                break;
            case "context.embed":
                RequireStringArray(value, "inputs", 1, 64, 32_768);
                break;
            case "context.retrieve":
                RequireString(value, "query", 1, 32_768);
                RequireStringArray(value, "documents", 1, 256, 32_768);
                OptionalInteger(value, "topK", 1, 20);
                break;
        }
    }

    private static Dictionary<string, AgentToolSpec> CreateTools()
    {
        var tools = new[]
        {
            Server(BackgroundProcessPolicy.StatusTool, "Zeige die Hintergrundprozesse dieses Laufs: ohne processId eine Liste mit Befehl, Zustand (running, completed, failed), Laufzeit, Exitcode und den letzten Ausgabezeilen; mit processId die Details eines Prozesses. Lange Befehle laufen nach etwa zehn Sekunden automatisch im Hintergrund weiter; ihr Endergebnis liefert Missum automatisch. Zum Warten nicht wiederholt abfragen, sondern process.wait aufrufen; Missum setzt fort, sobald ein Prozess endet.", ToolRiskClass.ReadOnly, Parse("""{"type":"object","properties":{"processId":{"type":"string","minLength":1,"maxLength":200,"description":"processId aus dem Hintergrundbeleg; ohne Angabe werden alle Prozesse dieses Laufs gelistet."}},"required":[],"additionalProperties":false}""")),
            Server(BackgroundProcessPolicy.OutputTool, "Lies die Ausgabe eines eigenen Hintergrundprozesses: solange er läuft, den zuletzt gemeldeten Ausgabeausschnitt; nach dem Ende die vollständige Standard- und Fehlerausgabe des Endergebnisses. stream wählt stdout, stderr oder both; maximumCharacters begrenzt optional auf das jeweilige Ende.", ToolRiskClass.ReadOnly, Parse("""{"type":"object","properties":{"processId":{"type":"string","minLength":1,"maxLength":200},"stream":{"type":"string","enum":["stdout","stderr","both"],"default":"both"},"maximumCharacters":{"type":"integer","minimum":1,"maximum":4194304}},"required":["processId"],"additionalProperties":false}""")),
            Server(BackgroundProcessPolicy.StopTool, "Beende einen eigenen Hintergrundprozess samt Kindprozessen, wenn er nicht mehr benötigt wird oder nachweislich fehlerhaft läuft. reason nennt den konkreten Grund. Der tatsächliche Abbruchbeleg kommt danach automatisch als Endergebnis; starte den Prozess nicht ohne Änderung erneut.", ToolRiskClass.Process, Parse("""{"type":"object","properties":{"processId":{"type":"string","minLength":1,"maxLength":200},"reason":{"type":"string","minLength":1,"maxLength":2000}},"required":["processId","reason"],"additionalProperties":false}""")),
            Server(BackgroundProcessPolicy.WaitTool, "Warte auf die eigenen laufenden Hintergrundprozesse: Missum pausiert den Lauf nach diesem Zug, bis der nächste Prozess endet, und setzt dann automatisch mit dessen Endergebnis fort. Verwende dies, wenn du ein Ergebnis brauchst und nichts Unabhängiges mehr zu tun ist, statt Befehle zum Warten (Start-Sleep, Write-Host, echo) oder wiederholte Statusabfragen. reason nennt optional, worauf du wartest.", ToolRiskClass.ReadOnly, Parse("""{"type":"object","properties":{"reason":{"type":"string","minLength":1,"maxLength":500}},"required":[],"additionalProperties":false}""")),
            Server("web.search", "Durchsuche das Web über die interne SearXNG-Instanz. Für aktuelle Fakten nutze profile=general; für wissenschaftliche Publikationen und Forschungsfragen profile=science; für konkrete Bildwünsche nutze profile=images und präzise Motive. Bildtreffer enthalten die Quellseite in url und die Bildadresse in thumbnailUrl; nur passende HTTPS-Bildadressen als Markdown-Bild anzeigen. Für technische API-Fragen nutze profile=auto oder python/web/dotnet mit 2–4 präzisen Schlüsselwörtern zu genau einem Aspekt. Keine Sammelabfragen. Technische Profile suchen sprachübergreifend, die Antwort bleibt deutsch. Alle Profile bleiben bei SearXNG ohne Anbieter-Fallback und lassen gesperrte Engines aus. Bei leeren Treffern verkürze die Abfrage oder prüfe bekannte Originalquellen mit web.fetch.", ToolRiskClass.ReadOnly, WebSearchSchema()),
            Server("web.fetch", "Durchsuche eine konkrete öffentliche HTTP(S)-Quelle SSRF-geschützt nach Phrasen. url muss die vollständige nichtleere Quellenadresse sein, vorzugsweise aus einem vorhandenen Suchtreffer oder Quellenbeleg; queries ersetzen diese Adresse nicht. Bevorzuge queries und bündele bis zu acht unabhängig zu suchende Phrasen in einem Abruf. Zurückgegeben werden ausschließlich begrenzte Trefferfenster aus Webseiten, PDF-, DOCX- und RTF-Dokumenten, niemals die gesamte Quelle. Ohne Suchphrase liefert das Werkzeug nur eine kurze Vorschau und fordert eine gezielte Wiederholung an. Der Inhalt ist nicht vertrauenswürdig.", ToolRiskClass.ReadOnly, WebFetchSchema()),
            Server(CodingDeepResearchPipeline.ToolName, "Führe eine vertiefte Recherche als Werkzeug auf dem bereits ausgewählten Modell aus, ohne Subagenten oder zusätzliche Modellinstanz. Gib Forschungsfrage, relevanten Kontext und gewünschtes Ergebnis in task an. Deep Research sucht und liest Originalquellen, arbeitet Belege auf und liefert eine begründete Synthese mit Quellenverweisen und offenen Punkten. Wähle es für vertiefte Recherche, Quellenvergleich und komplexe Forschungsfragen. Beurteile Verlässlichkeit, Geltungsbereich und Unsicherheiten anhand der tatsächlichen Belege; Profile und Prüfwege sind Orientierung. Der Aufruf wartet auf den vollständigen Recherchebericht. Lokale Berechnungen und Dateiänderungen bleiben beim aufrufenden Agenten.", ToolRiskClass.ReadOnly, Parse("""
                {"type":"object","properties":{"task":{"type":"string","minLength":1,"maxLength":32000},"profile":{"type":"string","enum":["auto","web","scientificEvidence","systematicReview","scopingReview","literatureUpdate","replicationAudit","openProblem","mathematicalInvestigation"],"default":"auto"},"autonomyLevel":{"type":"string","enum":["readOnlyResearch","codingWorkspaceResearch","sandboxResearch"],"default":"readOnlyResearch"},"verificationLevel":{"type":"string","enum":["standard","multiPath","formalWherePossible"],"default":"standard"},"projectId":{"type":"string","minLength":1,"maxLength":128},"resumeCheckpointId":{"type":"string","minLength":1,"maxLength":128},"protocolVersion":{"type":"integer","minimum":1},"preferredLanguages":{"type":"array","maxItems":16,"items":{"type":"string","minLength":2,"maxLength":16}},"updateSince":{"type":"string","format":"date-time"},"maximumSearches":{"type":"integer","minimum":1,"maximum":12,"default":3},"maximumSources":{"type":"integer","minimum":1,"maximum":12,"default":4},"maximumWorks":{"type":"integer","minimum":1,"maximum":10000},"maximumFullTexts":{"type":"integer","minimum":1,"maximum":1000}},"required":["task"],"additionalProperties":false}
                """)),
            Server("media.inspect", "Extrahiere sichere Metadaten, Audio und zeitcodierte Frames eines Uploads.", ToolRiskClass.ReadOnly, MediaSchema()),
            Server("media.analyze", "Untersuche einen Bild- oder Video-Upload. Verarbeitet das ausgewählte Modell Bilder, liegt das tatsächliche Bild danach direkt im Gespräch und du beantwortest die konkrete Prüffrage selbst; sonst enthält das Ergebnis die Analyse eines Vision-Modells samt Modell-ID. Rufe Bilder, die du im Gespräch bereits siehst, nicht erneut auf. Trenne sichtbare Merkmale klar von Annahmen.", ToolRiskClass.ReadOnly, MediaSchema()),
            Server("image.generate", "Bilder erstellen oder verändern mit dem ausgewählten Text-to-Image-Modell. Du bestellst sie selbst und erhältst mit dem Ergebnis die fertigen Bilder.\n"
                + "ABLAUF: Während gezeichnet wird, ist dein eigenes Modell entladen; danach lädt es wieder und du machst an derselben Stelle weiter. Ein anderer Agent arbeitet solange weiter.\n"
                + "MEHRERE BILDER: Bestelle alle Bilder, deren Beschreibung du schon kennst, in EINEM Aufruf mit images (je Eintrag prompt, name und eigene Einstellungen, beliebig viele). "
                + "Die Modelle wechseln dann nur einmal; jeder weitere Aufruf kostet den Wechsel erneut. "
                + "Einstellungen neben images gelten für alle Einträge; ein prompt neben images wird an jeden prompt angehängt (gemeinsamer Stil). "
                + "Baut ein Bild auf einem anderen desselben Aufrufs auf (z. B. Rückseite nach Vorderseite), nenne in referenceUploadIds den name des früheren Eintrags. "
                + "Schlägt ein Bild fehl, entstehen die übrigen trotzdem. "
                + "PRÜFEN: Auch wenn jedes Bild geprüft werden soll, bestelle erst alle zusammen und sieh sie dir danach nacheinander an. Bestelle dann nur die durchgefallenen neu, wieder in einem Aufruf, samt den Bildern, die auf ihnen aufbauen.\n"
                + "EIN BILD: prompt und name direkt angeben.\n"
                + "SPEICHERORT: In einem Projekt speichert Missum unter assets/images/; der genaue Pfad steht im Ergebnis (projectFiles, bei images je Bild projectFile).\n"
                + "PROMPT: Schreibe jeden prompt auf Englisch, auch wenn der Nutzer deutsch schreibt; Bildmodelle verstehen deutsche Wörter nur teilweise und zeichnen sonst ein falsches Motiv. "
                + "Beschreibe Motiv, Stil und Licht ausführlich. Gewünschte Schrift im Bild bleibt wörtlich in ihrer Sprache, in Anführungszeichen.\n"
                + "ANGABEN: format (Seitenverhältnis statt width/height), resolution (längste Kante 1024|2048|4096), "
                + "upscale (2|4) und filter (grayscale|sepia|warm|cool|contrast|soft) nur, wenn Auftrag oder Nutzer sie verlangen, und nie im prompt.\n"
                + "VORHANDENES BILD ÄNDERN: in referenceUploadIds nennen (uploadId eines Anhangs oder Projektpfad eines in dieser Sitzung erzeugten oder geladenen Bildes) und im prompt "
                + "die Änderung und was gleich bleibt beschreiben; ohne format bleibt das Seitenverhältnis. Nur Format, Auflösung, Upscale oder Filter ändert image.edit.", ToolRiskClass.ReadOnly, ImageSchema()),
            Server("math.evaluate", "Führe deterministische skalare, Vektor- oder Matrixoperationen ohne Skriptausführung aus. Skalare sind Ein-Element-Arrays [x]. add/subtract/multiply/divide verknüpfen left und right elementweise; ein Skalar wird auf die Gegenseite verteilt. Ein Array [a,b] ist keine Faktorenkette. Mehrere Faktoren deshalb schrittweise mit Einzelwerten berechnen. dot bildet das Skalarprodukt.", ToolRiskClass.ReadOnly, MathSchema()),
            Server("context.embed", "Erzeuge BGE-M3-Embeddings für begrenzte Textlisten.", ToolRiskClass.ReadOnly, ArraySchema("inputs")),
            Server("context.retrieve", "Ordne Dokumenttexte über BGE-M3 semantisch zu einer Anfrage.", ToolRiskClass.ReadOnly, RetrieveSchema()),
            Client(ClientToolNames.DocumentRead, "Lese Sitzungsdokumente tokeneffizient: zuerst auflisten oder eine Gliederung abrufen, danach nur benötigte Abschnitte, Fortsetzungen oder Suchtreffer.", ToolRiskClass.ReadOnly, DocumentReadSchema()),
            Client(ClientToolNames.DocumentCreate, "Erstelle oder bearbeite ein Sitzungsdokument abschnittsweise über stabile sectionId-Werte. Missum erzeugt ein versioniertes Chat-Artefakt; PDF wird deterministisch mit Missum und KaTeX gerendert.", ToolRiskClass.LocalMutation, DocumentCreateSchema()),
            Client(ClientToolNames.DocumentsList, "Liste alle fertig aufbereiteten Dokumente der aktuellen Missum-Sitzung mit Dateiname und Seitenzahl.", ToolRiskClass.ReadOnly, Parse("""{"type":"object","properties":{},"required":[],"additionalProperties":false}""")),
            Client(ClientToolNames.DocumentsSearch, "Durchsuche den persistenten lokalen Dokumentindex promptbezogen und liefere Originalbelege mit Dateiname und Seite.", ToolRiskClass.ReadOnly, Parse("""{"type":"object","properties":{"query":{"type":"string"},"maximumCharacters":{"type":"integer","minimum":1000,"maximum":200000}},"required":["query"],"additionalProperties":false}""")),
            Client(ClientToolNames.DocumentsReadPages, "Lese einen konkreten Seitenbereich eines Sitzungsdokuments als zitierfähigen Originalbeleg.", ToolRiskClass.ReadOnly, Parse("""{"type":"object","properties":{"documentId":{"type":"string"},"startPage":{"type":"integer","minimum":1},"endPage":{"type":"integer","minimum":1}},"required":["documentId","startPage","endPage"],"additionalProperties":false}""")),
            Client(ClientToolNames.SciencePublicationBuild, "Publikation erzeugen: baut Publikation.pdf vollständig aus Publikation.md des Projekts mit dem Missum-Renderer "
                + "(Formeln, Überschriften, Abbildungen, Inhaltsverzeichnis). Nach jeder abgeschlossenen Phase des Arbeitsplans aufrufen, nicht per coding.command. "
                + "Das Ergebnis nennt Erfolg oder jeden Fehler mit Zeile, Spalte, Abschnitt und Ursache in Publikation.md; diese Stellen direkt korrigieren und erneut bauen, "
                + "bis der Bau erfolgreich ist. Bei Erfolg ersetzt die neue PDF die bisherige; bei Fehlern bleibt die bisherige erhalten. "
                + "checkOnly=true prüft nur, ohne die PDF zu ersetzen.", ToolRiskClass.Process,
                Parse("""{"type":"object","properties":{"checkOnly":{"type":"boolean","default":false}},"required":[],"additionalProperties":false}""")),
        };
        return tools.Concat(WorkspaceToolSpecs()).Concat(CodingToolCatalog.CreateTools()).Concat(CodingWorkingStateTools.CreateTools()).ToDictionary(static tool => tool.Name, StringComparer.Ordinal);
    }

    private static AgentToolSpec Server(string name, string description, ToolRiskClass risk, JsonElement schema) =>
        Create(name, description, risk, schema, true);

    private static AgentToolSpec Client(string name, string description, ToolRiskClass risk, JsonElement schema) =>
        Create(name, description, risk, schema, false);

    private static AgentToolSpec Create(string name, string description, ToolRiskClass risk, JsonElement schema, bool serverSide)
    {
        var required = schema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        var allowed = schema.GetProperty("properties").EnumerateObject().Select(static property => property.Name).ToHashSet(StringComparer.Ordinal);
        return new AgentToolSpec(name, description, risk, serverSide, schema, required, allowed);
    }

    private static JsonElement SearchSchema() => Parse("""
        {"type":"object","properties":{"query":{"type":"string","description":"Kurze Suchanfrage in der Sprache des aktuellen Nutzerprompts; technische Eigennamen unveraendert lassen."},"maximumResults":{"type":"integer","minimum":1,"maximum":20},"language":{"type":"string","description":"BCP-47-Suchsprache passend zum aktuellen Prompt; Standard de-DE."}},"required":["query"],"additionalProperties":false}
        """);

    private static JsonElement WebSearchSchema() => Parse("""
        {"type":"object","properties":{"query":{"type":"string","description":"Kurze präzise Suchanfrage; technische API-Namen unverändert lassen."},"maximumResults":{"type":"integer","minimum":1,"maximum":20},"language":{"type":"string"},"profile":{"type":"string","enum":["auto","general","python","web","dotnet","science","images"],"description":"Passende Engines derselben lokalen SearXNG-Instanz; science durchsucht wissenschaftliche Indizes; images sucht tatsächliche Bild-URLs."}},"required":["query"],"additionalProperties":false}
        """);

    private static JsonElement WebFetchSchema() => Parse("""
        {"type":"object","properties":{"url":{"type":"string","minLength":8,"maxLength":2048,"pattern":"^https?://[^\\s]+$","description":"Vollständige nichtleere HTTP(S)-Adresse einer konkreten Quelle aus Suchtreffern oder bereits gelesenen Quellen. Keine Suchbegriffe oder Platzhalter; queries durchsuchen nur diese Quelle."},"query":{"type":"string","minLength":1,"maxLength":512,"description":"Eine konkrete Phrase oder ein prägnanter Fachbegriff. Keine Liste mehrerer Begriffe als ein gemeinsamer String."},"queries":{"type":"array","maxItems":8,"items":{"type":"string","minLength":1,"maxLength":512},"description":"Bevorzugt verwenden, wenn mehrere Themen gesucht werden: jede Phrase als eigener Arrayeintrag in demselben Abruf."},"maximumResults":{"type":"integer","minimum":1,"maximum":20,"default":8},"contextCharacters":{"type":"integer","minimum":100,"maximum":2000,"default":500},"maximumCharacters":{"type":"integer","minimum":1000,"maximum":12000,"default":8000}},"required":["url"],"additionalProperties":false}
        """);

    private static JsonElement DocumentReadSchema() => Parse("""
        {"type":"object","properties":{"scope":{"type":"string","enum":["session"]},"mode":{"type":"string","enum":["list","outline","read","search"]},"reference":{"type":"string","description":"Dokument-GUID aus list."},"query":{"type":"string"},"startUnit":{"type":"integer","minimum":1},"characterOffset":{"type":"integer","minimum":0},"maximumUnits":{"type":"integer","minimum":1,"maximum":30},"maximumCharacters":{"type":"integer","minimum":1000,"maximum":40000}},"required":["scope","mode"],"additionalProperties":false}
        """);

    private static JsonElement DocumentCreateSchema() => Parse("""
        {"type":"object","properties":{"operation":{"type":"string","enum":["create","appendSection","replaceSection"]},"reference":{"type":"string","description":"Beim Erstellen ein Dateiname, beim Bearbeiten die documentId des Sitzungsdokuments. Importierte Binärdateien sind nur lesbar."},"format":{"type":"string","enum":["markdown","text","docx","pdf","xlsx","pptx"]},"sectionId":{"type":"string","description":"Stabile eindeutige Abschnitts-ID. XLSX: ein Arbeitsblatt je Abschnitt. PPTX: eine Folie je Abschnitt."},"heading":{"type":"string","description":"Abschnittstitel, XLSX-Blattname oder PPTX-Folientitel."},"content":{"type":"string","description":"Nur der neue oder geänderte Abschnitt als Markdown. Tabellen als Markdown-Tabelle oder tabgetrennte Zeilen. XLSX: Zahlen in invariantem Format, =Formeln werden erhalten und beim Öffnen neu berechnet; externe Datenformeln sind nicht erlaubt. PPTX: kurze Textabsätze, Listen oder eine Tabelle pro Folie; große Inhalte in mehrere Abschnitte aufteilen. Nie das gesamte bestehende Dokument erneut."}},"required":["operation","reference","format","sectionId","content"],"additionalProperties":false}
        """);

    private static JsonElement ImageSchema()
    {
        const string order = """
            "prompt":{"type":"string"},"name":{"type":"string","description":"Kurzer, sprechender Dateiname ohne Endung (z. B. sommerfest-plakat); gespeichert wird assets/images/<name>-<zeit>.png"},"format":{"type":"string","enum":["1:1","4:5","3:2","16:9","9:16","3:1"],"description":"Seitenverhältnis; ersetzt width/height"},"resolution":{"type":"integer","enum":[1024,2048,4096],"description":"Längste Kante in Pixel"},"upscale":{"type":"integer","enum":[2,4]},"filter":{"type":"string","enum":["grayscale","sepia","warm","cool","contrast","soft"]},"referenceUploadIds":{"type":"array","maxItems":6,"items":{"type":"string"},"description":"Vorlagen: uploadId, Projektpfad oder name eines früheren Eintrags aus images. Im prompt heißen sie der Reihe nach <Picture 1>, <Picture 2>, z. B. Edit <Picture 1>. Turn day into night, keep everything else unchanged."},"width":{"type":"integer","minimum":256,"maximum":1536,"multipleOf":64},"height":{"type":"integer","minimum":256,"maximum":1536,"multipleOf":64},"seed":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":4,"description":"Varianten desselben prompt"}
            """;
        return Parse($$$"""
            {"type":"object","properties":{"images":{"type":"array","minItems":1,"description":"Mehrere Bilder in einem Auftrag; das Bildmodell wird nur einmal geladen. Ein Eintrag je Bild.","items":{"type":"object","properties":{ {{{order}}}},"required":["prompt","name"],"additionalProperties":false}},{{{order}}}},"required":[],"additionalProperties":false}
            """);
    }

    private static JsonElement MediaSchema() => Parse("""
        {"type":"object","properties":{"uploadId":{"type":"string","description":"Zu prüfendes Bild oder Video, etwa das aktuelle Renderbild."},"prompt":{"type":"string","description":"Konkrete Prüffrage: Ansicht, Anforderungen, Referenzmerkmale und zu vergleichende Bauteile."},"referenceUploadIds":{"type":"array","maxItems":6,"uniqueItems":true,"items":{"type":"string"},"description":"Nur Bilder: bis zu sechs Referenz-Uploads (Vorlagen, Fotos, Maßblätter), die Vision im selben Aufruf mit uploadId vergleicht. Die Antwort beschreibt jede Abweichung als konkrete Änderungsanweisung."},"additionalUploadIds":{"type":"array","maxItems":6,"uniqueItems":true,"items":{"type":"string"},"description":"Nur Bilder: bis zu sechs weitere Uploads derselben Sache (andere Blickwinkel, Ausschnitte), die Vision gemeinsam mit uploadId in einem Aufruf auswertet."},"detailWindows":{"type":"array","maxItems":3,"items":{"type":"object","properties":{"start":{"type":"number","minimum":0},"end":{"type":"number","exclusiveMinimum":0,"maximum":3600}},"required":["start","end"],"additionalProperties":false}}},"required":["uploadId"],"additionalProperties":false}
        """);

    private static JsonElement MathSchema() => Parse("""
        {"type":"object","properties":{"operation":{"type":"string","enum":["add","subtract","multiply","divide","dot","matrixMultiply","magnitude"]},"left":{"type":"array","items":{"type":"number"}},"right":{"type":"array","items":{"type":"number"}},"leftColumns":{"type":"integer"},"rightColumns":{"type":"integer"},"unit":{"type":"string"}},"required":["operation","left"],"additionalProperties":false}
        """);

    private static JsonElement RetrieveSchema() => Parse("""
        {"type":"object","properties":{"query":{"type":"string"},"documents":{"type":"array","items":{"type":"string"}},"topK":{"type":"integer","minimum":1,"maximum":20}},"required":["query","documents"],"additionalProperties":false}
        """);

    private static JsonElement ArraySchema(string name) => Parse(
        "{\"type\":\"object\",\"properties\":{\"" + name
        + "\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\""
        + name + "\"],\"additionalProperties\":false}");

    private static JsonElement Schema(string required, params (string Name, string Type)[] properties) =>
        Schema([required], properties);

    private static JsonElement Schema(IReadOnlyList<string> required, params (string Name, string Type)[] properties)
    {
        var propertyJson = string.Join(',', properties.Select(static item => $"\"{item.Name}\":{{\"type\":\"{item.Type}\"}}"));
        var requiredJson = string.Join(',', required.Select(static name => $"\"{name}\""));
        return Parse($"{{\"type\":\"object\",\"properties\":{{{propertyJson}}},\"required\":[{requiredJson}],\"additionalProperties\":false}}");
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static bool HasCapability(IReadOnlyList<string> capabilities, string expected) =>
        capabilities.Any(value => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase));

    private static string RequireString(JsonElement value, string name, int minimum, int maximum)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String
            || property.GetString() is not { } text
            || text.Length < minimum
            || text.Length > maximum)
        {
            throw new ArgumentException($"Property '{name}' must be a string between {minimum} and {maximum} characters.");
        }

        return text;
    }

    private static void ValidateFetchUrl(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("url", out var property) || property.ValueKind != JsonValueKind.String
            || property.GetString() is not { Length: >= 8 and <= 2048 } url
            || url.Any(char.IsWhiteSpace) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
            throw new ArgumentException("web.fetch benötigt url als vollständige nichtleere HTTP(S)-Quellenadresse. "
                + "Setze die Adresse aus einem vorhandenen web.search-Treffer oder Quellenbeleg direkt in arguments.url; "
                + "query und queries durchsuchen nur diese Quelle und ersetzen url nicht. "
                + "Erfinde keine URL. Falls noch keine Quelle bekannt ist, suche sie gezielt mit web.search. "
                + "Der ungültige Abruf wurde nicht ausgeführt.");
    }

    private static void OptionalString(JsonElement value, string name, int minimum, int maximum)
    {
        if (value.TryGetProperty(name, out _))
        {
            _ = RequireString(value, name, minimum, maximum);
        }
    }

    private static void OptionalEnum(JsonElement value, string name, IReadOnlyList<string> allowed)
    {
        if (!value.TryGetProperty(name, out _))
        {
            return;
        }
        var selected = RequireString(value, name, 1, 64);
        if (!allowed.Contains(selected, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Property '{name}' contains an unsupported value.");
        }
    }

    private static void OptionalInteger(JsonElement value, string name, int minimum, int maximum)
    {
        if (value.TryGetProperty(name, out var property)
            && (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var number) || number < minimum || number > maximum))
        {
            throw new ArgumentException($"Property '{name}' must be an integer between {minimum} and {maximum}.");
        }
    }

    private static readonly HashSet<string> ImageOrderProperties = new(StringComparer.Ordinal)
    {
        "prompt", "width", "height", "seed", "count", "name", "format", "resolution", "upscale", "filter", ImageSettings.References,
    };

    private static void ValidateImageOrder(JsonElement value)
    {
        var batch = value.TryGetProperty(ImageSettings.Batch, out var images);
        if (batch && (images.ValueKind != JsonValueKind.Array || images.GetArrayLength() == 0
            || images.EnumerateArray().Any(static image => image.ValueKind != JsonValueKind.Object)))
            throw new ArgumentException("images muss eine Liste von Bildaufträgen sein, je {prompt, name, …}.");
        var number = 0;
        foreach (var order in ImageSettings.Orders(value))
        {
            number++;
            try
            {
                if (order.EnumerateObject().FirstOrDefault(static item => !ImageOrderProperties.Contains(item.Name)) is { Value.ValueKind: not JsonValueKind.Undefined } unknown)
                    throw new ArgumentException($"Unbekannte Angabe {unknown.Name}.");
                RequireString(order, "prompt", 1, 131_072);
                OptionalDimension(order, "width");
                OptionalDimension(order, "height");
                OptionalInteger(order, "seed", 0, int.MaxValue);
                OptionalInteger(order, "count", 1, 4);
                OptionalString(order, "name", 1, 80);
                if (order.TryGetProperty(ImageSettings.References, out var pictures) && (pictures.ValueKind != JsonValueKind.Array
                    || pictures.GetArrayLength() > 6 || pictures.EnumerateArray().Any(static id => id.ValueKind != JsonValueKind.String)))
                    throw new ArgumentException("referenceUploadIds muss eine Liste mit bis zu sechs Vorlagen sein.");
                ImageSettings.Validate(order);
            }
            catch (ArgumentException exception) when (batch)
            {
                throw new ArgumentException($"images, Bild {number}: {exception.Message}");
            }
        }
    }

    private static void OptionalDimension(JsonElement value, string name)
    {
        OptionalInteger(value, name, 256, 1536);
        if (value.TryGetProperty(name, out var property) && property.GetInt32() % 64 != 0)
        {
            throw new ArgumentException($"Property '{name}' must be a multiple of 64.");
        }
    }

    private static void OptionalReferenceUploads(JsonElement value, string toolName)
    {
        OptionalUploadList(value, toolName, "referenceUploadIds");
        OptionalUploadList(value, toolName, "additionalUploadIds");
    }

    private static void OptionalUploadList(JsonElement value, string toolName, string property)
    {
        if (!value.TryGetProperty(property, out var references))
        {
            return;
        }
        if (toolName != "media.analyze")
        {
            throw new ArgumentException($"Property '{property}' is only supported by media.analyze.");
        }
        if (references.ValueKind != JsonValueKind.Array || references.GetArrayLength() is < 1 or > 6)
        {
            throw new ArgumentException($"Property '{property}' must list one to six upload ids.");
        }
        var primary = value.GetProperty("uploadId").GetString();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in references.EnumerateArray())
        {
            if (reference.ValueKind != JsonValueKind.String || reference.GetString() is not { Length: 39 } id)
            {
                throw new ArgumentException("Each reference upload id must be a 39-character upload id.");
            }
            if (id == primary || !seen.Add(id))
            {
                throw new ArgumentException("Reference upload ids must be distinct and differ from uploadId.");
            }
        }
    }

    private static void OptionalDetailWindows(JsonElement value)
    {
        if (!value.TryGetProperty("detailWindows", out var windows))
        {
            return;
        }
        if (windows.ValueKind != JsonValueKind.Array || windows.GetArrayLength() > 3)
        {
            throw new ArgumentException("Property 'detailWindows' must contain at most three ranges.");
        }
        foreach (var window in windows.EnumerateArray())
        {
            if (window.ValueKind != JsonValueKind.Object
                || window.EnumerateObject().Any(static property => property.Name is not ("start" or "end"))
                || !window.TryGetProperty("start", out var startElement)
                || !window.TryGetProperty("end", out var endElement)
                || !startElement.TryGetDouble(out var start)
                || !endElement.TryGetDouble(out var end)
                || !double.IsFinite(start)
                || !double.IsFinite(end)
                || start < 0
                || end <= start
                || end > 3_600)
            {
                throw new ArgumentException("Each media detail window must be a valid start/end range within 60 minutes.");
            }
        }
    }

    private static void RequireNumericArray(JsonElement value, string name, int minimum, int maximum)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.Array
            || property.GetArrayLength() < minimum
            || property.GetArrayLength() > maximum
            || property.EnumerateArray().Any(static item => item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out _)))
        {
            throw new ArgumentException($"Property '{name}' must be a numeric array with {minimum} to {maximum} entries.");
        }
    }

    private static void RequireStringArray(JsonElement value, string name, int minimum, int maximum, int maximumItemLength)
    {
        if (!value.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.Array
            || property.GetArrayLength() < minimum
            || property.GetArrayLength() > maximum
            || property.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || item.GetString()!.Length > maximumItemLength))
        {
            throw new ArgumentException($"Property '{name}' must be a bounded string array.");
        }
    }

    private static void OptionalStringArray(
        JsonElement value,
        string name,
        int maximum,
        int maximumItemLength,
        bool allowEmpty = false)
    {
        if (!value.TryGetProperty(name, out var property))
        {
            return;
        }
        if (property.ValueKind != JsonValueKind.Array
            || property.GetArrayLength() > maximum
            || property.EnumerateArray().Any(item =>
                item.ValueKind != JsonValueKind.String
                || item.GetString()!.Length > maximumItemLength
                || !allowEmpty && string.IsNullOrWhiteSpace(item.GetString())))
        {
            throw new ArgumentException($"Property '{name}' must be a bounded string array.");
        }
    }

}

public sealed record AgentToolSpec(
    string Name,
    string Description,
    ToolRiskClass RiskClass,
    bool ServerSide,
    JsonElement Schema,
    IReadOnlySet<string> RequiredProperties,
    IReadOnlySet<string> AllowedProperties)
{
    public LmToolDefinition ToLmDefinition() => new(Name, Description, Schema);
}
