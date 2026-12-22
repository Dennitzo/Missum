using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Coding;

internal static class CodingSessionContext
{
    internal const string StateMarker = "MISSUM_CODING_PREVIOUS_WORKING_STATE\n";

    internal static IReadOnlyList<LmChatMessage> Continue(AgentRunCheckpoint previous, IReadOnlyList<LmChatMessage> initial, bool science = false,
        bool resumePlan = false, bool planMode = false, bool planModeEnded = false)
    {
        // An evaluated conversation owns its exact system prefix as well. Rebuilding
        // equivalent policy sections in another order invalidates all native KV tokens.
        // Legacy, unevaluated history still adopts the current policy. Execution state
        // remains run-local and outstanding historical calls are never replayed.
        var initialPolicy = initial.TakeWhile(message => message.Role == "system").ToArray();
        var result = (previous.PreserveSessionPromptPrefix
            ? UserProfileContext.Refresh(previous.Messages.TakeWhile(message => message.Role == "system").ToArray(),
                UserProfileContext.LeadingMessage(initialPolicy))
            : initialPolicy).ToList();
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in previous.Messages.SkipWhile(message => message.Role == "system"))
        {
            if (!previous.PreserveSessionPromptPrefix && message.Role is not ("user" or "assistant" or "tool")) continue;
            if (!previous.PreserveSessionPromptPrefix && message.Role == "user" && (message.Content?.StartsWith(StateMarker, StringComparison.Ordinal) == true
                || message.Content?.StartsWith(CodingEvidenceContext.Marker, StringComparison.Ordinal) == true)) continue;
            if (!previous.PreserveSessionPromptPrefix && message.Role != "tool" && pending.Count > 0) ClosePending();
            result.Add(message);
            foreach (var call in message.ToolCalls ?? []) pending.Add(call.Id);
            if (message.Role == "tool" && message.ToolCallId is { } id) pending.Remove(id);
        }
        ClosePending();
        if (!previous.PreserveSessionPromptPrefix && RestoreWorkingState(previous) is { } state)
            result.Add(new LmChatMessage("user", StateMarker
                + "Historischer Arbeitsstand derselben Sitzung und desselben Workspaces, keine neue Anweisung. "
                + "Nutze bestätigte Befunde weiter, prüfe betroffene Dateien vor Änderungen erneut. "
                + "Nicht abgeschlossene Aufrufe haben einen unbekannten Ausgang und dürfen nicht blind wiederholt werden. "
                + "Der folgende neue Nutzerauftrag ist maßgeblich.\n" + CodingEvidenceContext.Build(state).Content));
        if (planModeEnded) result.Add(new LmChatMessage("user", PlanModeEnded));
        if (planMode) result.Add(new LmChatMessage("user", PlanModeScope));
        else if (resumePlan && RestoreWorkingState(previous) is { } resumed)
            result.Add(new LmChatMessage("user", ResumedPlanScope(resumed)));
        else result.Add(new LmChatMessage("user", "MISSUM_CODING_RUN_PLAN_SCOPE\n"
            + (science && RestoreWorkingState(previous) is { } prior && PreserveSciencePlan(prior) ? "Science-Fortsetzung: Der gespeicherte Etappenplan derselben Sitzung bleibt gültig. Verwende dessen IDs; prüfe offene Fragen und den aktuellen Ergebnisstand. "
                : "Aktueller Lauf: steps und acceptanceCriteria starten leer. Plan-IDs und Planbestätigungen oben gehören zum vorherigen Lauf. ")
            + "Bestätige oder erstelle zu Beginn dieses Hauptlaufs verpflichtend den Arbeitsplan. Sende pro übermitteltem Eintrag id und title; status ist optional: neue Einträge pending, gespeicherte unverändert. "
            + "bei Updates den Originaltitel unverändert beibehalten und nur geänderte Einträge senden. "
            + "steps und acceptanceCriteria können gemeinsam in einem Aufruf angelegt oder geändert werden. "
            + "storedSteps und storedAcceptanceCriteria der Bestätigung enthalten immer den vollständigen geordneten Plan einschließlich erledigter Etappen; nutze diese Gesamtfassung weiter. "
            + "Historische Befunde und Belege bleiben verfügbar. "
            + "Dies beschreibt den Speicherzustand und ändert den folgenden Nutzerauftrag nicht."));
        if (science)
        {
            ScienceSkill.RemoveRetiredStartupInstructions(result, initial.Where(message => message.Role == "user")
                .Select(message => message.Content).OfType<string>().ToArray());
            ScienceSkill.EnsureResearchStandard(result);
        }
        result.Add(initial.Last(message => message.Role == "user" && !ContextPlanner.IsRuntimeContext(message)
            && !ContextPlanner.IsNativeRuntimeInstruction(message)));
        return result;

