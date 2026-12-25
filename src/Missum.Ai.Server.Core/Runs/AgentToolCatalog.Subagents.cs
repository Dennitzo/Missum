using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class AgentToolCatalog
{
    private const string AccessDescription =
        "Ohne access arbeitet er wie du (edit): Dateien lesen, anlegen und ändern sowie Builds, Tests und Befehle ausführen. "
        + "Nenne ihm die Pfade, die er anlegen oder ändern darf, und bearbeite sie währenddessen nicht; das ist eine Anweisung, keine technische Sperre. "
        + "Auch ein Prüfer, der eigene Skripte ablegen soll, braucht edit. "
        + "Setze access nur, wenn er bewusst keine Dateien anlegen oder ändern soll: read = nur ansehen und analysieren; "
        + "read+run = zusätzlich Builds, Tests und Befehle (Befehle können Dateien verändern). ";

    private static readonly AgentToolSpec WaitTool = Server(SubagentToolNames.Wait,
        "Wartet auf einen eigenen Subagenten und liefert sein Ergebnis samt Dateien und Werkzeugbelegen. "
        + "Ausgeführte Arbeit übernimmst du, ohne sie erneut auszuführen; Befunde aus Prüfungen, Analysen und Fehlersuchen bewertest du kritisch und setzt zutreffende um. "
        + "Bei status=running erneut mit derselben runId aufrufen. Bei einem Fehler bearbeite nur die ausdrücklich offenen Punkte.",
        ToolRiskClass.ReadOnly, Parse("""{"type":"object","properties":{"runId":{"type":"string","minLength":1,"maxLength":128}},"required":["runId"],"additionalProperties":false}"""));

    /// <summary>
    /// True when the client can show subagents and this is a main run. The offer never depends on the GPUs: where a
    /// subagent works is decided when it starts, and the tool result tells it.
    /// </summary>
    internal static bool OffersSubagents(RunRequest request) => request.Subagent is null
        && request.ConversationProfile != ConversationProfile.ContextPreparation
        && HasCapability(request.ClientCapabilities ?? [], "subagents");

    /// <summary>The relation of a subagent with its own session and access level; null for main runs and inline agents.</summary>
    internal static SubagentRunContext? IndependentSubagent(RunRequest request) =>
        request.Subagent is { } relation && !InlineAgentCatalog.IsInline(relation) ? relation : null;

    /// <summary>
    /// The tools that start agents in this run: the same two for every chat whose client can show subagents. Another
    /// client gets agent.run, if it brings the tools of an agent.
    /// </summary>
    private static AgentToolSpec[] AgentTools(RunRequest request, IReadOnlyList<InlineAgentDefinition> inlineAgents) =>
        OffersSubagents(request) ? [CreateSpawnTool(inlineAgents), WaitTool]
        : inlineAgents.Count > 0 ? [InlineAgentCatalog.CreateRunTool(inlineAgents)] : [];

    /// <summary>
    /// subagent.spawn. The schema depends only on the agents the client brings tools for, so it stays identical in a
    /// session; the mode of a start is no part of it.
    /// </summary>
    private static AgentToolSpec CreateSpawnTool(IReadOnlyList<InlineAgentDefinition> inlineAgents)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["task"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = SubagentToolNames.MaximumTaskCharacters },
                ["agent"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray([JsonValue.Create(InlineAgents.General), .. inlineAgents.Select(static agent => (JsonNode)JsonValue.Create(agent.Id)!)]),
                    ["default"] = InlineAgents.General,
                },
                ["access"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray([.. SubagentAccess.All.Select(static access => (JsonNode)JsonValue.Create(access)!)]),
                    ["default"] = SubagentAccess.Default,
                },
                ["resumeRunId"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 128 },
            },
            ["required"] = new JsonArray("task"),
            ["additionalProperties"] = false,
        };
        return Server(SubagentToolNames.Spawn,
            "Startet einen Subagenten. Er arbeitet eigenständig in einer eigenen Sitzung und kennt dein Gespräch nicht. "
            + "Gib in task deshalb alles vollständig an: erste Zeile kurzer Titel, dann Ziel, Dateien und Pfade, bekannte Fakten, Randbedingungen und erwartetes Ergebnis. "
            + AccessDescription
            + "Der Aufruf kehrt sofort mit mode=\"parallel\" zurück: Arbeite weiter und hole das Ergebnis mit subagent.wait. "
            + "Ist nur eine Modellinstanz geladen, wartest du im Aufruf und erhältst das fertige Ergebnis mit mode=\"sequential\". "
            + "resumeRunId setzt einen abgebrochenen eigenen Subagenten mit unverändertem task, gespeichertem Kontext und bisherigem access fort; verwende danach die neue runId."
            + DescribeAgents(inlineAgents.Select(static agent => agent.Id)),
            ToolRiskClass.ReadOnly, JsonSerializer.SerializeToElement(schema));
    }

    /// <summary>What the agents with tools of their own do; empty when only the general subagent is offered.</summary>
    internal static string DescribeAgents(IEnumerable<string?> agentIds) => string.Concat(agentIds
        .Select(InlineAgentCatalog.Find).OfType<InlineAgentDefinition>()
        .Select(static agent => " agent=" + agent.Id + ": " + agent.Purpose + "; access gilt dafür nicht."));

    /// <summary>The access level of a subagent.spawn call. Without one the subagent may edit, like the main agent.</summary>
    internal static string RequestedAccess(JsonElement arguments) =>
        arguments.TryGetProperty("access", out var access) && access.ValueKind == JsonValueKind.String
            ? SubagentAccess.Effective(access.GetString()) : SubagentAccess.Default;

    /// <summary>
    /// The access level a new subagent gets. Plan mode only inspects, so its subagents always read, whatever the call
    /// names: a start is never refused for that, and the receipt tells the level.
    /// </summary>
    internal static string GrantedAccess(RunRequest parent, JsonElement arguments) =>
        parent.ConversationProfile == ConversationProfile.PlanMode ? SubagentAccess.Read : RequestedAccess(arguments);

    /// <summary>The agent of a subagent.spawn call; an ordinary subagent unless it names another one.</summary>
    internal static string RequestedAgent(JsonElement arguments) =>
        arguments.TryGetProperty("agent", out var agent) && agent.ValueKind == JsonValueKind.String
            ? agent.GetString()! : InlineAgents.General;

    /// <summary>
    /// Refusal of a call that a subagent's access level does not include, or null. The model never sees such a tool in
    /// its list; this second check covers invented calls.
    /// </summary>
    internal string? SubagentAccessRefusal(RunRequest request, string toolName)
    {
        if (IndependentSubagent(request) is not { } relation) return null;
        if (toolName is SubagentToolNames.Spawn or SubagentToolNames.Wait or InlineAgentCatalog.RunTool || InlineAgents.OwnerOf(toolName) is not null)
            return toolName + " steht nur dem Hauptagenten zur Verfügung. Bearbeite deinen Auftrag selbst und nenne im Bericht, was der Hauptagent noch veranlassen soll.";
        var riskClass = _tools.TryGetValue(toolName, out var registered) ? registered.RiskClass
            : request.ClientTools?.FirstOrDefault(tool => string.Equals(tool.Name, toolName, StringComparison.Ordinal))?.RiskClass;
        if (riskClass is not { } risk || SubagentAccess.AllowsTool(relation.Access, toolName, risk)) return null;
        var level = SubagentAccess.Effective(relation.Access);
        return "Dieser Subagent arbeitet mit access=\"" + level + "\" ("
            + (level == SubagentAccess.Read ? "nur ansehen und analysieren" : "ansehen, Builds, Tests und Befehle ausführen, aber keine Dateien bearbeiten")
            + "). " + toolName + " ist dafür nicht freigegeben und wurde nicht ausgeführt. Umgehe das nicht; "
            + "nenne den nötigen Schritt in deinem Bericht an den Hauptagenten.";
    }
}
