namespace Missum.Ai.Server.Core.Runs;

public static class SubagentToolNames
{
    public const string Spawn = "subagent.spawn";
    public const string Wait = "subagent.wait";
    public static IReadOnlyList<string> All { get; } = [Spawn, Wait];
    internal const int MaximumTaskCharacters = 32_000;

    /// <summary>Every value of the argument agent; which of them a run offers follows from its client tools.</summary>
    internal static IReadOnlyList<string> Agents { get; } =
        [Missum.Ai.Contracts.InlineAgents.General, .. InlineAgentCatalog.All.Select(static agent => agent.Id)];
    internal const string QueueFullCode = "subagent.queue_full";
    internal const string ResultConsumedEvent = "subagent.resultConsumed";
    internal const string ResultContextMarker = "MISSUM_SUBAGENT_RESULTS\n";
    internal const string ContinuationStateEvent = "subagent.continuationState";
}
