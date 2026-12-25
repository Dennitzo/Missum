using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Ai.Server.Core.Coding;

internal static class CodingWorkingStateTools
{
    internal const string PlanTool = "coding.updatePlan";
    internal static IReadOnlyList<AgentToolSpec> CreateTools() =>
    [
        Tool(PlanTool, "Speichere den Arbeitsplan dieses Laufs: steps sind die Etappen, acceptanceCriteria die Abnahmekriterien. "
            + "Codex- und Science-Hauptläufe beginnen damit; weitere Werkzeuge dürfen im selben Zug folgen. Beide Listen dürfen gemeinsam in einem Aufruf stehen. "
            + "Sende nur neue oder geänderte Einträge: neue mit id und title, gespeicherte mit id und status; ihr Originaltitel bleibt. "
            + "Ohne status beginnen neue Einträge als pending, gespeicherte behalten ihren. Nicht genannte Einträge und Felder bleiben erhalten. "
            + "Jeder Aufruf wird angenommen und alles Verwertbare gespeichert; notes nennt, was angepasst wurde oder noch fehlt. Sende dann nur diese Angaben nach, nicht den ganzen Plan. "
            + "storedSteps und storedAcceptanceCriteria zeigen immer den vollständigen geordneten Plan einschließlich erledigter Etappen; nutze diese Fassung für weitere Planung und Darstellung. "
            + "Benenne neue Etappen fortlaufend ab eins als Phase 1: Inhalt, Phase 2: Inhalt. "
            + "Aktualisiere nach jeder Phase oder jedem Meilenstein nach dem tatsächlichen Arbeitsstand; mehrere erledigte Etappen dürfen gemeinsam abgeschlossen werden. "
            + "Üblich ist eine Etappe in_progress, mehrere nur bei tatsächlich paralleler Arbeit. Kriterien niemals umdeuten. "
            + "facts und rejectedHypotheses enthalten kurze fachliche Befunde als text; die letzten zwölf je Liste bleiben aktiv. explanation nennt bei Bedarf den Grund eines Rücksprungs. "
            + "Neue unabhängige Aufträge starten mit leeren Listen, offene Science-Pläne derselben Sitzung bleiben erhalten. "
            + "Der Plan ersetzt keine Ausführung; phase=final erklärt nichts für erledigt.",
            $$$"""{"steps":{{{Entries}}},"acceptanceCriteria":{{{Entries}}},"facts":{{{Findings}}},"rejectedHypotheses":{{{Findings}}},"explanation":{"type":"string","minLength":1,"maxLength":2000},"nextStep":{"type":"string","minLength":1,"maxLength":1000},"phase":{"type":"string","enum":["planning","exploration","editing","review","final","error_recovery","unknown"]}}""", []),
    ];

    // The bounds only keep a model that repeats itself from writing an endless list; Missum accepts any length.
    private const string Entries = """{"type":"array","minItems":1,"maxItems":64,"items":{"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","minLength":1,"maxLength":80},"title":{"type":"string","minLength":1,"maxLength":400,"description":"Für neue Einträge; bei gespeicherten weglassen, der Originaltitel bleibt erhalten."},"status":{"type":"string","enum":["pending","in_progress","completed"],"description":"Ohne Angabe sind neue Einträge pending, gespeicherte behalten ihren Status."}},"required":["id"]}}""";
    private const string Findings = """{"type":"array","maxItems":12,"items":{"type":"object","additionalProperties":false,"properties":{"text":{"type":"string","minLength":1,"maxLength":600}},"required":["text"]}}""";

