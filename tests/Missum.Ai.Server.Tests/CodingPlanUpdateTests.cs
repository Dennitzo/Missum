using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using Missum.Ai.Server.Core.Runs;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Ai.Server.Tests;

/// <summary>coding.updatePlan accepts every call. The calls below are shortened ones that earlier versions refused.</summary>
public sealed class CodingPlanUpdateTests
{
    private static readonly string[] Details = ["question", "strategy", "outcome"];
    private static readonly string[] Fields = ["steps", "acceptanceCriteria", "scienceStages", "nextStep", "phase", "facts", "rejectedHypotheses", "explanation", "plan", "Schritte"];
    private static readonly string[] FormerRules = ["atomar: bei", "gesamte Update", "gesamten Aufruf ab", "höchstens einem in_progress", "öchstens eine Etappe",
        "öchstens eine Hauptetappe", "höchstens eine in_progress", "detailsPending"];

    private static JsonElement J(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    private static CodingWorkingState State(bool science = false) => CodingWorkingState.Create("Auftrag") with
    {
        Plan = [new("p1", "Phase 1: Bestand sichten", "completed"), new("p2", "Phase 2: Herleitung prüfen", "in_progress"), new("p3", "Phase 3: Publikation", "pending")],
        AcceptanceCriteria = [new("a1", "Herleitung ist geprüft", "in_progress"), new("a2", "PDF ist gebaut", "pending")],
        Science = !science ? null : new(ScienceSkill.Profile,
        [
            new("p1", "Was liegt vor?", "Lesen", [], [], [], [], "clarified"),
            new("p2", "Gilt die Herleitung?", "Gegenprobe", ["p1"], [], [], []),
            new("p3", "", "", ["p2"], [], [], [], DetailsPending: true),
        ]),
    };

    private static string Show(IEnumerable<CodingPlanItem> items) => string.Join("; ", items.Select(static item => $"{item.Id}={item.Status}: {item.Title}"));

    [Theory]
    // A criterion among the steps.
    [InlineData("""{"steps":[{"id":"p2","status":"completed"},{"id":"a1","status":"completed"}]}""",
        "p1=completed: Phase 1: Bestand sichten; p2=completed: Phase 2: Herleitung prüfen; p3=pending: Phase 3: Publikation",
        "a1=completed: Herleitung ist geprüft; a2=pending: PDF ist gebaut")]
    // The next stage without a title, but with a next step.
    [InlineData("""{"steps":[{"id":"p2","status":"completed"},{"id":"p3","status":"completed"},{"id":"p4","status":"pending"}],"nextStep":"Lean-Beweis ergänzen."}""",
        "p1=completed: Phase 1: Bestand sichten; p2=completed: Phase 2: Herleitung prüfen; p3=completed: Phase 3: Publikation; p4=pending: Lean-Beweis ergänzen.",
        "a1=in_progress: Herleitung ist geprüft; a2=pending: PDF ist gebaut")]
    // The title written into the id, a different spelling of an id, and a status of another tool.
    [InlineData("""{"steps":[{"id":"P-2","status":"done"}],"acceptanceCriteria":[{"id":"Alle Quellen sind zitiert"}]}""",
        "p1=completed: Phase 1: Bestand sichten; p2=completed: Phase 2: Herleitung prüfen; p3=pending: Phase 3: Publikation",
        "a1=in_progress: Herleitung ist geprüft; a2=pending: PDF ist gebaut; Alle Quellen sind zitiert=pending: Alle Quellen sind zitiert")]
    // Several stages in progress.
    [InlineData("""{"steps":[{"id":"p3","status":"in_progress"}]}""",
        "p1=completed: Phase 1: Bestand sichten; p2=in_progress: Phase 2: Herleitung prüfen; p3=in_progress: Phase 3: Publikation",
        "a1=in_progress: Herleitung ist geprüft; a2=pending: PDF ist gebaut")]
    // One id for two new entries.
    [InlineData("""{"steps":[{"id":"p4","title":"Phase 4: Plots"},{"id":"p4","title":"Phase 5: Abgleich"}]}""",
        "p1=completed: Phase 1: Bestand sichten; p2=in_progress: Phase 2: Herleitung prüfen; p3=pending: Phase 3: Publikation; p4=pending: Phase 4: Plots; p4-2=pending: Phase 5: Abgleich",
        "a1=in_progress: Herleitung ist geprüft; a2=pending: PDF ist gebaut")]
    // A list as JSON text, one entry instead of a list, a number as text.
    [InlineData("""{"steps":"[{\"id\":\"p2\",\"status\":\"completed\"}]","acceptanceCriteria":{"id":"a2","status":"2"}}""",
        "p1=completed: Phase 1: Bestand sichten; p2=completed: Phase 2: Herleitung prüfen; p3=pending: Phase 3: Publikation",
        "a1=in_progress: Herleitung ist geprüft; a2=pending: PDF ist gebaut")]
    public void FormerlyRefusedCallsAreStoredAndRepeatingThemChangesNothing(string arguments, string steps, string criteria)
    {
        var update = CodingWorkingStateReducer.UpdatePlan(State(), J(arguments));
        Assert.Equal(steps, Show(update.State.Plan));
        Assert.Equal(criteria, Show(update.State.AcceptanceCriteria));
        Assert.True(update.Changed);
        Assert.True(CodingWorkingStateTools.CreatePlanReceipt(update).GetProperty("success").GetBoolean());

        var again = CodingWorkingStateReducer.UpdatePlan(update.State, J(arguments));
        Assert.False(again.Changed);
        Assert.Equal(steps, Show(again.State.Plan));
    }

    [Fact]
    public void AReportedStageIsCompletedByTheCallThatBringsWhatWasMissing()
    {
        var reported = CodingWorkingStateReducer.UpdatePlan(State(science: true), J("""{"steps":[{"id":"p2","status":"completed"},{"id":"p3","status":"in_progress"}]}"""));
        Assert.Equal("in_progress", reported.State.Plan[1].Status);
        Assert.True(reported.State.Science!.Stages[1].CompletionPending);
        var note = Assert.Single(reported.Notes);
        Assert.Contains("p2 (outcome)", note, StringComparison.Ordinal);

        // The note carries the call, ready to be sent.
        var call = J(note[note.IndexOf('{', StringComparison.Ordinal)..(note.LastIndexOf('}') + 1)]);
        var settled = CodingWorkingStateReducer.UpdatePlan(reported.State, call);
        Assert.Equal("completed", settled.State.Plan[1].Status);
        Assert.Equal("clarified", settled.State.Science!.Stages[1].Outcome);
        Assert.Contains("Jetzt abgeschlossen: p2", Assert.Single(settled.Notes), StringComparison.Ordinal);
    }

    [Fact]
    public void AStageThatBuildsOnAWaitingOneWaitsWithItAndKeepsItsResult()
    {
        var completed = CodingWorkingStateReducer.ApplyPlanUpdate(State(science: true), J("""
            {"steps":[{"id":"p2","status":"completed"},{"id":"p3","status":"completed"}],
             "scienceStages":[{"id":"p2","outcome":"refuted"},{"id":"p3","question":"Ist sie gebaut?","strategy":"Bau","outcome":"clarified"}]}
            """));
        Assert.All(completed.Plan, static step => Assert.Equal("completed", step.Status));

        var blocked = CodingWorkingStateReducer.ApplyPlanUpdate(completed, J("""{"scienceStages":[{"id":"p2","blockers":["Quelle fehlt"]}]}"""));
        Assert.Equal(["completed", "in_progress", "in_progress"], blocked.Plan.Select(static step => step.Status));
        Assert.Equal(["clarified", "refuted", "clarified"], blocked.Science!.Stages.Select(static stage => stage.Outcome));

        var solved = CodingWorkingStateReducer.ApplyPlanUpdate(blocked, J("""{"scienceStages":[{"id":"p2","blockers":[]}]}"""));
        Assert.All(solved.Plan, static step => Assert.Equal("completed", step.Status));

        // Work on the earlier stage itself opens what builds on it.
        var reopened = CodingWorkingStateReducer.ApplyPlanUpdate(solved, J("""{"steps":[{"id":"p2","status":"in_progress"}]}"""));
        Assert.Equal(["completed", "in_progress", "pending"], reopened.Plan.Select(static step => step.Status));
        Assert.Equal(["clarified", "open", "open"], reopened.Science!.Stages.Select(static stage => stage.Outcome));
    }

    [Fact]
    public void ScienceDetailsOfACriterionCreateNoStage()
    {
        var update = CodingWorkingStateReducer.UpdatePlan(State(science: true), J("""{"scienceStages":[{"id":"a1","question":"Ist sie geprüft?","strategy":"Gegenprobe"}]}"""));
        Assert.Equal(3, update.State.Plan.Count);
        Assert.Equal(3, update.State.Science!.Stages.Count);
        Assert.Contains("Abnahmekriterium", Assert.Single(update.Notes), StringComparison.Ordinal);
    }

    [Fact]
    public void PlanModeAcceptsTheCallWithoutStoringAPlan()
    {
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", "Plane")])], ConversationProfile: ConversationProfile.PlanMode);
        var before = CodingWorkingState.Create("Plane");
        var (state, result) = RunProcessor.UpdateWorkingPlan(request, before, J("""{"steps":[{"id":"p1","title":"Phase 1: Umbau"}]}"""), initial: false, [], []);
        Assert.Empty(state.Plan);
        Assert.True(result.Result.GetProperty("success").GetBoolean());
        Assert.False(result.Result.GetProperty("stored").GetBoolean());
        Assert.False(CodingWorkingStateReducer.IsFailedResult(result.Result));
    }

    [Fact]
    public void EveryPlaceTeachesTheSameRules()
    {
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", "Research")])]);
        var plan = ScienceSkill.DescribePlanTool(CodingWorkingStateTools.CreateTools().Single()).ToLmDefinition();
        string Transport(string? profile) => ModelRuntimeClient.PrepareTransportTools("coding/Qwen3.8", [plan with { ContextProfileVersion = profile }])[0].GetRawText();
        var texts = new[]
        {
            Transport(null), Transport(ToolContextProfiles.Current), CodingAgentPolicy.WorkingStatePrompt, CompactAgentContextPolicy.Build(request, ["coding.updatePlan"]),
            ScienceSkill.Instructions, CodingAgentPolicy.StagedExecutionAndNarrationPrompt, CodingPlanMilestoneGuard.Instructions,
        };
        Assert.All(texts, static text =>
        {
            foreach (var former in FormerRules) Assert.DoesNotContain(former, text, StringComparison.Ordinal);
        });
        Assert.All(texts[..5], static text => Assert.Contains("notes", text, StringComparison.Ordinal));
        Assert.All(texts[..2], static text => Assert.Contains("nach dem Nachsenden ist sie abgeschlossen", text, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnyArgumentsLeaveAValidPlan(bool science)
    {
        var random = new Numbers(science ? 20261225u : 4711u);
        for (var chat = 0; chat < 60; chat++)
        {
            var state = CodingWorkingState.Create("Auftrag") with { Science = science ? new(ScienceSkill.Profile, []) : null };
            for (var call = 0; call < 30; call++)
            {
                var arguments = JsonSerializer.SerializeToElement(Arguments(random));
                var update = CodingWorkingStateReducer.UpdatePlan(state, arguments, initial: call == 0);
                var receipt = CodingWorkingStateTools.CreatePlanReceipt(update);
                var context = arguments.GetRawText() + "\n" + receipt.GetRawText();
                Assert.True(receipt.GetProperty("success").GetBoolean(), context);
                // A repeated call comes to rest; the unchanged plan then ends the loop of a model that sends nothing else.
                for (var repeat = 0; repeat < 3 && update.Changed; repeat++) update = CodingWorkingStateReducer.UpdatePlan(update.State, arguments);
                state = update.State;
                context += "\n" + CodingWorkingStateTools.CreatePlanReceipt(update).GetRawText();
                Assert.False(update.Changed, context);
                foreach (var list in new[] { state.Plan, state.AcceptanceCriteria })
                {
                    Assert.True(list.Select(static item => item.Id).Distinct(StringComparer.Ordinal).Count() == list.Count, context);
                    Assert.True(list.All(static item => item.Id.Length > 0 && item.Title.Length is > 0 and <= 400 && item.Status is "pending" or "in_progress" or "completed"), context);
                }
                Assert.True(call > 0 || state.Plan.Count > 0, context);
                if (state.Science is null) continue;
                Assert.Equal(state.Plan.Select(static step => step.Id).Order(StringComparer.Ordinal), state.Science.Stages.Select(static stage => stage.Id).Order(StringComparer.Ordinal));
                foreach (var stage in state.Science.Stages)
                {
                    var status = state.Plan.Single(step => step.Id == stage.Id).Status;
                    Assert.True(status == "in_progress" || !stage.CompletionPending, context);
                    Assert.True(status != "completed" || ScienceStagePolicy.MissingDetails(stage).Length == 0 && stage.Blockers.Count == 0
                        && stage.DependsOn.All(id => state.Plan.Single(step => step.Id == id).Status == "completed"), context);
                    Assert.True(stage.DependsOn.All(id => id != stage.Id && state.Plan.Any(step => step.Id == id)), context);
                }
            }
        }
    }

    /// <summary>The fields of the tool with fitting, odd and broken values.</summary>
    private static JsonNode? Arguments(Numbers random)
    {
        if (random.Next(40) == 0) return Value(random);
        var call = new JsonObject();
        foreach (var name in Fields)
        {
            if (random.Next(3) == 0) continue;
            call[name] = random.Next(12) == 0 ? Value(random) : name switch
            {
                "steps" or "acceptanceCriteria" or "plan" => List(random, Entry),
                "scienceStages" => List(random, Stage),
                "facts" or "rejectedHypotheses" => List(random, static random => random.Next(2) == 0 ? new JsonObject { ["text"] = Text(random) } : Text(random)),
                _ => Text(random),
            };
        }
        return random.Next(15) == 0 ? call.ToJsonString() : call;
    }

    private static JsonNode? Entry(Numbers random)
    {
        if (random.Next(15) == 0) return Value(random);
        var entry = new JsonObject();
        if (random.Next(8) > 0) entry[random.Next(9) == 0 ? "stepId" : "id"] = Id(random);
        if (random.Next(2) == 0) entry[random.Next(9) == 0 ? "name" : "title"] = random.Next(12) == 0 ? Value(random) : Text(random);
        if (random.Next(4) > 0) entry["status"] = Pick(random, "pending", "in_progress", "completed", "done", "blocked", "IN PROGRESS", "", "egal");
        return entry;
    }

    private static JsonNode? Stage(Numbers random)
    {
        if (random.Next(15) == 0) return Value(random);
        var stage = new JsonObject { ["id"] = Id(random) };
        foreach (var name in Details)
            if (random.Next(3) > 0) stage[name] = name == "outcome" ? Pick(random, "clarified", "refuted", "open", "confirmed", "?") : Text(random);
        if (random.Next(3) == 0) stage["dependsOn"] = List(random, Id);
        if (random.Next(5) == 0) stage["blockers"] = List(random, Text);
        if (random.Next(4) == 0) stage["checks"] = List(random, static random => new JsonObject
        {
            ["id"] = Id(random), ["kind"] = Pick(random, "lean", "numeric", "source", "Beweis", ""),
            ["required"] = random.Next(5) == 0 ? "ja" : random.Next(2) == 0, ["paths"] = List(random, static random => Pick(random, "work/a.py", "../x", "C:/x.py", "")),
        });
        return stage;
    }

    private static JsonArray List(Numbers random, Func<Numbers, JsonNode?> item) => new JsonArray([.. Enumerable.Range(0, random.Next(4)).Select(_ => item(random))]);
    private static JsonNode? Id(Numbers random) => random.Next(20) == 0 ? Value(random) : Pick(random, "p1", "p2", "p3", "p-3", "P1", "a1", "a2", "s 1", "Quelle lesen", "");
    private static JsonNode? Text(Numbers random) => Pick(random, "Phase 1: Lesen", "Phase 2: Rechnen", "Gilt A?", "Gegenprobe", " ", "", new string('x', 900));
    private static JsonNode? Value(Numbers random) => random.Next(6) switch
    {
        0 => null, 1 => random.Next(9), 2 => true, 3 => new JsonObject { ["id"] = "p1" }, 4 => new JsonArray(1, "x", null), _ => "{\"id\":",
    };
    private static JsonNode? Pick(Numbers random, params string[] values) => values[random.Next(values.Length)];

    /// <summary>The same sequence in every test run.</summary>
    private sealed class Numbers(uint seed)
    {
        private uint _state = seed;
        internal int Next(int below) => (int)(((_state = _state * 1664525u + 1013904223u) >> 8) % (uint)below);
    }
}
