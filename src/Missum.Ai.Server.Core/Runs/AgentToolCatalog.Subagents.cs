using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// The subagent tools a session was evaluated with. Tool schemas open the native prompt, so a session from before the
/// independent subagents keeps its former definitions; only new tool lists get the current ones.
/// </summary>
public enum SubagentToolset
{
    /// <summary>subagent.spawn with agent and access, subagent.wait; agent.run only without the capability „subagents“.</summary>
    Current,

    /// <summary>The former subagent.spawn without agent and access, subagent.wait and agent.run.</summary>
    Legacy,

    /// <summary>A former session whose GPU state offered no subagent: agent.run only.</summary>
    LegacyWithoutSubagents,
}

public sealed partial class AgentToolCatalog
{
    internal const string LegacyWaitDescription = "Warte auf den eigenen beauftragten Subagenten und übernimm sein Ergebnis einschließlich Dateien und Werkzeugbelegen direkt zur weiteren Verarbeitung. Wiederhole oder überprüfe seine abgeschlossene Teilaufgabe nicht erneut. Bei einem Fehler bearbeite nur die ausdrücklich offenen Punkte.";

    private static readonly AgentToolSpec WaitTool = Server(SubagentToolNames.Wait,
        "Wartet auf einen eigenen Subagenten und liefert sein Ergebnis samt Dateien und Werkzeugbelegen. "
        + "Befunde aus access=read und read+run bewertest du kritisch und setzt sie um; Arbeit aus access=edit übernimmst du, ohne sie erneut auszuführen. "
        + "Bei status=running erneut mit derselben runId aufrufen. Bei einem Fehler bearbeite nur die ausdrücklich offenen Punkte.",
        ToolRiskClass.ReadOnly, Parse("""{"type":"object","properties":{"runId":{"type":"string","minLength":1,"maxLength":128}},"required":["runId"],"additionalProperties":false}"""));

    private static readonly AgentToolSpec LegacyWaitTool = WaitTool with { Description = LegacyWaitDescription };

    private static readonly AgentToolSpec LegacySpawnTool = CreateLegacySpawnTool();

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

