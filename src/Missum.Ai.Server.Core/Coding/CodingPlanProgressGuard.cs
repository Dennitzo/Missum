using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// Unchanged plan updates are accepted like every other one. Only a model that sends nothing else any more is stopped, so a
/// run cannot hang in its plan; executable work is never deduplicated.
/// </summary>
internal static class CodingPlanProgressGuard
{
    internal const int MaximumNoOps = 8;

    internal static bool HasChanged(CodingWorkingState before, CodingWorkingState after) =>
        before.Phase != after.Phase || before.NextStep != after.NextStep
        || !SamePlan(before.Plan, after.Plan) || !SamePlan(before.AcceptanceCriteria, after.AcceptanceCriteria)
        || !SameFacts(before.Facts, after.Facts) || !SameFacts(before.RejectedHypotheses, after.RejectedHypotheses)
        || System.Text.Json.JsonSerializer.Serialize(before.Science) != System.Text.Json.JsonSerializer.Serialize(after.Science);

    internal static LmToolCall RestoreHiddenPlanCall(LmToolCall call, CodingWorkingState? state)
    {
        if (state is not { ConsecutivePlanNoOps: >= 2 }
            || !string.Equals(call.Name, ModelRuntimeClient.ToTransportToolName(CodingWorkingStateTools.PlanTool), StringComparison.Ordinal))
        {
            return call;
        }

        // Earlier versions hid the plan tool after two unchanged plans, so a
        // checkpoint can still hold its raw transport name. Recover only this one
        // known tool; every other unknown name still fails validation.
        return call with { Name = CodingWorkingStateTools.PlanTool };
    }

    internal static CodingWorkingState CountNoOp(CodingWorkingState state) =>
        state with { ConsecutivePlanNoOps = Math.Clamp(state.ConsecutivePlanNoOps, 0, MaximumNoOps - 1) + 1 };

    internal static void ThrowIfStalled(CodingWorkingState? state)
    {
        if (state is { ConsecutivePlanNoOps: >= MaximumNoOps })
            throw new AgentRunLimitException($"Das Modell hat {MaximumNoOps}-mal hintereinander nur den unveränderten Arbeitsplan gesendet und dazwischen nichts bearbeitet. "
                + "Der Auftrag wird nicht als erledigt markiert. "
                + "Dateiänderungen und Werkzeugbelege bleiben für eine Fortsetzung erhalten.");
    }

    internal static string UnchangedMessage(CodingWorkingState state) => (state.Plan.Count == 0 ? "" : "Der Arbeitsplan war bereits genau so gespeichert. ")
        + CodingWorkingStateTools.NextStage(state)
        + (state.ConsecutivePlanNoOps < 2 ? "" : $" Das war die {state.ConsecutivePlanNoOps}. Wiederholung ohne Arbeitsschritt; nach {MaximumNoOps} endet der Lauf. "
            + "Führe den nächsten Schritt mit einem Werkzeug aus oder antworte dem Nutzer.");

    private static bool SamePlan(IReadOnlyList<CodingPlanItem> left, IReadOnlyList<CodingPlanItem> right) =>
        left.Count == right.Count && left.Zip(right).All(pair => pair.First.Id == pair.Second.Id
            && pair.First.Title == pair.Second.Title && pair.First.Status == pair.Second.Status);

    private static bool SameFacts(IReadOnlyList<CodingStateFact> left, IReadOnlyList<CodingStateFact> right) =>
        left.Count == right.Count && left.All(item => right.Any(other => item.Text == other.Text));
}
