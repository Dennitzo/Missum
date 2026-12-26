using Missum.Ai.Contracts;

namespace Missum.App.Services;

/// <summary>The words for the kind, the access level and the place of a subagent, the same in every view.</summary>
internal static class SubagentPresentation
{
    internal static string KindLabel(string? kind) => kind == SubagentChatState.DeepResearchKind ? "Deep Research"
        : FormerAgents.DisplayName(kind) ?? "Subagent";

    internal static string? AccessLabel(string? access) => access switch
    {
        SubagentAccess.Read => NativeText.Get("Lesen"),
        SubagentAccess.ReadAndRun => NativeText.Get("Lesen + Ausführen"),
        SubagentAccess.Edit => NativeText.Get("Bearbeiten"),
        _ => null,
    };

    /// <summary>How a start was carried out, as its tool result tells it.</summary>
    internal static string? ModeLabel(string? mode) => mode switch
    {
        SubagentPlacement.Parallel => NativeText.Get("Parallel · GPU 1"),
        SubagentPlacement.Sequential => NativeText.Get("Hauptagent pausiert"),
        _ => null,
    };

    /// <summary>How a subagent's work ended. The row in the main chat says it behind the title of the task.</summary>
    internal static (string German, string English) EndText(string? status) => status?.ToLowerInvariant() switch
    {
        "failed" => ("konnte die Arbeit nicht beenden", "could not finish"),
        "cancelled" => ("wurde abgebrochen", "was cancelled"),
        "interrupted" => ("wurde unterbrochen", "was interrupted"),
        _ => ("hat die Arbeit beendet", "has finished"),
    };

    /// <summary>The name of an agent-starting tool step; older chats also started agents for one kind of tool.</summary>
    internal static string StepLabel(string tool, string? agent) => FormerAgents.DisplayName(agent)
        ?? (tool == FormerAgents.RunTool ? "Agent" : "Subagent");

    /// <summary>Access and place of a subagent.spawn call for its header; empty for calls from before they existed.</summary>
    internal static string StepFacts(string tool, string? agent, string? access, string? mode) => tool != SubagentTools.Spawn ? ""
        : string.Join(" · ", new[] { FormerAgents.Contains(agent) ? null : AccessLabel(access), ModeLabel(mode) }.OfType<string>());
}
