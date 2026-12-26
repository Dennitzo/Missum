using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Runs;

public static class SubagentToolNames
{
    public const string Spawn = SubagentTools.Spawn;
    public const string Wait = SubagentTools.Wait;
    public static IReadOnlyList<string> All { get; } = [Spawn, Wait];
    internal const int MaximumTaskCharacters = 32_000;
    internal const string QueueFullCode = "subagent.queue_full";
    internal const string ResultConsumedEvent = "subagent.resultConsumed";
    internal const string ResultContextMarker = "MISSUM_SUBAGENT_RESULTS\n";
    internal const string ContinuationStateEvent = "subagent.continuationState";

    /// <summary>
    /// The status of a receipt whose child has ended, also when the user stopped it. A receipt this does not know is
    /// never noted as delivered, and the end of the main run would hand it over again and again.
    /// </summary>
    internal static bool IsEndedStatus(string? status) => status is "completed" or "failed" or "cancelled";
}
