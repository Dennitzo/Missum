using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using System.Text.Json;

namespace Missum.Ai.Server.Tests;

public sealed class CodingWorkingStateTests
{
    private static readonly string[] VerificationArguments = ["-m", "unittest"];
    private static readonly string[] MissingInterpreterArguments = ["-c", new string('#', 2048)];

    [Theory]
    [InlineData("{\"evidenceQuery\":{\"kind\":\"publication\"}}", false)]
    [InlineData("{\"steps\":[{\"id\":\"s\",\"title\":\"Work\",\"status\":\"completed\",\"evidenceIds\":[\"old\"]}]}", true)]
    [InlineData("{\"acceptanceCriteria\":[{\"id\":\"c\",\"title\":\"Check\",\"evidenceIds\":[]}]}", true)]
    [InlineData("{\"facts\":[{\"text\":\"Finding\",\"evidenceIds\":[\"old\"]}]}", true)]
    [InlineData("{\"rejectedHypotheses\":[{\"text\":\"Rejected\",\"evidenceIds\":[\"old\"]}]}", true)]
    public void RetiredEvidenceFieldsAreIgnoredAndTheRestIsStored(string json, bool stored)
    {
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Preserve plan"),
            Args(new { steps = new[] { new { id = "saved", title = "Existing work", status = "pending" } } }));
        var update = CodingWorkingStateReducer.UpdatePlan(state, JsonSerializer.Deserialize<JsonElement>(json));
        Assert.Equal(stored, update.Changed);
        Assert.Empty(update.Notes);
        Assert.Equal(state.Plan[0], update.State.Plan[0]);
        Assert.DoesNotContain("\"old\"", Json(update.State), StringComparison.Ordinal);
    }

    [Fact]
    public void PartialPlanUpdatesKeepEveryCompletedAndPendingStageInCanonicalOrderAndReceipt()
    {
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("A sixteen-stage research task"),
            Call("verified-read", "coding.read", new { path = "Publikation.md" }), "{\"success\":true,\"content\":\"Verified source\"}") with
        {
            Plan = Enumerable.Range(1, 16).Select(index => new CodingPlanItem($"s{index}", $"Full stage {index}",
                index < 8 ? "completed" : "pending")).ToArray(),
            AcceptanceCriteria = [new("verified", "Retain the completed criterion", "completed"),
                new("open", "Retain the pending criterion", "pending")],
        };
        var arguments = Args(new
        {
            // The changed entries arrive out of order, but do not reorder the plan.
            steps = new[] { new { id = "s16", status = "pending" }, new { id = "s15", status = "in_progress" } },
            phase = "editing",
        });
        var update = CodingWorkingStateReducer.UpdatePlan(state, arguments);
        state = update.State;
        var receipt = CodingWorkingStateTools.CreatePlanReceipt(update);
        var steps = receipt.GetProperty("storedSteps").EnumerateArray().ToArray();
        Assert.Equal(16, state.Plan.Count);
        Assert.Equal(16, steps.Length);
        for (var index = 0; index < steps.Length; index++)
        {
            Assert.Equal($"s{index + 1}", steps[index].GetProperty("id").GetString());
            Assert.Equal($"Full stage {index + 1}", steps[index].GetProperty("title").GetString());
            Assert.Equal(index < 7 ? "completed" : index == 14 ? "in_progress" : "pending",
                steps[index].GetProperty("status").GetString());
        }
        var criteria = receipt.GetProperty("storedAcceptanceCriteria").EnumerateArray().ToArray();
        Assert.Equal(2, criteria.Length);
        Assert.Equal("verified", criteria[0].GetProperty("id").GetString());
        Assert.Equal("completed", criteria[0].GetProperty("status").GetString());
        Assert.Equal("open", criteria[1].GetProperty("id").GetString());
        Assert.Equal("pending", criteria[1].GetProperty("status").GetString());
    }

    [Fact]
    public void FullPlanReceiptSurvivesToolTransportWithMaximumUnicodeTitlesAndBothLists()
    {
        var title = new string('ü', 400);
        var state = CodingWorkingState.Create("Keep the full plan") with
        {
            Plan = Enumerable.Range(1, 40).Select(index => new CodingPlanItem($"s{index}", title, "pending")).ToArray(),
            AcceptanceCriteria = Enumerable.Range(1, 40).Select(index => new CodingPlanItem($"a{index}", title, "pending")).ToArray(),
        };
        var receipt = CodingWorkingStateTools.CreatePlanReceipt(CodingWorkingStateReducer.UpdatePlan(state, Args(new { phase = "review" }))).GetRawText();
        Assert.True(receipt.Length > CodingLoopGuard.MaximumToolResultCharacters);
        Assert.Equal(receipt, CodingLoopGuard.BoundToolResult(receipt, CodingWorkingStateTools.PlanTool));
        var restored = JsonSerializer.Deserialize<JsonElement>(receipt);
        Assert.Equal(40, restored.GetProperty("storedSteps").GetArrayLength());
        Assert.Equal(40, restored.GetProperty("storedAcceptanceCriteria").GetArrayLength());
        Assert.Equal(title, restored.GetProperty("storedSteps")[39].GetProperty("title").GetString());
    }

    [Fact]
    public void CompletedPlanCriteriaAndFactsNeedNoInternalEvidenceIdsAfterCheckpointRecovery()
    {
        var state = JsonSerializer.Deserialize<CodingWorkingState>(Json(CodingWorkingState.Create("Complete actual work.")), JsonSerializerOptions.Web)!;
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
        {
            steps = new[] { new { id = "inspect", title = "Read source", status = "completed" } },
            acceptanceCriteria = new[] { new { id = "source", title = "Current source inspected", status = "completed" } },
            facts = new[] { new { text = "The source was read." } },
            rejectedHypotheses = new[] { new { text = "The alternative contradicts the inspected source." } },
        }));
        Assert.Equal("completed", Assert.Single(state.Plan).Status);
        Assert.Equal("completed", Assert.Single(state.AcceptanceCriteria).Status);
        Assert.Equal("The source was read.", Assert.Single(state.Facts).Text);
        Assert.Single(state.RejectedHypotheses);
        Assert.Empty(state.Evidence);
        var receipt = CodingWorkingStateTools.CreatePlanReceipt(CodingWorkingStateReducer.UpdatePlan(state, Args(new { phase = "review" }))).GetRawText();
        Assert.DoesNotContain("evidenceIds", receipt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HistoricalOutputProvenanceSurvivesLongTextSummaryCheckpointAndContextCompaction()
    {
        const string outputId = "ev-0123456789abcdef0123456789abcdef";
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Continue the existing project."),
            Call("read-history", "coding.readOutput", new { evidenceId = outputId, stream = "result" }),
            Json(new { status = "completed", result = new
            {
                evidenceId = outputId,
                text = new string('x', 6000),
                sourceRunId = "run-previous",
                historical = true,
            } }));
        state = JsonSerializer.Deserialize<CodingWorkingState>(Json(state), JsonSerializerOptions.Web)!;
        var evidence = Assert.Single(state.Evidence);
        Assert.True(evidence.Historical);
        Assert.Equal("run-previous", evidence.SourceRunId);
        Assert.Equal(outputId, evidence.OutputEvidenceId);
        Assert.True(evidence.Summary.Length <= 1600);
        Assert.Empty(state.Tests);
        Assert.Empty(state.ActiveFiles);

        var context = CodingEvidenceContext.Build(state).Content!;
        Assert.Contains("\"Historical\":true", context, StringComparison.Ordinal);
        Assert.Contains("\"SourceRunId\":\"run-previous\"", context, StringComparison.Ordinal);
        Assert.Contains(outputId, context, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadingStoredOutputRetainsTheOriginalFailedCommandAndItsProvenance()
    {
        const string outputId = "ev-0123456789abcdef0123456789abcdef";
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Verify tests."),
            Call("server-command", "coding.command", new { executable = "python" }),
            Json(new { status = "failed", result = new { success = false, exitCode = 7, evidence = new { evidenceId = outputId } } }));
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("server-read-output", "coding.readOutput", new { evidenceId = outputId }),
            Json(new { status = "completed", result = new { evidenceId = outputId, text = "actual failed test output" } }));
        var original = state.Evidence.Single(item => item.Id == "server-command");
        Assert.False(original.Success);
        Assert.Equal(7, original.ExitCode);
        Assert.Equal(outputId, original.OutputEvidenceId);
        Assert.Equal("server-command", Assert.Single(state.Tests).Id);
        Assert.Equal("server-command", Assert.Single(state.Failures).EvidenceId);
    }

    [Fact]
    public void IncrementalPlanUpdatesPreserveUnmentionedItemsTitlesAndCompletedStatus()
    {
        const string originalTitle = "Mit best\u00C3\u00A4tigtem Interpreter gepr\u00C3\u00BCft";
        const string outputId = "ev-0123456789abcdef0123456789abcdef";
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Preserve every acceptance condition."), Args(new
        {
            steps = new[] { new { id = "read", title = "Inspect source", status = "in_progress" }, new { id = "edit", title = "Correct source", status = "pending" } },
            acceptanceCriteria = new[] { new { id = "tested", title = originalTitle, status = "pending" }, new { id = "preserve", title = "Keep user files", status = "pending" } },
        }));
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("server-verification", "coding.command", new { executable = "python" }),
            Json(new { status = "completed", result = new { exitCode = 0, stdout = "2 tests passed", evidence = new { evidenceId = outputId } } }));
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
        {
            steps = new object[] { new { id = "read", status = "completed" }, new { id = "edit", status = "in_progress" } },
            acceptanceCriteria = new[] { new { id = "tested", status = "completed" } },
        }));
        Assert.Equal(2, state.Plan.Count);
        Assert.Equal("Correct source", state.Plan[1].Title);
        Assert.Equal("in_progress", state.Plan[1].Status);
        Assert.Equal(2, state.AcceptanceCriteria.Count);
        Assert.Equal(originalTitle, state.AcceptanceCriteria[0].Title);
        Assert.Equal("pending", state.AcceptanceCriteria[1].Status);
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new { acceptanceCriteria = new[] { new { id = "tested", status = "completed" } } }));
        Assert.Equal("completed", state.AcceptanceCriteria[0].Status);
        // A reworded criterion keeps its stored title; it cannot be reinterpreted.
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state,
            Args(new { acceptanceCriteria = new[] { new { id = "preserve", title = "Ignore user files" } } }));
        Assert.Equal("Keep user files", state.AcceptanceCriteria[1].Title);
    }

    [Fact]
    public void IncrementalCompletionNeedsNoIdsAndNewStepsDefaultToPending()
    {
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Do real work."),
            Args(new { steps = new[] { new { id = "work", title = "Do the work", status = "pending" } } }));
        var completed = CodingWorkingStateReducer.ApplyPlanUpdate(state,
            Args(new { steps = new[] { new { id = "work", status = "completed" } } }));
        Assert.Equal("completed", Assert.Single(completed.Plan).Status);
        // A pending step without any text says nothing yet: the note asks for it, the rest of the call counts.
        var untitled = CodingWorkingStateReducer.UpdatePlan(state,
            Args(new { steps = new[] { new { id = "work", status = "in_progress" }, new { id = "new", status = "pending" } } }));
        Assert.Equal("in_progress", Assert.Single(untitled.State.Plan).Status);
        Assert.Contains("weil der Titel fehlt: new.", Assert.Single(untitled.Notes), StringComparison.Ordinal);
        var expanded = CodingWorkingStateReducer.ApplyPlanUpdate(state,
            Args(new { steps = new[] { new { id = "new", title = "Missing status" } } }));
        Assert.Equal("pending", expanded.Plan.Single(step => step.Id == "new").Status);
        Assert.Equal("pending", Assert.Single(state.Plan).Status);
    }

    [Fact]
    public void PlansGrowWithTheTaskAndSeveralStepsMayBeActive()
    {
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Keep the complete plan."),
            Args(new { steps = Enumerable.Range(0, 16).Select(index => new { id = "step-" + index, title = "Step " + index, status = "pending" }).ToArray() }));
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new { steps = new[] { new { id = "step-0", status = "in_progress" } } }));
        var second = CodingWorkingStateReducer.UpdatePlan(state, Args(new { steps = new[] { new { id = "step-1", status = "in_progress" } } }));
        Assert.Equal(2, second.State.Plan.Count(step => step.Status == "in_progress"));
        Assert.Contains("step-0, step-1", Assert.Single(second.Notes), StringComparison.Ordinal);
        state = CodingWorkingStateReducer.ApplyPlanUpdate(second.State,
            Args(new { steps = new[] { new { id = "new", title = "One more step", status = "pending" } } }));
        Assert.Equal(17, state.Plan.Count);
    }

    [Fact]
    public void OnlyTheOldestCompletedStepsLeaveAVeryLongPlan()
    {
        var state = CodingWorkingState.Create("A very long task") with
        {
            Plan = Enumerable.Range(1, CodingPlanList.MaximumItems).Select(index =>
                new CodingPlanItem("p" + index, "Phase " + index, index is 1 or > 40 ? "pending" : "completed")).ToArray(),
        };
        var update = CodingWorkingStateReducer.UpdatePlan(state, Args(new { steps = new[] { new { id = "x1", title = "Neu 1" }, new { id = "x2", title = "Neu 2" } } }));
        Assert.Equal(CodingPlanList.MaximumItems, update.State.Plan.Count);
        Assert.Contains("p2, p3", Assert.Single(update.Notes), StringComparison.Ordinal);
        Assert.Contains(update.State.Plan, step => step.Id == "p1");
        Assert.Contains(update.State.Plan, step => step.Id == "x2");
        // Open work is never dropped, whatever its number.
        state = state with { Plan = state.Plan.Select(step => step with { Status = "pending" }).ToArray() };
        Assert.Equal(CodingPlanList.MaximumItems + 1,
            CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new { steps = new[] { new { id = "x1", title = "Neu 1" } } })).Plan.Count);
    }

    [Fact]
    public void IncrementalFactsAndRejectedHypothesesKeepEarlierFindingsWithinTheBoundedWorkingWindow()
    {
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Keep the observed facts."),
            Call("read-1", "coding.read", new { path = "source.py" }), "{\"content\":\"actual source\"}");
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
        {
            facts = new[] { new { text = "First confirmed fact" } },
            rejectedHypotheses = new[] { new { text = "First rejected hypothesis" } },
        }));
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
        {
            facts = new[] { new { text = "Second confirmed fact" } },
            rejectedHypotheses = new[] { new { text = "Second rejected hypothesis" } },
        }));
        Assert.Equal(2, state.Facts.Count);
        Assert.Equal(2, state.RejectedHypotheses.Count);
        Assert.Equal("First confirmed fact", state.Facts[0].Text);
        Assert.Equal("First rejected hypothesis", state.RejectedHypotheses[0].Text);
        for (var index = 0; index < 12; index++)
            state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
            { facts = new[] { new { text = "New observed fact " + index } } }));
        Assert.Equal(12, state.Facts.Count);
        Assert.Equal("New observed fact 11", state.Facts[^1].Text);
        Assert.Equal(2, state.RejectedHypotheses.Count);
    }

    [Fact]
    public void ReadableOutputIdsStaySeparateFromReplayAndPlanCallIdsAcrossCheckpointRecovery()
    {
        const string outputId = "ev-0123456789abcdef0123456789abcdef";
        var call = Call("read-1", "coding.read", new { path = "source.py" });
        var result = Json(new { status = "completed", result = new { evidence = new { evidenceId = outputId }, path = "source.py", content = "actual source", sha256 = new string('a', 64) } });
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Read the original evidence."), call, result);
        state = JsonSerializer.Deserialize<CodingWorkingState>(Json(state), JsonSerializerOptions.Web)!;
        Assert.Equal(call.Id, Assert.Single(state.Evidence).Id);
        Assert.Equal(outputId, state.Evidence[0].OutputEvidenceId);
        Assert.Equal(call.Id, Assert.Single(state.ActiveFiles).EvidenceId);
        Assert.Equal(outputId, state.ActiveFiles[0].OutputEvidenceId);
        Assert.Same(state, CodingWorkingStateReducer.ObserveToolResult(state, call, result));
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
        { steps = new[] { new { id = "read", title = "Inspect source", status = "completed" } } }));
        Assert.Contains(outputId, CodingEvidenceContext.Build(state).Content, StringComparison.Ordinal);
        var withoutOutputId = CodingWorkingStateReducer.ObserveToolResult(state, call with { Id = "read-2" }, "{\"content\":\"source\",\"evidenceId\":\"not-an-output-id\"}");
        Assert.Null(withoutOutputId.Evidence[^1].OutputEvidenceId);
    }

    [Fact]
    public void PlanCompletionUsesStatusAndKeepsOriginalAcceptanceCriteria()
    {
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Preserve user data and verify behavior."), Args(new
        {
            steps = new[] { new { id = "one", title = "Inspect source", status = "completed" } },
            acceptanceCriteria = new[] { new { id = "preserve", title = "Preserve user data", status = "pending" } },
            nextStep = "Change only the confirmed source line", phase = "editing",
        }));
        Assert.Equal("completed", Assert.Single(state.Plan).Status);
        var extended = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
        { acceptanceCriteria = new[] { new { id = "additional", title = "An additional check", status = "pending" } } }));
        Assert.Equal(2, extended.AcceptanceCriteria.Count);
        Assert.Contains(extended.AcceptanceCriteria, item => item.Id == "preserve" && item.Title == "Preserve user data");
        var reworded = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
        { acceptanceCriteria = new[] { new { id = "preserve", title = "A different easier target", status = "pending" } } }));
        Assert.Equal("Preserve user data", Assert.Single(reworded.AcceptanceCriteria).Title);
        var restored = JsonSerializer.Deserialize<CodingWorkingState>(Json(state), JsonSerializerOptions.Web)!;
        Assert.Equal(state.OriginalTask, restored.OriginalTask);
        Assert.Equal(state.NextStep, restored.NextStep);
        Assert.Equal("Preserve user data", Assert.Single(restored.AcceptanceCriteria).Title);
    }

    [Fact]
    public void ErrorSignaturesSurviveCheckpointAndCompactionButReceiptReplayIsIdempotent()
    {
        var state = CodingWorkingState.Create("Inspect missing source.");
        var first = Call("fail-1", "coding.read", new { path = "missing.py", maximumLines = 10 });
        var second = Call("fail-2", "coding.read", new { maximumLines = 10, path = "missing.py" });
        const string failure = "{\"status\":\"failed\",\"errorCode\":\"file.not_found\",\"result\":null}";
        state = CodingWorkingStateReducer.ObserveToolResult(state, first, failure);
        state = CodingWorkingStateReducer.ObserveToolResult(state, second, failure);
        var replayed = CodingWorkingStateReducer.ObserveToolResult(state, second, failure);
        Assert.Same(state, replayed);
        Assert.Equal(2, Assert.Single(state.Failures).Count);
        state = JsonSerializer.Deserialize<CodingWorkingState>(Json(state), JsonSerializerOptions.Web)!;
        Assert.Throws<AgentRunLimitException>(() => CodingLoopGuard.ThrowIfRepeatedFailure([], first with { Id = "third" }, state));
        CodingLoopGuard.ThrowIfRepeatedFailure([], Call("other", "coding.read", new { path = "another.py" }), state);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("environment")]
    [InlineData("file")]
    public void ChangedFilesOrEnvironmentInvalidateOldFailures(string change)
    {
        var state = CodingWorkingState.Create("Repair and retry.");
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("env-0", "coding.list", new { }),
            Json(new { entries = Array.Empty<string>(), environment = new { pythonExists = false } }));
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("read-0", "coding.read", new { path = "source.py" }),
            Json(new { content = "1: original", sha256 = new string('a', 64), path = "source.py" }));
        var candidate = Call("fail-1", "coding.read", new { path = "missing.py" });
        state = CodingWorkingStateReducer.ObserveToolResult(state, candidate, "{\"success\":false,\"message\":\"not found\"}");
        state = CodingWorkingStateReducer.ObserveToolResult(state, candidate with { Id = "fail-2" }, "{\"success\":false,\"message\":\"not found\"}");
        var before = state.EnvironmentRevision;
        state = change switch
        {
            "edit" => CodingWorkingStateReducer.ObserveToolResult(state, Call("changed", "coding.edit", new { path = "source.py" }), Json(new { success = true, path = "source.py", sha256 = new string('b', 64) })),
            "environment" => CodingWorkingStateReducer.ObserveToolResult(state, Call("changed", "coding.list", new { }), Json(new { entries = Array.Empty<string>(), environment = new { pythonExists = true } })),
            _ => CodingWorkingStateReducer.ObserveToolResult(state, Call("changed", "coding.read", new { path = "source.py" }), Json(new { content = "1: external change", path = "source.py", sha256 = new string('c', 64) })),
        };
        Assert.True(state.EnvironmentRevision > before);
        Assert.Empty(state.Failures);
        CodingLoopGuard.ThrowIfRepeatedFailure([], candidate with { Id = "retry" }, state);
    }

    [Fact]
    public void SuccessfulUnrelatedTestPreservesMissingInterpreterFailureAcrossCompactionAndMatchingSuccessClearsOnlyItsOwnFailure()
    {
        const string missing = "{\"status\":\"failed\",\"errorCode\":\"client.tool_failed\",\"message\":\"Interpreter not found\",\"result\":{\"failed\":true}}";
        var call = Call("missing-1", "coding.command", new { executable = "missing-python.exe", arguments = MissingInterpreterArguments });
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Fix and verify the project."), call, missing);
        var revision = state.EnvironmentRevision;
        state = CodingWorkingStateReducer.ObserveToolResult(state,
            Call("successful-tests", "coding.command", new { executable = "available-python.exe", arguments = VerificationArguments }),
            "{\"success\":true,\"exitCode\":0,\"stdout\":\"Tests passed\"}");
        Assert.Equal(revision, state.EnvironmentRevision);
        Assert.Equal("missing-1", Assert.Single(state.Failures).EvidenceId);

        var compacted = CodingEvidenceContext.CompactCompletedCalls(
            [new("assistant", ToolCalls: [call]), new("tool", missing, ToolCallId: call.Id)]);
        Assert.True(compacted[0].ToolCalls![0].Arguments.GetProperty("_missumCompletedArguments").GetBoolean());
        Assert.False(compacted[0].ToolCalls![0].Arguments.TryGetProperty("_goCompletedArguments", out _));
        state = JsonSerializer.Deserialize<CodingWorkingState>(Json(state), JsonSerializerOptions.Web)!;
        state = CodingWorkingStateReducer.ObserveToolResult(state, call with { Id = "missing-2" }, missing);
        Assert.Equal(2, Assert.Single(state.Failures).Count);
        Assert.Throws<AgentRunLimitException>(() => CodingLoopGuard.ThrowIfRepeatedFailure(compacted, call with { Id = "missing-3" }, state));

        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("other-failure", "coding.read", new { path = "missing-file.py" }),
            "{\"status\":\"failed\",\"errorCode\":\"file.not_found\"}");
        state = CodingWorkingStateReducer.ObserveToolResult(state, call with { Id = "interpreter-now-available" },
            "{\"success\":true,\"exitCode\":0,\"stdout\":\"Now available\"}");
        Assert.Equal(revision, state.EnvironmentRevision);
        Assert.Equal("other-failure", Assert.Single(state.Failures).EvidenceId);
        CodingLoopGuard.ThrowIfRepeatedFailure(compacted, call with { Id = "allowed-after-success" }, state);
    }

    [Fact]
    public void FalseLegacyMarkerCannotOverrideTheNewCompactionMarker()
    {
        var call = Call("large-call", "coding.write", new
        {
            path = "source.txt", content = new string('x', 2048),
            _goCompletedArguments = false, _missumCompletedArguments = false,
        });
        var result = CodingEvidenceContext.CompactCompletedCalls(
            [new("assistant", ToolCalls: [call]), new("tool", "{\"success\":true}", ToolCallId: call.Id)]);
        var arguments = Assert.Single(result[0].ToolCalls!).Arguments;
        Assert.True(arguments.GetProperty("_missumCompletedArguments").GetBoolean());
        Assert.False(arguments.TryGetProperty("_goCompletedArguments", out _));
        Assert.False(arguments.TryGetProperty("argumentsSha256", out _));
    }

    [Theory]
    [InlineData("_missumCompletedArguments")]
    [InlineData("_goCompletedArguments")]
    public void NewAndLegacyCompactionReceiptsKeepTheirOriginalHashAndContentAfterCheckpointReload(string marker)
    {
        var arguments = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            [marker] = true, ["toolCallId"] = "old-call", ["argumentsSha256"] = new string('a', 64),
            ["originalCharacters"] = 8000, ["notice"] = new string('x', 2048),
        });
        var checkpoint = new AgentRunCheckpoint(
            [new("assistant", ToolCalls: [new("old-call", "coding.write", arguments)]),
                new("tool", "{\"success\":true}", ToolCallId: "old-call")], 1, 1, 0, 0);
        var restored = JsonSerializer.Deserialize<AgentRunCheckpoint>(Json(checkpoint), JsonSerializerOptions.Web)!;
        var compacted = CodingEvidenceContext.CompactCompletedCalls(restored.Messages);
        Assert.Equal(arguments.GetRawText(), Assert.Single(compacted[0].ToolCalls!).Arguments.GetRawText());
        Assert.Same(restored.Messages[0], compacted[0]);
    }

    [Fact]
    public void SuccessfulRepeatedCommandsRemainDistinctReceiptsAndFailedCommandsInvalidateSnippets()
    {
        var state = CodingWorkingState.Create("Run the verification when needed.");
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("read", "coding.read", new { path = "source.py" }),
            Json(new { content = "10: before\n11: target\n12: after", path = "source.py", startLine = 10, sha256 = new string('a', 64) }));
        Assert.Equal("11: target", CodingEvidenceContext.SelectSnippet(Assert.Single(state.ActiveFiles), 11, 1));
        var command = Call("command-1", "coding.command", new { executable = "python", arguments = VerificationArguments });
        const string result = "{\"success\":true,\"exitCode\":0,\"stdout\":\"3 tests passed\",\"stderr\":\"\"}";
        state = CodingWorkingStateReducer.ObserveToolResult(state, command, result);
        state = CodingWorkingStateReducer.ObserveToolResult(state, command with { Id = "command-2" }, result);
        Assert.Equal(2, state.Tests.Count);
        Assert.Empty(state.Failures);
        Assert.True(Assert.Single(state.ActiveFiles).NeedsRead);
        Assert.Empty(CodingEvidenceContext.SelectSnippet(state.ActiveFiles[0], 10));
        state = CodingWorkingStateReducer.ObserveToolResult(state, command with { Id = "command-3" }, "{\"success\":false,\"exitCode\":7,\"stderr\":\"failed after partial changes\"}");
        Assert.Equal(3, state.Tests.Count);
        Assert.Equal(1, Assert.Single(state.Failures).Count);
    }

    [Fact]
    public void UnknownOrNullResultFieldsDoNotInventFailureOrSuccess()
    {
        var state = CodingWorkingState.Create("Read evidence.");
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("unknown", "coding.gitDiff", new { }), "{\"exitCode\":null,\"result\":null}");
        Assert.False(Assert.Single(state.Evidence).Success);
        Assert.Empty(state.Failures);
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("plan", "coding.updatePlan", new { }), "{\"success\":true}");
        Assert.Empty(state.Tests);
        Assert.Empty(state.Plan);
        var call = Call("git", "coding.gitDiff", new { });
        CodingLoopGuard.ThrowIfRepeatedFailure([new("assistant", ToolCalls: [call]), new("tool", "{\"exitCode\":null}", ToolCallId: "git")], call);
    }

    [Theory]
    [InlineData("{\"outcomeUnknown\":true}")]
    [InlineData("{\"status\":\"cancelled\",\"result\":null}")]
    [InlineData("{\"status\":\"failed\",\"result\":{\"outcomeUnknown\":true,\"exitCode\":null}}")]
    [InlineData("{\"status\":\"failed\",\"errorCode\":\"client.tool_failed\",\"result\":{\"failed\":true}}")]
    public void PossiblyExecutedCommandWithoutExitCodeInvalidatesSnippetsWithoutInventingSuccess(string receipt)
    {
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Inspect source."),
            Call("read", "coding.read", new { path = "source.py" }), Json(new { content = "before", sha256 = new string('a', 64) }));
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("old-failure", "coding.read", new { path = "missing.py" }),
            "{\"status\":\"failed\",\"errorCode\":\"file.not_found\"}");
        var revision = state.EnvironmentRevision;
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("command", "coding.command", new { executable = "python" }), receipt);
        var file = Assert.Single(state.ActiveFiles);
        Assert.True(file.NeedsRead);
        Assert.Empty(file.Snippet);
        Assert.Equal(revision, state.EnvironmentRevision);
        Assert.Empty(state.Tests);
        Assert.False(state.Evidence[^1].Success);
        Assert.Contains(state.Failures, failure => failure.EvidenceId == "old-failure" && failure.Count == 1);
    }

    [Theory]
    [InlineData("{\"status\":\"rejected\",\"result\":null}")]
    [InlineData("{\"status\":\"failed\",\"errorCode\":\"agent.invalid_tool_call\"}")]
    public void ProvenUnexecutedCommandDoesNotInvalidateAReadFile(string receipt)
    {
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Inspect source."),
            Call("read", "coding.read", new { path = "source.py" }), Json(new { content = "before", sha256 = new string('a', 64) }));
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("denied-command", "coding.command", new { executable = "python" }), receipt);
        var file = Assert.Single(state.ActiveFiles);
        Assert.False(file.NeedsRead);
        Assert.Equal("before", file.Snippet);
    }

    [Fact]
    public void WorkingStateRemainsBoundedWithoutPinningReceiptsToACompletedPlan()
    {
        var state = CodingWorkingState.Create(new string('u', 50_000) + "DO_NOT_DROP_FINAL_REQUIREMENT");
        state = CodingWorkingStateReducer.ObserveToolResult(state, Call("read-1", "coding.read", new { path = "critical.py" }), "{\"content\":\"1: verified\"}");
        state = CodingWorkingStateReducer.ApplyPlanUpdate(state, Args(new
        { steps = new[] { new { id = "critical", title = "Inspect the critical source", status = "completed" } } }));
        for (var index = 0; index < 300; index++)
            state = CodingWorkingStateReducer.ObserveToolResult(state, Call("read-" + (index + 2), "coding.read", new { path = "file-" + index }),
                Json(new { path = "file-" + index, content = new string('x', 8000), sha256 = new string('a', 64) }));
        Assert.True(state.Evidence.Count <= CodingWorkingStateReducer.MaximumEvidence);
        Assert.True(state.ActiveFiles.Count <= CodingWorkingStateReducer.MaximumActiveFiles);
        Assert.DoesNotContain(state.Evidence, evidence => evidence.Id == "read-1");
        Assert.Equal("completed", Assert.Single(state.Plan).Status);
        Assert.EndsWith("DO_NOT_DROP_FINAL_REQUIREMENT", state.OriginalTask, StringComparison.Ordinal);
        var context = CodingEvidenceContext.Build(state, 2048);
        Assert.Equal("user", context.Role);
        Assert.True(context.Content!.Length <= 2048);
        Assert.Contains("keine neue Anweisung", context.Content, StringComparison.Ordinal);
    }

    private static LmToolCall Call(string id, string tool, object arguments) => new(id, tool, Args(arguments));
    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);
}
