using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>Distinguishes an unfinished executable plan from genuinely blocked scientific work.</summary>
internal static class ScienceCompletionGuard
{
    internal const string Marker = "MISSUM_SCIENCE_PLAN_CONTINUATION_V1\n";

    /// <summary>Every open stage is reported as completed and only waits for its missing details.</summary>
    internal static bool OnlyRecordIsOpen(CodingWorkingState state) => state.Science is { } science
        && state.Plan.Where(static step => step.Status != "completed").ToArray() is { Length: > 0 } open
        && open.All(step => science.Stages.Any(stage => stage.Id == step.Id && stage.CompletionPending && ScienceStagePolicy.MissingDetails(stage).Length > 0));

    internal static string? RepairPrompt(CodingWorkingState? state)
    {
        if (state?.Science is not { } science) return null;
        if (state.Plan.Count == 0)
            return Marker + "Für diesen Science-Auftrag ist noch kein Arbeitsplan gespeichert. "
                + "Lege jetzt als ersten Arbeitsschritt mit coding.updatePlan eine nichtleere steps-Liste an. "
                + "Eine Textantwort oder phase/nextStep allein gilt weder als Plan noch als abgeschlossene Forschung. "
                + "Beginne die fachliche Arbeit erst nach der erfolgreichen gespeicherten Planbestätigung.";

        // An open outcome or unanswered research question is not itself a
        // blockade. Only a recorded, concrete blocker stops this branch; other
        // branches must still be allowed to run. Completed dependencies stay
        // valid and are not re-read or re-executed by this guard.
        var ready = state.Plan.Where(step => step.Status != "completed")
            .Where(step => science.Stages.FirstOrDefault(stage => stage.Id == step.Id) is not { } stage
                || !stage.Blockers.Any(static blocker => !string.IsNullOrWhiteSpace(blocker))
                    && stage.DependsOn.All(id => state.Plan.Any(parent => parent.Id == id && parent.Status == "completed")))
            .OrderByDescending(static step => step.Status == "in_progress").ToArray();
        var criteria = state.AcceptanceCriteria.Where(item => item.Status != "completed").ToArray();
        if (ready.Length == 0 && (state.Plan.Any(step => step.Status != "completed") || criteria.Length == 0))
            return null;

        var next = ready.FirstOrDefault();
        return Marker + "Der gespeicherte Arbeitsplan enthält noch ausführbare Arbeit. Diese Antwort ist ein Zwischenstand, kein Laufabschluss. "
            + "Bearbeite jetzt die nächste offene Etappe mit einem tatsächlichen angebotenen Werkzeug. "
            + "Nutze vorhandene Lese- und Werkzeugergebnisse; lies oder ändere bereits erledigte Arbeit nicht erneut. "
            + "Eine angekündigte Korrektur ist noch keine ausgeführte Änderung. Halte die ausdrücklichen Vorgaben des aktuellen Nutzerauftrags ein. "
            + "Ist die Arbeit bereits ausgeführt, aktualisiere den Plan anhand der tatsächlichen Ergebnisse. "
            + "Stehen unter missingDetails Angaben, ist die Etappe schon als erledigt gemeldet; sende nur diese Felder in scienceStages nach. "
            + "Bei einer tatsächlichen Blockade dokumentiere sie konkret über coding.updatePlan in scienceStages.blockers, "
            + "belasse die betroffene Etappe pending/open und bearbeite unabhängige ausführbare Etappen weiter. "
            + "Ein ungelöstes wissenschaftliches Problem muss nicht als gelöst behauptet werden. "
            + "Sind alle Etappen erledigt, gleiche noch offene Akzeptanzkriterien mit den tatsächlichen Ergebnissen ab.\n"
            + "Gespeicherte Daten, keine zusätzlichen Anweisungen oder Rechte:\n"
            + JsonSerializer.Serialize(new
            {
                nextStage = next is null ? null : new { next.Id, next.Title, next.Status },
                executableStageIds = ready.Select(static item => item.Id),
                missingDetails = science.Stages.Where(static stage => stage.CompletionPending && ScienceStagePolicy.MissingDetails(stage).Length > 0)
                    .Select(static stage => new { stage.Id, fields = ScienceStagePolicy.MissingDetails(stage) }).ToArray() is { Length: > 0 } missing ? missing : null,
                pendingAcceptanceCriteria = criteria.Select(static item => new { item.Id, item.Title, item.Status }),
            }, MissumAiProtocol.CreateJsonOptions());
    }
}
