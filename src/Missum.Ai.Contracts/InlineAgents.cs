namespace Missum.Ai.Contracts;

/// <summary>
/// Agents with tools of their own that the main agent starts (gateway tool subagent.spawn, or agent.run for a client
/// without subagents). The app shows each of them as an agent tab and executes its client tools for it; their ids
/// travel as the subagent specialization.
/// </summary>
public static class InlineAgents
{
    public const string RunTool = "agent.run";
    public const string SpawnTool = "subagent.spawn";

    /// <summary>The agent id of an ordinary subagent; it has no tools of its own and no specialization.</summary>
    public const string General = "general";
    public const string ComputerUse = "computer-use";

    /// <summary>
    /// Client capability for the desktop stage of Computer-Use (programs, mouse and keyboard, screenshots). Without
    /// it Computer-Use works on web pages in the Missum browser only. It changes no tool and no instruction text, so
    /// selecting Computer-Use keeps the cached prompt of a session.
    /// </summary>
    public const string DesktopCapability = "computer.use";

    public static bool IsInline(string? id) => id is ComputerUse;

    /// <summary>The inline agent that alone sees this tool; the main agent reaches it through its start tool.</summary>
    public static string? OwnerOf(string? toolName) => toolName switch
    {
        "computer.observe" or "computer.act" => ComputerUse,
        _ => null,
    };

    /// <summary>
    /// How the main agent names a tool: an agent's tool as the call that reaches it. That is subagent.spawn, and
    /// agent.run only in a run without the client capability „subagents“.
    /// </summary>
    public static string MainAgentToolName(string toolName, bool subagentsOffered = true) =>
        OwnerOf(toolName) is { } agent ? $"{(subagentsOffered ? SpawnTool : RunTool)} (agent={agent})" : toolName;

    public static string? DisplayName(string? id) => id switch
    {
        ComputerUse => "Computer-Use",
        _ => null,
    };
}