    /// <summary>The tools that start agents in this run, in the definitions its session was evaluated with.</summary>
    private static List<AgentToolSpec> AgentTools(RunRequest request, SubagentToolset toolset,
        IReadOnlyList<InlineAgentDefinition> inlineAgents)
    {
        var offered = OffersSubagents(request) && toolset != SubagentToolset.LegacyWithoutSubagents;
        if (offered && toolset == SubagentToolset.Current) return [CreateSpawnTool(inlineAgents), WaitTool];
        var tools = offered ? new List<AgentToolSpec> { LegacySpawnTool, LegacyWaitTool } : [];
        if (inlineAgents.Count > 0) tools.Add(InlineAgentCatalog.CreateRunTool(inlineAgents));
        return tools;
    }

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
                    ["default"] = SubagentAccess.Read,
                },
                ["resumeRunId"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 128 },
            },
            ["required"] = new JsonArray("task"),
            ["additionalProperties"] = false,
        };
        return Server(SubagentToolNames.Spawn,
            "Startet einen Subagenten. Er arbeitet eigenständig in einer eigenen Sitzung und kennt dein Gespräch nicht. "
            + "Gib in task deshalb alles vollständig an: erste Zeile kurzer Titel, dann Ziel, Dateien und Pfade, bekannte Fakten, Randbedingungen und erwartetes Ergebnis. "
            + "access legt fest, was er darf: read = nur ansehen und analysieren (Standard); read+run = zusätzlich Builds, Tests und Befehle ausführen (Befehle können Dateien verändern); "
            + "edit = darf Dateien ändern, nenne ihm dann eindeutige Schreibpfade, die du währenddessen nicht bearbeitest. "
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

    private static AgentToolSpec CreateLegacySpawnTool()
    {
        var tool = Server(SubagentToolNames.Spawn, "Beauftrage einen Subagenten mit einer klar abgegrenzten Teilaufgabe. Der Gateway startet ausschließlich eine unabhängig budgetierte parallele Modellinstanz bei nachgewiesener freier Kapazität. Ein Fallback auf die Hauptinstanz ist ausgeschlossen; ohne Kapazität bleibt die Aufgabe beim Hauptagenten. Er übernimmt den aktuellen Kontext, dasselbe lokale Modell sowie alle autorisierten Werkzeuge und Workspace-Rechte. Gib konkrete Schreibpfade an, die du währenddessen nicht selbst bearbeitest. Optional resumeRunId: einen tatsächlich abgebrochenen eigenen Subagenten mit unverändertem task und gespeichertem eigenen Kontext fortsetzen; neue runId verwenden, abgeschlossene Arbeit bewahren. Der Aufruf startet asynchron und liefert runId; arbeite parallel an deiner eigenen Aufgabe und hole danach das Ergebnis mit subagent.wait ab.", ToolRiskClass.ReadOnly,
            Parse("""{"type":"object","properties":{"task":{"type":"string","minLength":1,"maxLength":32000},"resumeRunId":{"type":"string","minLength":1,"maxLength":128}},"required":["task"],"additionalProperties":false}"""));
        // The evaluated schema stays as it was, but a session told to use the current arguments may send them.
        return tool with { AllowedProperties = tool.AllowedProperties.Concat(["agent", "access"]).ToHashSet(StringComparer.Ordinal) };
    }

    /// <summary>True for a definition stored with a session from before the independent subagents.</summary>
    internal static bool IsLegacySubagentTool(LmToolDefinition tool) => tool.Name switch
    {
        SubagentToolNames.Spawn => !(tool.Parameters.ValueKind == JsonValueKind.Object
            && tool.Parameters.TryGetProperty("properties", out var properties) && properties.TryGetProperty("access", out _)),
        SubagentToolNames.Wait => tool.Description == LegacyWaitDescription,
        _ => false,
    };

    /// <summary>The access level of a subagent.spawn call. The former schema had none and started agents with full rights.</summary>
    internal static string RequestedAccess(JsonElement arguments, SubagentToolset toolset) =>
        arguments.TryGetProperty("access", out var access) && access.ValueKind == JsonValueKind.String
            ? SubagentAccess.Effective(access.GetString())
            : toolset == SubagentToolset.Current ? SubagentAccess.Read : SubagentAccess.Edit;

    /// <summary>The agent of a subagent.spawn call; an ordinary subagent unless it names another one.</summary>
    internal static string RequestedAgent(JsonElement arguments) =>
        arguments.TryGetProperty("agent", out var agent) && agent.ValueKind == JsonValueKind.String
            ? agent.GetString()! : InlineAgents.General;

    /// <summary>
    /// Plan mode only inspects, so its subagents do too: the refusal of any other start, or null. A resumed subagent
    /// keeps its stored access level, which is checked where that level is known.
    /// </summary>
    internal static string? PlanModeSpawnRefusal(RunRequest request, string toolName, JsonElement arguments, SubagentToolset toolset)
    {
        if (request.ConversationProfile != ConversationProfile.PlanMode || toolName != SubagentToolNames.Spawn) return null;
        if (RequestedAgent(arguments) == InlineAgents.General
            && (arguments.TryGetProperty("resumeRunId", out _) || RequestedAccess(arguments, toolset) == SubagentAccess.Read)) return null;
        return "Im Planmodus sind nur lesende Subagenten freigegeben: Rufe subagent.spawn mit access=\"read\" und ohne anderen agent auf, "
            + "oder beschreibe den Schritt im Plan; er wird erst nach der Freigabe ausgeführt.";
    }

    /// <summary>
    /// Refusal of a call that a subagent's access level does not include, or null. The model never sees such a tool in
    /// its list; this second check covers children that carry an older list and invented calls.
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
