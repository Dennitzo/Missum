namespace Missum.Ai.Contracts;

/// <summary>The gateway tools with which the main agent starts a subagent and collects its result.</summary>
public static class SubagentTools
{
    public const string Spawn = "subagent.spawn";
    public const string Wait = "subagent.wait";
}

/// <summary>
/// What a subagent with its own session may do. The main agent chooses the level in subagent.spawn; the gateway builds
/// the child's fixed tool list from it and checks every call again, and the app checks a child's proposal with the
/// same rule before it runs.
/// </summary>
public static class SubagentAccess
{
    /// <summary>Look at things and analyse them only.</summary>
    public const string Read = "read";

    /// <summary>Additionally run builds, tests and commands. Commands can change files.</summary>
    public const string ReadAndRun = "read+run";

    /// <summary>Everything the main agent may do, apart from starting agents of its own.</summary>
    public const string Edit = "edit";

    /// <summary>The level of a start that names none: the subagent works like the main agent.</summary>
    public const string Default = Edit;

    public static IReadOnlyList<string> All { get; } = [Read, ReadAndRun, Edit];

    /// <summary>
    /// The level that applies to a stored value. Children from before the access levels carry none and keep their full
    /// rights; an unknown value counts as the most restricted level.
    /// </summary>
    public static string Effective(string? access) => access switch
    {
        null or Edit => Edit,
        ReadAndRun => ReadAndRun,
        _ => Read,
    };

    /// <summary>
    /// True when a subagent of this access level may use the tool. Agent tools are never part of a subagent, and neither
    /// is replacing the running app with a self-improvement candidate: only the main run can wait for its own restart.
    /// </summary>
    public static bool AllowsTool(string? access, string toolName, ToolRiskClass riskClass)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (toolName.StartsWith("subagent.", StringComparison.Ordinal)
            || toolName is "selfImprovement.apply" or "selfimprovement.apply") return false;
        return Effective(access) switch
        {
            Edit => true,
            ReadAndRun => IsReadTool(toolName, riskClass) || IsRunTool(toolName),
            _ => IsReadTool(toolName, riskClass),
        };
    }

    // Generated media and embeddings carry the read-only risk class but produce something instead of looking at it.
    // Looking at the computer belongs to the agent that may also act on it.
    private static bool IsReadTool(string toolName, ToolRiskClass riskClass) => riskClass == ToolRiskClass.ReadOnly
        && !IsProcessTool(toolName)
        && toolName is not ("image.generate" or "video.generate" or "speech.synthesize" or "context.embed" or ComputerUseTools.Observe);

    private static bool IsRunTool(string toolName) => IsProcessTool(toolName)
        || toolName is ClientToolNames.CodingCommand or ClientToolNames.MathSymbolic or ClientToolNames.MathNumeric
            or ClientToolNames.MathSmt or ClientToolNames.MathFormalProof;

    private static bool IsProcessTool(string toolName) => toolName.StartsWith("process.", StringComparison.Ordinal);
}

/// <summary>Where a subagent works; told in the results of its tools and in its lifecycle events.</summary>
public static class SubagentPlacement
{
    /// <summary>On the resident copy of the main model on GPU 1, at the same time as the main agent.</summary>
    public const string Parallel = "parallel";

    /// <summary>On the main model's only instance, while the main agent waits.</summary>
    public const string Sequential = "sequential";

    /// <summary>Only in lifecycle events: the child had a place and waits for the next one.</summary>
    public const string Waiting = "waiting";
}
