namespace Missum.Ai.Contracts;

/// <summary>
/// Agents that run through the main agent on the same model instance (gateway tool agent.run). The app shows each
/// of them as an agent tab and executes its client tools for it; their ids travel as the subagent specialization.
/// </summary>
public static class InlineAgents
{
    public const string RunTool = "agent.run";
    public const string ComputerUse = "computer-use";

    /// <summary>
    /// Client capability for the desktop stage of Computer-Use (programs, mouse and keyboard, screenshots). Without
    /// it Computer-Use works on web pages in the Missum browser only. It changes no tool and no instruction text, so
    /// selecting Computer-Use keeps the cached prompt of a session.
    /// </summary>
    public const string DesktopCapability = "computer.use";

    public static bool IsInline(string? id) => id is ComputerUse;

    /// <summary>The inline agent that alone sees this tool; the main agent reaches it through agent.run.</summary>
    public static string? OwnerOf(string? toolName) => toolName switch
    {
        "computer.observe" or "computer.act" => ComputerUse,
        _ => null,
    };

    /// <summary>How the main agent names a tool: an agent's tool as the agent.run call that reaches it.</summary>
    public static string MainAgentToolName(string toolName) =>
        OwnerOf(toolName) is { } agent ? $"{RunTool} (agent={agent})" : toolName;

    public static string? DisplayName(string? id) => id switch
    {
        ComputerUse => "Computer-Use",
        _ => null,
    };
}
