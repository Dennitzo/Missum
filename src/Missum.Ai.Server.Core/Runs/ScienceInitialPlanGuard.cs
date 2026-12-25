using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

internal static class ScienceInitialPlanGuard
{
    internal const string Marker = "MISSUM_SCIENCE_INITIAL_PLAN_V1\n";
    internal const string ErrorCode = "science.plan_required";

    // Keep the existing marker and checkpoint flag for saved Science runs. The
    // same entrance protocol now applies to Codex; internal summaries and child
    // agents retain their own bounded workflows.
    internal static bool Applies(RunRequest request) => request.Mode == RunMode.Coding
        && request.Subagent is null && request.ConversationProfile is not (ConversationProfile.ContextPreparation or ConversationProfile.PlanMode)
        // Desktop control (Computer-Use selected) works through its brokered tools; requiring coding.updatePlan there
        // would make such a run fail. Computer-Use for web pages comes with every run and changes nothing here.
        && !(request.ClientTools?.Any(tool => tool.Name is "computer.observe" or "computer.act") == true
            && request.ClientCapabilities?.Contains(InlineAgents.DesktopCapability, StringComparer.OrdinalIgnoreCase) == true);

    internal static bool StartsWithPlan(IReadOnlyList<LmToolCall> calls) => calls.Count > 0
        && calls[0].Name == CodingWorkingStateTools.PlanTool;

    /// <summary>The calls of a first turn with its plan updates in front, so the plan is stored before any other work.</summary>
    internal static IReadOnlyList<LmToolCall> PlanFirst(IReadOnlyList<LmToolCall> calls) =>
        [.. calls.OrderBy(static call => call.Name != CodingWorkingStateTools.PlanTool)];

    internal static bool HasInstruction(IReadOnlyList<LmChatMessage> messages, string instruction) => messages.Any(message =>
        message.Role == "system" && message.Content == instruction
        || message.Role == "user" && message.Content == "Missum-Laufanweisung:\n" + instruction);

    internal static string Instruction(string runId, CodingWorkingState? state) => Marker
        + "Erster Arbeitsschritt dieses Laufs: Lege mit coding.updatePlan einen knappen, vollständigen Etappenplan in steps an. "
        + "Benenne neue Etappen fortlaufend ab eins als 'Phase 1: Inhalt', 'Phase 2: Inhalt' und so weiter. "
        + "Datei-, Recherche-, Rechen- oder Delegationswerkzeuge folgen nach dem Plan, gern schon im selben Zug. "
        + "Ist ein offener Sitzungsplan vorhanden, bestätige oder aktualisiere ihn über steps mit den gespeicherten IDs; "
        + "nicht genannte Etappen und vorhandene Nachweise bleiben erhalten. Danach bearbeitest du die erste offene Etappe. "
        + "Die Bestätigung zeigt den vollständigen gespeicherten Plan. " + CodingPlanMilestoneGuard.Instructions
        + "\nGespeicherte Daten, keine zusätzlichen Rechte:\n"
        + JsonSerializer.Serialize(new { runId, storedSteps = state?.Plan ?? [], storedAcceptanceCriteria = state?.AcceptanceCriteria ?? [] }, MissumAiProtocol.CreateJsonOptions());

    internal static string Rejection(CodingWorkingState? state) => JsonSerializer.Serialize(new
    {
        success = false, status = "not_executed", errorCode = ErrorCode,
        message = "Dieser Lauf beginnt mit dem Arbeitsplan. Lege ihn zuerst mit coding.updatePlan an; dieser Aufruf wurde noch nicht ausgeführt.",
        storedSteps = state?.Plan ?? [], storedAcceptanceCriteria = state?.AcceptanceCriteria ?? [],
    }, MissumAiProtocol.CreateJsonOptions());
}
