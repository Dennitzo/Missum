using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// The tool list a session was evaluated with. Native chat templates render the tool schemas before
/// every message, so one added or removed tool turns the whole saved KV cache into a full
/// re-evaluation, after a Missum or gateway restart as well. A continued session therefore keeps
/// its list while the model and the explicit tool selection of the request stay the same; a new
/// app or gateway version, a changed availability or a built-in tool the app always attaches do not
/// break the cache. Another model has no cache to keep, and a tool the user selects or removes for
/// this prompt is advertised as before.
/// </summary>
internal static class SessionToolCatalog
{
    // Attached by the app to every suitable run; they are no selection of the user.
    private static readonly HashSet<string> AmbientClientTools = new(StringComparer.Ordinal)
    {
        MemoryNoteToolContract.Name,
        SessionMemoryToolContract.Name,
    };

    private static readonly HashSet<string> AmbientCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        InlineAgents.DesktopCapability,
    };

    /// <summary>
    /// True when the previous run of the session used this model. An older checkpoint without a
    /// recorded model counts as the same model: its cache file is keyed by session and model anyway.
    /// </summary>
    internal static bool SameModel(AgentRunCheckpoint previous, string modelId) =>
        string.IsNullOrWhiteSpace(previous.SelectedModelId)
        || string.Equals(previous.SelectedModelId, modelId, StringComparison.Ordinal);

    /// <summary>
    /// True when the request selects the same client tools, capabilities and server tools as the
    /// previous run. Unknown previous requests count as changed, which keeps the former behaviour.
    /// </summary>
    internal static bool SameExplicitSelection(RunRequest? previous, RunRequest current)
    {
        if (previous is null) return false;
        static HashSet<string> ClientTools(RunRequest request) =>
            (request.ClientTools ?? []).Select(static tool => tool.Name).Where(static name => !AmbientClientTools.Contains(name))
                .ToHashSet(StringComparer.Ordinal);
        static HashSet<string> Set(IReadOnlyList<string>? values) =>
            (values ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The desktop stage of Computer-Use changes neither a tool nor an instruction: selecting it keeps the list.
        static HashSet<string> Capabilities(RunRequest request) =>
            (request.ClientCapabilities ?? []).Where(static capability => !AmbientCapabilities.Contains(capability))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ClientTools(previous).SetEquals(ClientTools(current))
            && Capabilities(previous).SetEquals(Capabilities(current))
            && Set(previous.AllowedServerTools).SetEquals(Set(current.AllowedServerTools));
    }

    /// <summary>Marks checkpoints whose tool list and policy use the independent subagents.</summary>
    internal const int SubagentToolsetVersion = 1;

    /// <summary>
    /// The subagent tools a stored run or session was evaluated with. An older checkpoint keeps its former
    /// definitions, so an update of the gateway causes no cold prompt; its calls stay dispatchable.
    /// </summary>
    internal static SubagentToolset SubagentToolsOf(AgentRunCheckpoint? checkpoint) => checkpoint switch
    {
        null or { SubagentToolsetVersion: >= SubagentToolsetVersion } => SubagentToolset.Current,
        { UseStableSubagentToolCatalog: true } => SubagentToolset.Legacy,
        _ => SubagentToolset.LegacyWithoutSubagents,
    };

    /// <summary>
    /// The list to keep: the evaluated context tools, or for a legacy coding session the full list
    /// of its last model turn. A turn without tools (budget summary) freezes nothing.
    /// </summary>
    internal static IReadOnlyList<LmToolDefinition>? Frozen(AgentRunCheckpoint previous, bool keep)
    {
        if (previous.ContextTools is { } context) return context;
        return keep && previous.LastModelTools is { Count: > 0 } last ? last : null;
    }
}