    internal static JsonElement CreatePlanReceipt(CodingPlanUpdate update)
    {
        // A call can contain a single status delta. Its receipt must still carry
        // the complete ordered plan, so both the model and native clients can
        // render the canonical plan without replacing it with the last delta.
        var (state, input) = (update.State, update.Input);
        var receipt = new Dictionary<string, object?>
        {
            ["success"] = true,
            ["changed"] = update.Changed,
            ["phase"] = state.Phase,
            ["stateRevision"] = state.Sequence,
            ["storedSteps"] = state.Plan,
            ["storedAcceptanceCriteria"] = state.AcceptanceCriteria,
        };
        if (update.Notes.Count > 0) receipt["notes"] = update.Notes;
        if (input.HasNextStep) receipt["nextStep"] = state.NextStep;
        var messages = new List<string>();
        if (update.Initial) messages.Add("Arbeitsplan bestätigt. " + NextStage(state));
        else if (!update.Changed) messages.Add(CodingPlanProgressGuard.UnchangedMessage(state));
        if (state.Science is not null)
        {
            receipt["scienceStages"] = state.Science.Stages;
            var pending = state.Science.Stages.Where(static stage => stage.DetailsPending).Select(static stage => new
            {
                stage.Id,
                missingFields = ScienceStagePolicy.MissingDetails(stage).Where(static field => field != "outcome").ToArray(),
            }).ToArray();
            if (pending.Length > 0)
            {
                receipt["pendingScienceDetails"] = pending;
                messages.Add("Leitfrage oder Prüfstrategie der unter pendingScienceDetails genannten Etappen sind noch offen; "
                    + "sende sie spätestens mit dem Abschluss der jeweiligen Etappe.");
            }
        }
        if (messages.Count > 0) receipt["message"] = string.Join(" ", messages);
        if (update.StepIds.Count > 0) receipt["updatedSteps"] = Changes(state.Plan, update.StepIds);
        if (update.CriterionIds.Count > 0) receipt["updatedAcceptanceCriteria"] = Changes(state.AcceptanceCriteria, update.CriterionIds);
        if (input.Facts is { } facts) receipt["factsReceived"] = facts.Count;
        if (input.RejectedHypotheses is { } rejected) receipt["rejectedHypothesesReceived"] = rejected.Count;
        return Readable(receipt);

        static object Changes(IReadOnlyList<CodingPlanItem> items, IReadOnlyCollection<string> ids) =>
            items.Where(item => ids.Contains(item.Id)).Select(static item => new { id = item.Id, status = item.Status }).ToArray();
    }

    /// <summary>
    /// Plan mode writes its plan into the answer. The call is accepted without an effect; stored=false tells the app that
    /// this receipt carries no plan to show.
    /// </summary>
    internal static JsonElement CreatePlanModeReceipt() => Readable(new
    {
        success = true, changed = false, stored = false,
        message = "Im Planmodus steht der Plan in deiner Antwort; ein Arbeitsplan wird hier nicht gespeichert. "
            + "Untersuche weiter und halte die Etappen in der Antwort fest.",
    });

    /// <summary>The stage to work on now, in words for the model.</summary>
    internal static string NextStage(CodingWorkingState state)
    {
        if (state.Plan.Count == 0) return "Es ist noch keine Etappe gespeichert; lege sie in steps mit id und title an.";
        var open = state.Plan.Where(static item => item.Status != "completed").ToArray();
        if (open.Length == 0) return "Alle Etappen sind abgeschlossen.";
        // Work that is reported as done only waits for what the notes name.
        var next = open.Where(item => state.Science?.Stages.Any(stage => stage.Id == item.Id && stage.CompletionPending) != true)
            .OrderBy(static item => item.Status != "in_progress").FirstOrDefault();
        return next is null ? "Offen sind nur noch die unter notes genannten Punkte." : $"Arbeite jetzt an „{next.Id}“ weiter: {next.Title}";
    }

    // The model reads the receipt as it is written: umlauts instead of \u codes.
    private static JsonElement Readable<T>(T receipt) => JsonSerializer.Deserialize<JsonElement>(ToolResultJson.Serialize(receipt));

    private static AgentToolSpec Tool(string name, string description, string properties, string[] required)
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = JsonSerializer.Deserialize<JsonElement>(properties),
            required, additionalProperties = false,
        });
        return new(name, description, ToolRiskClass.ReadOnly, true, schema, required.ToHashSet(StringComparer.Ordinal),
            schema.GetProperty("properties").EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal));
    }
}
