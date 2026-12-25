using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    /// <summary>
    /// Executes coding.updatePlan. Every call is accepted: the plan is bookkeeping, and refusing it only cost further turns.
    /// Its receipt carries the whole stored plan and names what was adjusted or is still open.
    /// </summary>
    internal static (CodingWorkingState State, AgentToolExecutionResult Result) UpdateWorkingPlan(RunRequest request,
        CodingWorkingState state, JsonElement arguments, bool initial, IReadOnlyList<AgentToolSpec> tools,
        IEnumerable<BackgroundProcessCheckpoint> processes)
    {
        if (request.ConversationProfile == ConversationProfile.PlanMode)
            return (CodingPlanProgressGuard.CountNoOp(state), new(CodingWorkingStateTools.CreatePlanModeReceipt(), []));
        var update = CodingWorkingStateReducer.UpdatePlan(state, arguments, initial,
            tools.Any(static tool => tool.Name == ClientToolNames.MathFormalProof) ? RunningLeanChecks(processes) : null);
        var updated = update.State;
        // Refusals recorded by earlier versions are settled with the first accepted update.
        if (updated.Failures.Any(static failure => failure.Tool == CodingWorkingStateTools.PlanTool))
            updated = updated with { Failures = [.. updated.Failures.Where(static failure => failure.Tool != CodingWorkingStateTools.PlanTool)] };
        return (updated, new(CodingWorkingStateTools.CreatePlanReceipt(update), []));
    }

    private static string[] RunningLeanChecks(IEnumerable<BackgroundProcessCheckpoint> processes) => [.. processes
        .Where(static process => !process.Delivered && process.Call.Name == ClientToolNames.MathFormalProof)
        .Select(static process => process.Call.Arguments.ValueKind == JsonValueKind.Object
            && process.Call.Arguments.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString()! : string.Empty)
        .Where(static path => path.Length > 0)];
}