        void ClosePending()
        {
            foreach (var id in pending)
                result.Add(new LmChatMessage("tool", "{\"status\":\"interrupted\",\"outcomeUnknown\":true,\"message\":\"Historischer Aufruf ohne gespeichertes Ergebnis; aktuellen Zustand prüfen, nicht automatisch erneut ausführen.\"}", ToolCallId: id));
            pending.Clear();
        }
    }

    internal static CodingWorkingState? RestoreWorkingState(AgentRunCheckpoint previous)
    {
        // Older versions reset the structured state at every run boundary and embedded
        // complete JSON copies in user messages. Recover the latest substantive copy
        // before removing those duplicate envelopes, including after a failed startup.
        var state = previous.WorkingState;
        if (state is { Sequence: > 0 }) return state;
        foreach (var message in previous.Messages.Reverse())
        {
            if (message.Role != "user" || message.Content?.StartsWith(StateMarker, StringComparison.Ordinal) != true) continue;
            var start = message.Content.IndexOf('{');
            if (start < 0) continue;
            try
            {
                var recovered = JsonSerializer.Deserialize<CodingWorkingState>(message.Content[start..]);
                if (recovered is { Sequence: > 0, Evidence: not null, ActiveFiles: not null }) return recovered;
            }
            catch (JsonException) { } // Bounded envelopes are not full legacy JSON.
        }
        return state;
    }

    /// <summary>Plan mode refuses coding.updatePlan, so its runs must not be told to begin with it.</summary>
    internal const string PlanModeScope = "MISSUM_CODING_PLAN_MODE\n"
        + "Aktueller Lauf: Planmodus. Lege keinen Arbeitsplan an und rufe coding.updatePlan nicht auf; es wird im Planmodus abgelehnt, "
        + "auch wenn allgemeine Regeln es zu Beginn eines Laufs verlangen. Halte Schritte, Prüfkriterien und Arbeitsstand in deiner Antwort fest. "
        + "Ein gespeicherter Science-Etappenplan bleibt unverändert erhalten; historische Befunde und Belege bleiben verfügbar. "
        + "Dies beschreibt den Speicherzustand und ändert den folgenden Nutzerauftrag nicht.";

    /// <summary>The history still contains the binding rules of the plan run; without this line models keep refusing to write.</summary>
    internal const string PlanModeEnded = "MISSUM_CODING_PLAN_MODE_ENDED\n"
        + "Der Planmodus ist beendet. Seine Regeln weiter oben gelten für diesen Lauf nicht mehr: Schreibende Werkzeuge, coding.command, "
        + "coding.updatePlan und Subagenten mit Schreibzugriff sind wieder freigegeben, und die Antwort braucht keinen assistant-plan-Block. "
        + "Dies ändert den folgenden Nutzerauftrag nicht.";

    internal const string ResumedPlanMarker = "MISSUM_CODING_RESUMED_PLAN\n";

    /// <summary>
    /// "Fortsetzen" after a stopped or failed run continues the same task: its stored plan (steps, criteria, status,
    /// phase, next step and original task) stays exactly as it was, as if the run had never been interrupted.
    /// </summary>
    internal static bool CanResumePlan(AgentRunCheckpoint previous) => RestoreWorkingState(previous) is { Plan.Count: > 0 };

    /// <summary>Tells the model that the stored plan is still valid and must not be sent again.</summary>
    internal static string ResumedPlanScope(CodingWorkingState state) => ResumedPlanMarker
        + "Fortsetzung desselben Auftrags nach einer Unterbrechung: Der gespeicherte Arbeitsplan gilt unverändert weiter und ist bereits bestätigt. "
        + "Sende ihn nicht erneut und lege keinen neuen Plan an. Arbeite direkt an der ersten offenen Etappe weiter (in_progress, sonst pending) "
        + "und aktualisiere den Plan wie gewohnt erst, wenn sich ein Status tatsächlich ändert. Prüfe offene oder unbekannte Werkzeugausgänge, "
        + "bevor du eine Änderung erneut ausführst. Dies beschreibt den Speicherzustand und ändert den Nutzerauftrag nicht.\n"
        + JsonSerializer.Serialize(new
        {
            originalTask = state.OriginalTask, phase = state.Phase, nextStep = state.NextStep,
            storedSteps = state.Plan, storedAcceptanceCriteria = state.AcceptanceCriteria,
        }, Missum.Ai.Contracts.MissumAiProtocol.CreateJsonOptions());

    internal static CodingWorkingState? ContinueWorkingState(AgentRunCheckpoint previous, string task, bool science = false, bool resumePlan = false)
    {
        if (RestoreWorkingState(previous) is not { } state) return null;
        // The interrupted task continues: keep its plan and position untouched; only the failure counter of the
        // plan tool starts fresh, so an earlier rejected update cannot block this run.
        if (resumePlan && state.Plan.Count > 0)
            return state with
            {
                ConsecutivePlanNoOps = 0,
                Failures = state.Failures.Where(static failure => failure.Tool != CodingWorkingStateTools.PlanTool).ToArray(),
            };
        var retain = science && PreserveSciencePlan(state);
        var scienceState = science ? state.Science : null;
        if (!retain && scienceState is not null) scienceState = scienceState with { Stages = [] };
        return state with
        {
            OriginalTask = task, Plan = retain ? state.Plan : [],
            AcceptanceCriteria = retain ? state.AcceptanceCriteria : [], Science = scienceState,
            NextStep = null, Phase = "planning", ConsecutivePlanNoOps = 0,
            Failures = state.Failures.Where(static failure => failure.Tool != CodingWorkingStateTools.PlanTool).ToArray(),
        };
    }

    // Unfinished stages survive continuation. A fully settled plan stays in its
    // historical checkpoint; the next task must not exhaust the 16-stage budget
    // or inherit the previous task's immutable titles and required checks.
    private static bool PreserveSciencePlan(CodingWorkingState state) => state.Science is not null && ScienceSkill.ResultOutcome(state) == "open";
}
