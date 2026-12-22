using Missum.Ai.Contracts;

namespace Missum.App.Services;

/// <summary>What a subagent is doing right now, seen from the main agent.</summary>
internal enum SubagentActivity
{
    /// <summary>Not running, or a gateway that does not report the place.</summary>
    None,

    /// <summary>Has no place yet, or its main agent does not wait for it at the moment.</summary>
    Waiting,

    /// <summary>Works on the copy of the main model next to the main agent.</summary>
    Parallel,

    /// <summary>Works on the only model instance while the main agent waits.</summary>
    MainAgentPaused,
}

/// <summary>The words for the kind, the access level and the place of a subagent, the same in every view.</summary>
internal static class SubagentPresentation
{
    internal static string KindLabel(string? kind) => kind == SubagentChatState.DeepResearchKind ? "Deep Research"
        : InlineAgents.DisplayName(kind) ?? "Subagent";

    /// <summary>Null for agents with tools of their own, which have no access level.</summary>
    internal static string? AccessLabel(string? kind, string? access) =>
        kind == SubagentChatState.DeepResearchKind || InlineAgents.IsInline(kind) ? null
            : AccessLabel(SubagentAccess.Effective(access));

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
        SubagentPlacement.Parallel => ActivityLabel(SubagentActivity.Parallel),
        SubagentPlacement.Sequential => ActivityLabel(SubagentActivity.MainAgentPaused),
        _ => null,
    };

    internal static string? ActivityLabel(SubagentActivity activity) => activity switch
    {
        SubagentActivity.Parallel => NativeText.Get("Parallel · GPU 1"),
        SubagentActivity.MainAgentPaused => NativeText.Get("Hauptagent pausiert"),
        SubagentActivity.Waiting => NativeText.Get("Wartet"),
        _ => null,
    };

    /// <param name="hasGenerated">The model has already worked for this child, so it cannot be waiting for its first place.</param>
    /// <param name="mainAgentWaits">See <see cref="MainAgentWaits"/>; a child on the main instance works only then.</param>
    /// <param name="sessionPaused">A prompt of another session comes first; no agent of this session works.</param>
    internal static SubagentActivity Activity(string? kind, bool isRunning, string? mode, bool hasGenerated,
        bool mainAgentWaits, bool sessionPaused)
    {
        if (!isRunning || kind == SubagentChatState.DeepResearchKind) return SubagentActivity.None;
        if (sessionPaused) return SubagentActivity.Waiting;
        return mode switch
        {
            SubagentPlacement.Parallel => SubagentActivity.Parallel,
            SubagentPlacement.Sequential => mainAgentWaits ? SubagentActivity.MainAgentPaused : SubagentActivity.Waiting,
            SubagentPlacement.Waiting => SubagentActivity.Waiting,
            _ => hasGenerated ? SubagentActivity.None : SubagentActivity.Waiting,
        };
    }

    /// <summary>
    /// True while the main agent waits for a child: in the call that started or awaits it, or, when it collects open
    /// results at the end of its run without a call, while the child's model works later than its own did.
    /// </summary>
    internal static bool MainAgentWaits(bool running, IEnumerable<string> runningTools, DateTimeOffset? mainModelAt, DateTimeOffset? childModelAt) =>
        running && (runningTools.Any(static tool => tool is InlineAgents.SpawnTool or "subagent.wait" or InlineAgents.RunTool)
            || childModelAt is { } child && (mainModelAt is not { } main || child > main));

    internal static IReadOnlyList<string> Badges(string? kind, string? access, SubagentActivity activity) =>
        new[] { KindLabel(kind), AccessLabel(kind, access), ActivityLabel(activity) }.OfType<string>().ToArray();

    /// <summary>The name of an agent-starting tool step: the agent it starts.</summary>
    internal static string StepLabel(string tool, string? agent) => InlineAgents.DisplayName(agent)
        ?? (tool == InlineAgents.RunTool ? "Agent" : "Subagent");

    /// <summary>Access and place of a subagent.spawn call for its header; empty for calls from before they existed.</summary>
    internal static string StepFacts(string tool, string? agent, string? access, string? mode) => tool != InlineAgents.SpawnTool ? ""
        : string.Join(" · ", new[] { InlineAgents.IsInline(agent) ? null : AccessLabel(access), ModeLabel(mode) }.OfType<string>());
}
