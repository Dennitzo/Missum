namespace Missum.Ai.Contracts;

/// <summary>
/// Computer-Use: web pages in the Missum browser and, with the desktop stage, Windows programs. The main agent and every
/// editing subagent call these tools themselves. There is one mouse, one keyboard and one browser, so only one agent
/// uses them at a time.
/// </summary>
public static class ComputerUseTools
{
    public const string Observe = "computer.observe";
    public const string Act = "computer.act";

    /// <summary>
    /// Client capability for the desktop stage (programs, mouse and keyboard, screenshots). Without it Computer-Use
    /// works on web pages in the Missum browser only. It changes no tool and no instruction text, so selecting
    /// Computer-Use keeps the cached prompt of a session.
    /// </summary>
    public const string DesktopCapability = "computer.use";

    /// <summary>Error code of a call that did not run because another agent uses the computer.</summary>
    public const string InUseErrorCode = "computer.in_use";

    public static bool Contains(string? toolName) => toolName is Observe or Act;
}

/// <summary>
/// Agents with tools of their own that earlier versions started for Computer-Use and for images. Nothing starts them any
/// more; their names stay in stored runs and chats.
/// </summary>
public static class FormerAgents
{
    public const string RunTool = "agent.run";
    public const string ComputerUse = "computer-use";
    public const string Image = "image";

    public static bool Contains(string? id) => id is ComputerUse or Image;

    public static string? DisplayName(string? id) => id == ComputerUse ? "Computer-Use" : null;
}
