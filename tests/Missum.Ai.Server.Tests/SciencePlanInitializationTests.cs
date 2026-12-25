using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class SciencePlanInitializationTests
{
    private static readonly string[] IncompleteStageIds = ["q1", "q2", "q3", "q6"];
    private static CodingWorkingState Start() => CodingWorkingState.Create("Prüfe den vollständigen Forschungsauftrag.")
        with { Science = new(ScienceSkill.Profile, []) };
    private static JsonElement J(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static CodingWorkingState Apply(CodingWorkingState state, string value) =>
        CodingWorkingStateReducer.ApplyPlanUpdate(state, J(value));
    [Fact]
    public void PartialInitialScienceMetadataNeverDiscardsTheRestOfThePlan()
    {
        // Shape observed in De-Broglie-Bohm: six steps, a missing question and
        // omitted scienceStages for q2/q3/q6. Preserve the plan without inventing
        // any omitted question, strategy, requirement or verification.
        const string input = """
            {"steps":[
              {"id":"q1","title":"Publikation prüfen","status":"in_progress"},
              {"id":"q2","title":"Annahmen abgrenzen"},{"id":"q3","title":"Herleitung überprüfen"},
              {"id":"q4","title":"Numerisch gegenprüfen"},{"id":"q5","title":"Ergebnisse einarbeiten"},
              {"id":"q6","title":"Offene Grenzen dokumentieren"}],
             "scienceStages":[{"id":"q1","strategy":"Gezielte Lektüre"},
              {"id":"q4","question":"Stimmen Grenzfälle überein?","strategy":"Unabhängige Rechnung"},
              {"id":"q5","question":"Ist der Text nachvollziehbar?","strategy":"Publikation lesen"}]}
            """;
        var update = CodingWorkingStateReducer.UpdatePlan(Start(), J(input));
        var state = update.State;
        Assert.Equal(6, state.Plan.Count);
        Assert.Equal(6, state.Science!.Stages.Count);
        var incomplete = state.Science.Stages.Where(stage => stage.DetailsPending).OrderBy(stage => stage.Id).ToArray();
        Assert.Equal(IncompleteStageIds, incomplete.Select(stage => stage.Id));
        Assert.Empty(incomplete[0].Question);
        Assert.Equal("Gezielte Lektüre", incomplete[0].Strategy);
        Assert.All(incomplete.Skip(1), stage => { Assert.Empty(stage.Question); Assert.Empty(stage.Strategy); Assert.Empty(stage.Checks); });
        Assert.All(state.Plan.Skip(1), step => Assert.Equal("pending", step.Status));
        var receipt = CodingWorkingStateTools.CreatePlanReceipt(update);
        Assert.True(receipt.GetProperty("success").GetBoolean());
        Assert.Equal(6, receipt.GetProperty("storedSteps").GetArrayLength());
        Assert.Equal(4, receipt.GetProperty("pendingScienceDetails").GetArrayLength());
        Assert.Contains("noch offen", receipt.GetProperty("message").GetString());
    }

    [Fact]
    public void APlainPlanCanBeStoredButCannotClaimScientificCompletionWithoutExplicitDetails()
    {
        var state = Apply(Start(), """{"steps":[{"id":"s","title":"Aussage prüfen"}],"acceptanceCriteria":[{"id":"a","title":"Gültigkeitsbereich dokumentiert"}]}""");
        Assert.Equal("pending", Assert.Single(state.Plan).Status);
        Assert.Equal("pending", Assert.Single(state.AcceptanceCriteria).Status);
        var stage = Assert.Single(state.Science!.Stages);
        Assert.True(stage.DetailsPending);
        Assert.Empty(stage.Question);
        Assert.Empty(stage.Strategy);
        var update = CodingWorkingStateReducer.UpdatePlan(state, J("""
            {"steps":[{"id":"s","status":"completed"}],
             "scienceStages":[{"id":"s","outcome":"clarified"}]}
            """));
        // The update is stored; only the completion waits for the two details the note asks for.
        Assert.Contains("s (question, strategy)", Assert.Single(update.Notes), StringComparison.Ordinal);
        Assert.Contains("""{"scienceStages":[{"id":"s","question":"…","strategy":"…"}]}""", update.Notes[0], StringComparison.Ordinal);
        Assert.Equal("in_progress", update.State.Plan[0].Status);
        Assert.True(update.State.Science!.Stages[0].CompletionPending);
        Assert.Equal("clarified", update.State.Science.Stages[0].Outcome);
        var finished = CodingWorkingStateReducer.UpdatePlan(update.State,
            J("""{"scienceStages":[{"id":"s","question":"Gilt die Aussage?","strategy":"Gegenrechnung"}]}"""));
        Assert.Equal("completed", finished.State.Plan[0].Status);
        Assert.False(finished.State.Science!.Stages[0].CompletionPending);
        Assert.Contains("Jetzt abgeschlossen: s.", finished.Notes);
    }

    [Fact]
    public void ExplicitDetailsMayBeCompletedIncrementallyWithoutLosingDeclaredRequiredChecks()
    {
        var state = Apply(Start(), """
            {"steps":[{"id":"s","title":"Grenzfall prüfen","status":"in_progress"}],
             "scienceStages":[{"id":"s","strategy":"Numerische Gegenrechnung", "checks":[{"id":"n","kind":"numeric","required":true}]}]}
            """);
        Assert.True(state.Science!.Stages[0].DetailsPending);
        state = Apply(state, """{"scienceStages":[{"id":"s","question":"Gilt das Ergebnis im Grenzfall?"}]}""");
        Assert.False(state.Science!.Stages[0].DetailsPending);
        Assert.True(Assert.Single(state.Science.Stages[0].Checks).Required);
        var weakened = CodingWorkingStateReducer.UpdatePlan(state, J("""{"scienceStages":[{"id":"s","checks":[{"id":"n","kind":"numeric","required":false}]}]}"""));
        Assert.False(weakened.Changed);
        Assert.Contains("bleibt unverändert Pflicht", Assert.Single(weakened.Notes), StringComparison.Ordinal);
        state = Apply(state, """
            {"steps":[{"id":"s","status":"completed"}],
             "scienceStages":[{"id":"s","outcome":"clarified","checks":[{"id":"n","kind":"numeric","required":true}]}]}
            """);
        Assert.Equal("completed", state.Plan[0].Status);
        Assert.Equal("clarified", ScienceSkill.ResultOutcome(state));
    }

    [Fact]
    public void AnUnusablePartNeverCostsTheRestOfTheUpdate()
    {
        var state = Apply(Start(), """{"steps":[{"id":"s","title":"Untersuchen","status":"in_progress"},{"id":"t","title":"Danach"}]}""");
        var update = CodingWorkingStateReducer.UpdatePlan(state, J("""
            {"scienceStages":[{"id":"s","question":"Gilt das Ergebnis?","strategy":"Gegenrechnung","outcome":"vielleicht"},
                              {"id":"t","question":"Was folgt daraus?"},{"id":"neu","question":"Welche Grenzen bleiben?"},{"id":"fremd","outcome":"open"}]}
            """));
        var kept = update.State;
        Assert.Contains(update.Notes, note => note.Contains("„vielleicht“ von „s“ ist unbekannt", StringComparison.Ordinal));
        Assert.Contains(update.Notes, note => note.Contains("„fremd“ steht nicht in steps", StringComparison.Ordinal));
        // A stage that is only named here becomes a step with its question as title.
        Assert.Equal(new CodingPlanItem("neu", "Welche Grenzen bleiben?", "pending"), kept.Plan[^1]);
        Assert.Equal(3, kept.Plan.Count);
        var first = kept.Science!.Stages.Single(stage => stage.Id == "s");
        Assert.Equal("Gilt das Ergebnis?", first.Question);
        Assert.Equal("Gegenrechnung", first.Strategy);
        Assert.False(first.DetailsPending);
        Assert.Equal("open", first.Outcome);
        Assert.True(kept.Science.Stages.Single(stage => stage.Id == "t").DetailsPending);
        Assert.Equal(state.Plan.Select(step => step.Status), kept.Plan.Take(2).Select(step => step.Status));
        Assert.True(kept.Sequence > state.Sequence);
        var completed = Apply(kept, """{"steps":[{"id":"s","status":"completed"}],"scienceStages":[{"id":"s","outcome":"clarified"}]}""");
        Assert.Equal("completed", completed.Plan[0].Status);
    }

    [Fact]
    public void EmptyDetailsStayOpenAndThePendingMarkerCannotBeForged()
    {
        var state = Apply(Start(), """{"steps":[{"id":"s","title":"Untersuchen"}]}""");
        state = Apply(state, """{"scienceStages":[{"id":"s","question":null,"strategy":" "}]}""");
        state = Apply(state, """{"scienceStages":[{"id":"s","detailsPending":false,"completionPending":true}]}""");
        Assert.False(state.Science!.Stages[0].CompletionPending);
        Assert.Empty(state.Science!.Stages[0].Question);
        Assert.True(state.Science.Stages[0].DetailsPending);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("analytic")]
    [InlineData("lean")]
    [InlineData("numeric")]
    [InlineData("plot")]
    [InlineData("publication")]
    public void DeclaredChecksDoNotRequireProofIdentifiersForPlanUpdates(string kind)
    {
        var state = Configure(kind);
        var completed = Apply(state, """
            {"steps":[{"id":"s","status":"completed"}],"scienceStages":[{"id":"s","outcome":"clarified"}]}
            """);
        Assert.Equal("completed", completed.Plan[0].Status);
        Assert.Equal("clarified", ScienceSkill.ResultOutcome(completed));
        Assert.Empty(completed.Evidence);
    }

    [Fact]
    public void RetiredCheckEvidenceIsIgnored()
    {
        var update = CodingWorkingStateReducer.UpdatePlan(Configure("publication"), J("""
            {"scienceStages":[{"id":"s","checks":[{"id":"check","kind":"publication","required":true,"evidenceIds":[]}]}]}
            """));
        Assert.False(update.Changed);
        Assert.Empty(update.Notes);
        Assert.Equal("in_progress", update.State.Plan[0].Status);
    }

    [Theory]
    [InlineData("{\"success\":true,\"verificationStatus\":\"ProcessFailed\"}")]
    [InlineData("{\"success\":true,\"verificationStatus\":\"ProcessSucceeded\",\"runs\":[{\"success\":true,\"exitCode\":2}]}")]
    [InlineData("{\"success\":true,\"verificationStatus\":\"ProcessSucceeded\",\"runs\":[{\"success\":false,\"exitCode\":0}]}")]
    public void ContradictoryMathManifestStillRecordsTheActualProcessFailure(string manifest)
    {
        var state = CodingWorkingStateReducer.ObserveToolResult(Configure("numeric"), new("actual-result", "math.numeric", J("{}")), manifest);
        Assert.False(Assert.Single(state.Evidence).Success);
        Assert.Equal("error_recovery", state.Phase);
        Assert.Equal("math.numeric", Assert.Single(state.Failures).Tool);
        Assert.Equal("in_progress", state.Plan[0].Status);
    }

    [Fact]
    public void CompletionNamesAllMissingScientificFieldsTogether()
    {
        var state = Apply(Start(), """
            {"steps":[{"id":"s","title":"Phase 1: Prüfen","status":"in_progress"}]}
            """);
        state = CodingWorkingStateReducer.ObserveToolResult(state, new("read", "coding.read", J("""{"path":"Publikation.md"}""")),
            """{"success":true,"path":"Publikation.md","content":"Originaltext"}""");
        var update = CodingWorkingStateReducer.UpdatePlan(state, J("""{"steps":[{"id":"s","status":"completed"}]}"""));
        Assert.Contains("s (question, strategy, outcome)", Assert.Single(update.Notes), StringComparison.Ordinal);
        Assert.Equal("in_progress", update.State.Plan[0].Status);
        Assert.Empty(update.State.Science!.Stages[0].Question);
        // Another status withdraws the reported completion.
        var withdrawn = Apply(update.State, """{"steps":[{"id":"s","status":"pending"}]}""");
        Assert.Equal("pending", withdrawn.Plan[0].Status);
        Assert.False(withdrawn.Science!.Stages[0].CompletionPending);
    }

    [Fact]
    public void PendingDetailsSurviveCheckpointAndContinuationWhileLegacyConfiguredStagesRemainCompatible()
    {
        var state = Apply(Start(), """{"steps":[{"id":"s","title":"Prüfen"}]}""");
        var checkpoint = new AgentRunCheckpoint([], 0, 0, 0, 0, WorkingState: state);
        var restored = JsonSerializer.Deserialize<AgentRunCheckpoint>(JsonSerializer.Serialize(checkpoint, MissumAiProtocol.CreateJsonOptions()), MissumAiProtocol.CreateJsonOptions())!;
        Assert.True(CodingSessionContext.ContinueWorkingState(restored, "Fortsetzen", science: true)!.Science!.Stages[0].DetailsPending);
        const string legacy = """{"id":"old","question":"Frage","strategy":"Strategie","dependsOn":[],"checks":[],"openQuestions":[],"blockers":[],"outcome":"open"}""";
        Assert.False(JsonSerializer.Deserialize<ScienceStage>(legacy, MissumAiProtocol.CreateJsonOptions())!.DetailsPending);
    }

    private static CodingWorkingState Configure(string kind) => Apply(Start(), JsonSerializer.Serialize(new
    {
        steps = new[] { new { id = "s", title = "Prüfen", status = "in_progress" } },
        scienceStages = new[] { new { id = "s", question = "Gilt die Aussage?", strategy = "Unabhängig prüfen", checks = new[] { new { id = "check", kind, required = true } } } },
    }));
}
