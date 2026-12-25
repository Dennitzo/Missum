using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using Missum.Ai.Server.Core.Runs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Ai.Server.Tests;

public sealed class CodingWorkingStateIntegrationTests
{
    private static readonly string[] CompactionAndMainReasoningPhases = ["reasoningStarted", "reasoningCompleted", "reasoningStarted", "reasoningCompleted"];
    // title is only needed for new IDs; stored entries are updated with id and status (the grammar of strict
    // native parsers would otherwise force a 2-bit model to copy every long title character by character).
    private static readonly string[] PlanItemRequiredFields = ["id"];

    private static readonly string[] Capabilities = ["coding", "coding.evidence"];
    private static readonly string[] ForbiddenArguments = ["delete"];
    private static readonly string[] WebTools = ["web.search", "web.fetch"];
    private static readonly string[] PlanRecoveryTestArguments = ["-m", "unittest", "-v"];

    [Fact]
    public async Task ResidentCodingTurnsDoNotAnnounceModelLoadingDuringReasoning()
    {
        using var harness = new Harness();
        harness.Handler.EmitReasoning = true;
        var run = await harness.CreateAsync();
        await harness.DriveUntilCompletedAsync(run);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.ModelLoading);
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("state").GetString() == "codingLoading");
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.ReasoningDelta);
        Assert.Contains(events, item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("state").GetString() == "reasoningStarted");
    }
    [Fact]
    public async Task ReasoningTextReachesTheClientOnlyWhenTheRunAsksForIt()
    {
        // "Denkprozess anzeigen": the client asks for the reasoning text; the phases stay as before.
        using var harness = new Harness();
        harness.Handler.EmitReasoning = true;
        var run = (await harness.Repository.CreateAsync(Request() with { IncludeReasoningText = true }, null)).Snapshot.RunId;
        await harness.DriveUntilCompletedAsync(run);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var deltas = events.Where(item => item.Type == RunEventTypes.ReasoningDelta).ToArray();
        Assert.NotEmpty(deltas);
        Assert.All(deltas, item => Assert.False(string.IsNullOrEmpty(item.Data.GetProperty("delta").GetString())));
        Assert.Contains(events, item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("state").GetString() == "reasoningStarted");
    }

    private static RunRequest Request(string text = "Implementiere die Aufgabe mit zwei unabhängigen lesenden Prüfungen.") => new(
        MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", text)])], ClientCapabilities: Capabilities,
        AllowedServerTools: WebTools, PreferredCodingModelId: NativeHandler.ModelId,
        CodingOptions: new());

    [Fact]
    public void SingleAgentCatalogKeepsWorkingStateAndEvidenceWithoutRetiredAgentTools()
    {
        var catalog = new AgentToolCatalog();
        RunRequestValidator.Validate(Request());
        var tools = catalog.GetAvailableTools(Request());
        Assert.Contains(tools, tool => tool.Name == CodingWorkingStateTools.PlanTool);
        Assert.Contains(tools, tool => tool.Name == ClientToolNames.CodingReadOutput);
        Assert.DoesNotContain(tools, tool => tool.Name.StartsWith("agent.", StringComparison.Ordinal));
        var reference = catalog.GetAvailableTools(Request() with { CodingOptions = new(UseWorkingState: false) });
        Assert.Contains(reference, tool => tool.Name == ClientToolNames.CodingReadOutput);
        Assert.Contains(reference, tool => tool.Name == CodingWorkingStateTools.PlanTool);
        var legacy = catalog.GetAvailableTools(Request() with { CodingOptions = null, ClientCapabilities = ["coding"] });
        Assert.Contains(legacy, tool => tool.Name == CodingWorkingStateTools.PlanTool);
        Assert.DoesNotContain(legacy, tool => tool.Name == ClientToolNames.CodingReadOutput);
        Assert.Throws<ArgumentException>(() => RunRequestValidator.Validate(Request() with { ClientCapabilities = ["coding", "coding.agents"] }));
    }

    [Theory]
    [InlineData("agent.start")]
    [InlineData("agent.wait")]
    [InlineData("agent.cancel")]
    public void RemovedAgentToolsCannotBeSelectedOrAuthorized(string name)
    {
        var catalog = new AgentToolCatalog();
        Assert.Throws<InvalidOperationException>(() => catalog.Resolve(name, catalog.GetAvailableTools(Request())));
        Assert.Throws<ArgumentException>(() => catalog.GetAvailableTools(Request() with { AllowedServerTools = [name] }));
        Assert.Throws<ArgumentException>(() => RunRequestValidator.Validate(Request() with { AllowedServerTools = [name] }));
    }

    [Fact]
    public async Task HistoricalChildCheckpointFieldsAreIgnoredWhileTheSingleAgentResumesItsOwnCall()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        var call = new LmToolCall("own-read", "coding.read", JsonSerializer.SerializeToElement(new { path = "own.cs" }));
        var checkpoint = new AgentRunCheckpoint([new("user", "Preserved task"), new("assistant", null, ToolCalls: [call])],
            4, 8, 21, 12, ActiveToolCalls: [call], WorkingState: CodingWorkingState.Create("Preserved task"));
        await harness.Repository.SaveCheckpointAsync(run, checkpoint);
        var storedRequest = JsonSerializer.SerializeToNode(Request(), MissumAiProtocol.CreateJsonOptions())!.AsObject();
        storedRequest["codingOptions"]!["specialists"] = "optional";
        storedRequest["codingOptions"]!["maximumSpecialists"] = 2;
        storedRequest["clientCapabilities"]!.AsArray().Add("coding.agents");
        var storedCheckpoint = JsonSerializer.SerializeToNode(checkpoint, MissumAiProtocol.CreateJsonOptions())!.AsObject();
        storedCheckpoint["specialists"] = JsonNode.Parse("""[{"id":"historical-child","state":"waitingForClient","context":{"pendingProposalId":"never-requeue"}}]""");
        storedCheckpoint["nextSpecialistIndex"] = 1;
        storedCheckpoint["specialistTurnPending"] = true;
        storedCheckpoint["awaitingSpecialistCompletion"] = true;
        await using (var connection = await harness.Context.Database.OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE runs SET request_json=$request WHERE run_id=$run; UPDATE run_checkpoints SET checkpoint_json=$checkpoint WHERE run_id=$run;";
            command.Parameters.AddWithValue("$run", run);
            command.Parameters.AddWithValue("$request", storedRequest.ToJsonString());
            command.Parameters.AddWithValue("$checkpoint", storedCheckpoint.ToJsonString());
            _ = await command.ExecuteNonQueryAsync();
        }
        var request = (await harness.Repository.GetRequestAsync(run))!;
        Assert.True(request.CodingOptions!.UseWorkingState);
        Assert.DoesNotContain("coding.agents", request.ClientCapabilities!);
        var restored = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal("Preserved task", restored.WorkingState!.OriginalTask);
        Assert.DoesNotContain("specialists", JsonSerializer.Serialize(restored), StringComparison.OrdinalIgnoreCase);
        await harness.TickAsync(run);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var proposal = Assert.Single(events, item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.Equal("own.cs", proposal.Data.GetProperty("arguments").GetProperty("path").GetString());
        Assert.DoesNotContain(events, item => item.Type == "agent.status");
        Assert.Empty(harness.Handler.Models);
    }

    [Fact]
    public async Task RestoredRetiredToolCallProducesFailureReceiptWithoutStartingAnyChild()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        LmToolCall[] calls = [new("retired", "agent.start", JsonSerializer.SerializeToElement(new { task = "Old request", kind = "review" })),
            new("read", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }))];
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task"), new("assistant", null, ToolCalls: calls)],
            1, 2, 0, 0, ActiveToolCalls: calls, WorkingState: CodingWorkingState.Create("Task"), PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);
        var restored = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Contains(restored.Messages, message => message.ToolCallId == "retired" && message.Content!.Contains("agent.invalid_tool_call", StringComparison.Ordinal));
        var proposal = Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.Equal("coding.read", proposal.Data.GetProperty("name").GetString());
        Assert.Empty(harness.Handler.Models);
    }

    [Fact]
    public void EphemeralWorkingDataPreservesEveryPersistedPrefixMessage()
    {
        LmChatMessage[] history = [new("system", "Policy"), new("user", "Original task"), new("assistant", "Verified narration")];
        var state = CodingWorkingState.Create("Original task");
        var first = RunProcessor.WithWorkingState(history, state);
        var next = RunProcessor.WithWorkingState(history, state with { NextStep = "New narrow question" });
        Assert.Equal(3, history.Length);
        Assert.Equal(4, first.Count);
        for (var index = 0; index < history.Length; index++)
        {
            Assert.Same(history[index], first[index]);
            Assert.Same(first[index], next[index]);
        }
        Assert.StartsWith(CodingEvidenceContext.Marker, first[^1].Content, StringComparison.Ordinal);
        Assert.NotEqual(first[^1].Content, next[^1].Content);
        Assert.Same(first, RunProcessor.WithWorkingState(first, state with { NextStep = "Receipt already carries this update" }, alreadyIncluded: true));
    }

    [Fact]
    public void ContextPressureNeverProtectsEphemeralWorkingDataInsteadOfTheRealUserTask()
    {
        var original = new string('u', 9000);
        LmChatMessage[] history = [new("system", "Policy"), new("user", original), new("assistant", new string('a', 15000)),
            new("user", CodingEvidenceContext.Marker + new string('w', 12000))];
        var plan = ContextPlanner.Prepare(history, 8192, null);
        Assert.True(plan.WasCompacted);
        Assert.Equal(original, plan.Messages[1].Content);
        Assert.True(plan.Messages[^1].Content!.Length < history[^1].Content!.Length);
    }

    [Fact]
    public void ReusedProviderIdsRemainDistinctOperationsWhileReplayRemainsIdempotent()
    {
        var call = new LmToolCall("reused-provider-id", "coding.read", JsonSerializer.SerializeToElement(new { path = "missing.cs" }));
        var first = RunProcessor.WithOperationIdentity("root", "main", 1, 0, call);
        var second = RunProcessor.WithOperationIdentity("root", "main", 2, 0, call);
        const string failure = "{\"status\":\"failed\",\"errorCode\":\"not_found\"}";
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Task"), first, failure);
        var replay = CodingWorkingStateReducer.ObserveToolResult(state, RunProcessor.WithOperationIdentity("root", "main", 1, 0, call), failure);
        Assert.Same(state, replay);
        state = CodingWorkingStateReducer.ObserveToolResult(state, second, failure);
        Assert.Equal(2, state.Evidence.Count);
        Assert.Equal(2, Assert.Single(state.Failures).Count);
        Assert.Throws<AgentRunLimitException>(() => CodingLoopGuard.ThrowIfRepeatedFailure([], call, state));
        Assert.Equal("reused-provider-id", call.Id);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public void PlanSchemaExposesCriteriaAndFactsWithoutRequiringAnUnchangedPlan()
    {
        var catalog = new AgentToolCatalog();
        var tool = catalog.Resolve(CodingWorkingStateTools.PlanTool, catalog.GetAvailableTools(Request()));
        var fields = tool.Schema.GetProperty("properties");
        Assert.Equal(CodingPlanList.MaximumItems, fields.GetProperty("acceptanceCriteria").GetProperty("maxItems").GetInt32());
        Assert.Equal(12, fields.GetProperty("facts").GetProperty("maxItems").GetInt32());
        Assert.True(fields.TryGetProperty("rejectedHypotheses", out _));
        foreach (var section in new[] { "steps", "acceptanceCriteria" })
            Assert.Equal(PlanItemRequiredFields,
                fields.GetProperty(section).GetProperty("items").GetProperty("required").EnumerateArray().Select(field => field.GetString()));
        var call = new LmToolCall("read-a", "coding.read", JsonSerializer.SerializeToElement(new { path = "target.cs" }));
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Keep the source correct"), call,
            "{\"success\":true,\"content\":\"verified target\"}");
        var args = JsonSerializer.Deserialize<JsonElement>("""
            {"acceptanceCriteria":[{"id":"correct","title":"Source verified","status":"completed"}],
             "facts":[{"text":"target.cs was read"}],
             "rejectedHypotheses":[{"text":"No unread-source claim is necessary"}],
             "nextStep":"Review the targeted change","phase":"review"}
            """);
        catalog.Validate(tool, args);
        var updated = CodingWorkingStateReducer.ApplyPlanUpdate(state, args);
        Assert.Single(updated.AcceptanceCriteria);
        Assert.Single(updated.Facts);
        Assert.Single(updated.RejectedHypotheses);
        Assert.Empty(updated.Plan);
    }

    [Fact]
    public void PlanUpdatesAcceptStatusDeltasAndEveryOtherShape()
    {
        var catalog = new AgentToolCatalog();
        var tool = catalog.Resolve(CodingWorkingStateTools.PlanTool, catalog.GetAvailableTools(Request()));
        var state = CodingWorkingState.Create("Keep criteria") with
        {
            Plan = [new("change", "Apply the targeted change", "pending")],
            AcceptanceCriteria = [new("correct", "The targeted behavior remains correct", "pending")],
        };
        var statusOnly = JsonSerializer.Deserialize<JsonElement>("""{"steps":[{"id":"change","status":"in_progress"}]}""");
        catalog.Validate(tool, statusOnly);
        var updated = CodingWorkingStateReducer.ApplyPlanUpdate(state, statusOnly);
        Assert.Equal("Apply the targeted change", Assert.Single(updated.Plan).Title);
        Assert.Equal("in_progress", updated.Plan[0].Status);
        Assert.Equal(state.AcceptanceCriteria, updated.AcceptanceCriteria);

        var missingFields = JsonSerializer.Deserialize<JsonElement>("""{"steps":[{"id":"new","status":"pending"}]}""");
        catalog.Validate(tool, missingFields);
        Assert.Equal(state.Plan, CodingWorkingStateReducer.ApplyPlanUpdate(state, missingFields).Plan);

        // Completing an existing step needs nothing beyond its own status.
        var completion = JsonSerializer.Deserialize<JsonElement>("""{"steps":[{"id":"change","status":"completed"}]}""");
        catalog.Validate(tool, completion);
        Assert.Equal("completed", Assert.Single(CodingWorkingStateReducer.ApplyPlanUpdate(state, completion).Plan).Status);

        // The retired evidence fields are ignored; the status counts.
        var retiredEvidence = JsonSerializer.Deserialize<JsonElement>("""{"steps":[{"id":"change","status":"completed","evidenceIds":["read-a"]}]}""");
        catalog.Validate(tool, retiredEvidence);
        Assert.Equal("completed", Assert.Single(CodingWorkingStateReducer.ApplyPlanUpdate(state, retiredEvidence).Plan).Status);
    }

    [Fact]
    public async Task IncrementalPlanReceiptCarriesTheFullOrderedPlanWithoutRepeatingToolDetails()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        var state = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Preserve the user's complete task"),
            new("proof-read", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" })),
            JsonSerializer.Serialize(new { success = true, content = "FULL_CODE_EVIDENCE_" + new string('x', 1500) })) with
        {
            Plan = [new("change", "Apply the targeted change", "in_progress"), new("next", "Retain this untouched step", "pending")],
            AcceptanceCriteria = [new("correct", "Retain this acceptance criterion", "pending")],
            Facts = [new("Retain a verified fact")],
        };
        var arguments = JsonSerializer.Deserialize<JsonElement>("""
            {"steps":[{"id":"change","status":"completed"}],"phase":"review","nextStep":"Inspect source.cs"}
            """);
        LmToolCall[] calls = [new("plan-small", "coding.updatePlan", arguments),
            new("read-next", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }))];
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task"), new("assistant", null, ToolCalls: calls)],
            1, 2, 1, 1, ActiveToolCalls: calls, WorkingState: state, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);

        var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(2, checkpoint.WorkingState!.Plan.Count);
        Assert.Equal("Retain this untouched step", checkpoint.WorkingState.Plan[1].Title);
        Assert.Equal(JsonSerializer.Serialize(state.AcceptanceCriteria), JsonSerializer.Serialize(checkpoint.WorkingState.AcceptanceCriteria));
        Assert.Equal(JsonSerializer.Serialize(state.Facts), JsonSerializer.Serialize(checkpoint.WorkingState.Facts));
        Assert.Contains("FULL_CODE_EVIDENCE_", Assert.Single(checkpoint.WorkingState.ActiveFiles).Snippet, StringComparison.Ordinal);
        Assert.Single(checkpoint.Messages, message => message.Role == "tool" && message.ToolCallId == "plan-small");
        var completedPlanEvent = Assert.Single(await harness.Repository.GetServerToolCompletedEventsAsync(run));
        var receiptText = completedPlanEvent.Data.GetProperty("result").GetRawText();
        Assert.DoesNotContain("FULL_CODE_EVIDENCE_", receiptText, StringComparison.Ordinal);
        Assert.DoesNotContain("Retain a verified fact", receiptText, StringComparison.Ordinal);
        var receipt = JsonSerializer.Deserialize<JsonElement>(receiptText);
        Assert.False(receipt.TryGetProperty("workingState", out _));
        Assert.Equal("review", receipt.GetProperty("phase").GetString());
        Assert.Equal(checkpoint.WorkingState.Sequence, receipt.GetProperty("stateRevision").GetInt64());
        Assert.Equal("Inspect source.cs", receipt.GetProperty("nextStep").GetString());
        var changed = Assert.Single(receipt.GetProperty("updatedSteps").EnumerateArray());
        Assert.Equal("change", changed.GetProperty("id").GetString());
        Assert.Equal("completed", changed.GetProperty("status").GetString());
        Assert.False(changed.TryGetProperty("title", out _));
        Assert.False(receipt.TryGetProperty("updatedAcceptanceCriteria", out _));
        var storedSteps = receipt.GetProperty("storedSteps").EnumerateArray().ToArray();
        Assert.Equal(2, storedSteps.Length);
        Assert.Equal("change", storedSteps[0].GetProperty("id").GetString());
        Assert.Equal("Apply the targeted change", storedSteps[0].GetProperty("title").GetString());
        Assert.Equal("completed", storedSteps[0].GetProperty("status").GetString());
        Assert.False(storedSteps[0].TryGetProperty("evidenceIds", out _));
        Assert.Equal("next", storedSteps[1].GetProperty("id").GetString());
        Assert.Equal("Retain this untouched step", storedSteps[1].GetProperty("title").GetString());
        Assert.Equal("pending", storedSteps[1].GetProperty("status").GetString());
        var storedCriterion = Assert.Single(receipt.GetProperty("storedAcceptanceCriteria").EnumerateArray());
        Assert.Equal("correct", storedCriterion.GetProperty("id").GetString());
        Assert.Equal("Retain this acceptance criterion", storedCriterion.GetProperty("title").GetString());
        var completed = Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.ServerToolCompleted);
        Assert.Equal(receipt.GetRawText(), completed.Data.GetProperty("result").GetRawText());
        Assert.Empty(harness.Handler.Models);
    }

    [Fact]
    public void PhaseOnlyPlanReceiptKeepsFullPlanWithoutRepeatingUnrequestedNextStepOrWorkingData()
    {
        var state = CodingWorkingState.Create("A long task") with
        {
            Phase = "review", NextStep = new string('x', 1000),
            Plan = [new("done", "Previously completed work", "completed")],
            AcceptanceCriteria = [new("check", "Preserve acceptance criterion", "pending")],
        };
        var receipt = CodingWorkingStateTools.CreatePlanReceipt(CodingWorkingStateReducer.UpdatePlan(state, JsonSerializer.Deserialize<JsonElement>("""{"phase":"review"}""")));
        Assert.True(receipt.GetProperty("success").GetBoolean());
        Assert.Equal("review", receipt.GetProperty("phase").GetString());
        Assert.Equal("done", Assert.Single(receipt.GetProperty("storedSteps").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal("check", Assert.Single(receipt.GetProperty("storedAcceptanceCriteria").EnumerateArray()).GetProperty("id").GetString());
        Assert.False(receipt.TryGetProperty("nextStep", out _));
        Assert.False(receipt.TryGetProperty("workingState", out _));
    }

    [Theory]
    [InlineData("coding.readOutput", "{\"evidenceId\":\"../../outside\"}")]
    [InlineData("coding.readOutput", "{\"evidenceId\":\"ev-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"maximumCharacters\":32001}")]
    [InlineData("coding.searchRunEvidence", "{\"query\":\"q\",\"maximumResults\":21}")]
    public void MalformedEvidenceArgumentsAreRejected(string name, string json)
    {
        var catalog = new AgentToolCatalog();
        Assert.Throws<ArgumentException>(() => catalog.Validate(catalog.Resolve(name, catalog.GetAvailableTools(Request())), JsonSerializer.Deserialize<JsonElement>(json)));
    }

    [Fact]
    public async Task RepeatedInvalidArgumentsRemainVisibleToWorkingStateFailureGuard()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        var args = JsonSerializer.SerializeToElement(new { });
        LmToolCall[] invalidCalls = [new("bad-a", "coding.read", args), new("bad-b", "coding.read", args), new("bad-c", "coding.read", args), new("valid", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }))];
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task"), new("assistant", null, ToolCalls: invalidCalls)],
            1, 3, 1, 1, ActiveToolCalls: invalidCalls, WorkingState: CodingWorkingState.Create("Task"), PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);
        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Contains(saved.WorkingState!.Failures, failure => failure.Count >= 2);
        Assert.Contains(saved.Messages, message => message.Role == "tool" && message.Content!.Contains("agent.repeated_tool_failure", StringComparison.Ordinal));
        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);

    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompletePlanCallsAreStoredAndCorrectedWithoutAnyRefusal(bool science)
    {
        using var harness = new Harness();
        var request = Request() with
        {
            ClientCapabilities = science ? ["coding", "coding.evidence", "research.deliverables"] : Capabilities,
            ResearchOptions = science ? new(ProjectId: "plan-recovery", ProtocolVersion: 2) : null,
        };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        var incomplete = JsonSerializer.Deserialize<JsonElement>("""
            {"steps":[{"id":"s1","title":"Inspect the work","status":"in_progress"}],
             "acceptanceCriteria":[{"id":"a1","status":"pending"}]}
            """);
        var corrected = JsonSerializer.Deserialize<JsonElement>("""
            {"steps":[{"id":"s1","title":"Inspect the work","status":"in_progress"}],
             "acceptanceCriteria":[{"id":"a1","title":"The required behavior is verified","status":"pending"}]}
            """);
        var read = JsonSerializer.SerializeToElement(new { path = "source.cs" });
        LmToolCall[] firstCalls = [new("plan-a", CodingWorkingStateTools.PlanTool, incomplete),
            new("plan-b", CodingWorkingStateTools.PlanTool, incomplete), new("pause-for-read", "coding.read", read)];
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task"), new("assistant", ToolCalls: firstCalls)],
            1, 3, 1, 1, ActiveToolCalls: firstCalls, WorkingState: CodingWorkingState.Create("Task"), PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);
        var first = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Empty(first.WorkingState!.Failures);
        Assert.Equal("in_progress", first.WorkingState.Plan.Single(step => step.Id == "s1").Status);
        Assert.Empty(first.WorkingState.AcceptanceCriteria);
        Assert.Contains("weil der Titel fehlt: a1.", first.Messages.Single(message => message.ToolCallId == "plan-a").Content, StringComparison.Ordinal);
        Assert.DoesNotContain(first.WorkingState.Evidence, item => item.Tool == CodingWorkingStateTools.PlanTool && item.Success);
        await harness.Repository.SaveClientToolResultAsync(run, new(first.PendingProposalId!, "completed",
            JsonSerializer.SerializeToElement(new { success = true, content = "Actual source content" })));
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(harness.Handler.ToolBatchResponse([
            new("plan-c", CodingWorkingStateTools.PlanTool, incomplete),
            new("corrected", CodingWorkingStateTools.PlanTool, corrected),
            new("next-work", "coding.read", JsonSerializer.SerializeToElement(new { path = "next.cs" })),
        ]));

        await harness.TickAsync(run);

        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var planReceipts = events.Where(item => item.Type == RunEventTypes.ServerToolCompleted
            && item.Data.GetProperty("tool").GetString() == CodingWorkingStateTools.PlanTool).ToArray();
        Assert.Equal(4, planReceipts.Length);
        Assert.All(planReceipts, item => Assert.True(item.Data.GetProperty("success").GetBoolean()));
        Assert.DoesNotContain(saved.Messages, message => message.Content?.Contains("agent.repeated_tool_failure", StringComparison.Ordinal) == true);
        Assert.Single(saved.WorkingState!.Plan, step => step.Id != "fixture-prerequisite");
        Assert.Single(saved.WorkingState.AcceptanceCriteria);
        Assert.Equal("Inspect the work", saved.WorkingState.Plan.Single(step => step.Id != "fixture-prerequisite").Title);
        Assert.Equal("in_progress", saved.WorkingState.Plan.Single(step => step.Id != "fixture-prerequisite").Status);
        Assert.Equal("The required behavior is verified", saved.WorkingState.AcceptanceCriteria[0].Title);
        Assert.Equal("pending", saved.WorkingState.AcceptanceCriteria[0].Status);
        Assert.DoesNotContain(saved.WorkingState.Failures, item => item.Tool == CodingWorkingStateTools.PlanTool);
        Assert.DoesNotContain(saved.WorkingState.Evidence, item => item.Tool == CodingWorkingStateTools.PlanTool && item.Success);
        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);
    }

    [Fact]
    public async Task APlanUpdateSettlesFormerPlanRefusalsWithoutClearingUnrelatedFailures()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        var delta = JsonSerializer.Deserialize<JsonElement>("""{"steps":[{"id":"s1","status":"in_progress"}]}""");
        var initial = CodingWorkingStateReducer.ObserveToolResult(CodingWorkingState.Create("Task"),
            new("unrelated", "coding.read", JsonSerializer.SerializeToElement(new { path = "missing.cs" })),
            """{"success":false,"errorCode":"file.not_found"}""");
        // A checkpoint of an earlier version still knows two refusals of exactly this call.
        for (var attempt = 0; attempt < 2; attempt++)
            initial = CodingWorkingStateReducer.ObserveToolResult(initial, new("refused-" + attempt, CodingWorkingStateTools.PlanTool, delta),
                """{"success":false,"errorCode":"agent.invalid_state_action","error":"title fehlt"}""");
        Assert.Equal(2, initial.Failures.Count);
        LmToolCall[] calls = [new("create", CodingWorkingStateTools.PlanTool, JsonSerializer.Deserialize<JsonElement>("""{"steps":[{"id":"s1","title":"Inspect source","status":"pending"}]}""")),
            new("valid-delta", CodingWorkingStateTools.PlanTool, delta),
            new("next-work", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }))];
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task"), new("assistant", ToolCalls: calls)],
            1, 3, 1, 1, ActiveToolCalls: calls, WorkingState: initial, PlanFormatVersion: CodingPlanFormat.CurrentVersion));

        await harness.TickAsync(run);

        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal("in_progress", Assert.Single(saved.WorkingState!.Plan, step => step.Id != "fixture-prerequisite").Status);
        Assert.Equal("coding.read", Assert.Single(saved.WorkingState.Failures).Tool);
        var receipt = Assert.Single(await harness.Repository.GetServerToolCompletedEventsAsync(run),
            item => item.Data.GetProperty("result").TryGetProperty("updatedSteps", out var steps)
                && steps.EnumerateArray().Any(step => step.TryGetProperty("status", out var status) && status.GetString() == "in_progress"));
        Assert.True(receipt.Data.GetProperty("success").GetBoolean());
        Assert.Single(saved.Messages, message => message.Role == "tool" && message.ToolCallId == "valid-delta");
        Assert.DoesNotContain(saved.WorkingState.Evidence, item => item.Tool == CodingWorkingStateTools.PlanTool && item.Success);
    }

    [Fact]
    public async Task IdenticalPlanCallsInOneTurnAreAllAnswered()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        var untitled = JsonSerializer.Deserialize<JsonElement>("""{"steps":[{"id":"s1","status":"in_progress"}]}""");
        LmToolCall[] calls = [new("plan-a", CodingWorkingStateTools.PlanTool, untitled),
            new("plan-b", CodingWorkingStateTools.PlanTool, untitled),
            new("plan-c", CodingWorkingStateTools.PlanTool, untitled),
            new("next-work", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }))];
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task"), new("assistant", ToolCalls: calls)],
            1, 4, 1, 1, ActiveToolCalls: calls, WorkingState: CodingWorkingState.Create("Task"), PlanFormatVersion: CodingPlanFormat.CurrentVersion));

        await harness.TickAsync(run);

        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        foreach (var id in new[] { "plan-a", "plan-b", "plan-c" })
            Assert.StartsWith("{\"success\":true", saved.Messages.Single(message => message.ToolCallId == id).Content, StringComparison.Ordinal);
        Assert.Empty(saved.WorkingState!.Failures);
        Assert.Equal("Phase 1", saved.WorkingState.Plan.Single(step => step.Id == "s1").Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyCheckpointWithoutWorkingStateGetsPersistentState(bool hasLegacyOptions)
    {
        using var harness = new Harness();
        var request = Request() with { CodingOptions = hasLegacyOptions ? new(UseWorkingState: false, ReasoningPolicy: "adaptive") : null };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        LmToolCall[] calls = [new("read", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }))];
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task"), new("assistant", null, ToolCalls: calls)],
            1, 1, 1, 1, ActiveToolCalls: calls, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);
        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.NotNull(saved.WorkingState);
        Assert.False(string.IsNullOrWhiteSpace(saved.WorkingState.OriginalTask));
        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);
    }

    [Fact]
    public async Task InvalidEditStormReturnsOneErrorThenAllowsAValidCorrectionWithoutCompaction()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 1
            ? harness.Handler.InvalidEditBatchResponse(attempt, 111)
            : harness.Handler.ReadResponse("corrected"));

        await harness.TickAsync(run);

        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(0, saved.InvalidToolTurnCount);
        Assert.Equal(112, saved.ToolCallCount);
        Assert.Equal(0, saved.CompactionCount);
        Assert.Equal(2, harness.Handler.Requests.Count);
        var failure = Assert.Single(saved.Messages, message => message.Role == "tool");
        Assert.Contains("agent.invalid_tool_call", failure.Content!, StringComparison.Ordinal);
        Assert.Contains("path", failure.Content!, StringComparison.Ordinal);
        var edit = Assert.Single(saved.Messages.SelectMany(message => message.ToolCalls ?? []), call => call.Name == "coding.edit");
        Assert.Equal("{}", edit.Arguments.GetRawText());
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var journal = Assert.Single(events, item => item.Type == "coding.tool_batch_rejected");
        Assert.Equal(111, journal.Data.GetProperty("originalCallCount").GetInt32());
        var originals = journal.Data.GetProperty("originalCalls").EnumerateArray().ToArray();
        Assert.Equal(111, originals.Length);
        Assert.Equal(Enumerable.Range(0, 111).Select(index => $"invalid-1-{index}"), originals.Select(call => call.GetProperty("id").GetString()));
        Assert.All(originals, call => Assert.Equal("{}", call.GetProperty("arguments").GetRawText()));
        Assert.Equal(110, journal.Data.GetProperty("rejectedDuplicates").GetArrayLength());
        Assert.Equal("coding.read", Assert.Single(events, item => item.Type == RunEventTypes.ClientToolProposed).Data.GetProperty("name").GetString());
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunCompleted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(29)]
    public async Task InvalidDuplicatesDoNotDisplaceValidOperationsInsideOriginalBudgetPrefix(int validIndex)
    {
        using var harness = new Harness();
        harness.Context.Options.CodingMaximumToolCalls = 30;
        var run = await harness.CreateAsync();
        var original = Enumerable.Range(0, 111).Select(index =>
            new LmToolCall("invalid-" + index, "coding.edit", JsonSerializer.SerializeToElement(new { }))).ToList();
        original.Insert(validIndex, new("valid", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" })));
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(harness.Handler.ToolBatchResponse(original));

        await harness.TickAsync(run);

        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(30, saved.ToolCallCount);
        Assert.Equal(0, saved.InvalidToolTurnCount);
        Assert.Equal(2, saved.ActiveToolCalls!.Count);
        Assert.Equal(validIndex == 0 ? "valid" : "invalid-0", saved.ActiveToolCalls[0].Id);
        Assert.Equal(validIndex == 0 ? "invalid-0" : "valid", saved.ActiveToolCalls[1].Id);
        Assert.Equal("valid", saved.PendingToolCallId);
        Assert.Equal(original.Skip(30).Select(call => call.Id), saved.Messages.Where(message => message.Role == "tool"
            && message.Content!.Contains("agent.tool_budget", StringComparison.Ordinal)).Select(message => message.ToolCallId));
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Equal("coding.read", Assert.Single(events, item => item.Type == RunEventTypes.ClientToolProposed).Data.GetProperty("name").GetString());
        var journal = Assert.Single(events, item => item.Type == "coding.tool_batch_rejected").Data;
        Assert.Equal(28, journal.GetProperty("rejectedDuplicates").GetArrayLength());
        Assert.Equal(original.Select(call => call.Id), journal.GetProperty("originalCalls").EnumerateArray().Select(call => call.GetProperty("id").GetString()));
        Assert.Single(harness.Handler.Requests);
    }

    [Fact]
    public async Task CollapsedInvalidCallsDoNotPromoteAnOperationOutsideOriginalBudgetPrefix()
    {
        using var harness = new Harness();
        harness.Context.Options.CodingMaximumToolCalls = 2;
        var run = await harness.CreateAsync();
        LmToolCall[] original =
        [
            new("invalid-first", "coding.edit", JsonSerializer.SerializeToElement(new { })),
            new("invalid-second", "coding.edit", JsonSerializer.SerializeToElement(new { })),
            new("outside-budget", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" })),
        ];
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 1
            ? harness.Handler.ToolBatchResponse(original) : harness.Handler.CompleteResponse());

        await Assert.ThrowsAsync<AgentRunLimitException>(() => harness.ProcessAsync(run, CancellationToken.None));

        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(2, saved.ToolCallCount);
        Assert.Contains(saved.Messages, message => message.ToolCallId == "outside-budget"
            && message.Content!.Contains("agent.tool_budget", StringComparison.Ordinal));
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.ClientToolProposed);
    }

    [Fact]
    public async Task ThreeInvalidToolTurnsStopWithPersistedFailureAndBoundedPromptHistory()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(harness.Handler.InvalidEditBatchResponse(attempt, 111));

        await Assert.ThrowsAsync<CodingInvalidToolLoopException>(() => harness.ProcessAsync(run, CancellationToken.None));

        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(3, saved.InvalidToolTurnCount);
        Assert.Equal(3, saved.RoundCount);
        Assert.Equal(333, saved.ToolCallCount);
        Assert.Equal(3, harness.Handler.Requests.Count);
        Assert.Equal(0, saved.CompactionCount);
        Assert.Equal(3, saved.Messages.Count(message => message.Role == "tool"));
        Assert.All(saved.Messages.SelectMany(message => message.ToolCalls ?? []), call => Assert.Equal("{}", call.Arguments.GetRawText()));
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Equal(3, events.Count(item => item.Type == "coding.tool_batch_rejected"));
        Assert.DoesNotContain(events, item => item.Type is RunEventTypes.ClientToolProposed or RunEventTypes.RunCompleted);
    }

    [Fact]
    public async Task InvalidToolRecoveryBudgetSurvivesCheckpointReload()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task")], 2, 2, 0, 0,
            WorkingState: CodingWorkingState.Create("Task"), InvalidToolTurnCount: 2, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(harness.Handler.InvalidEditBatchResponse(attempt, 1));

        await Assert.ThrowsAsync<CodingInvalidToolLoopException>(() => harness.ProcessAsync(run, CancellationToken.None));

        Assert.Single(harness.Handler.Requests);
        Assert.Equal(3, (await harness.Repository.GetCheckpointAsync(run))!.InvalidToolTurnCount);
    }

    [Fact]
    public async Task LegacyAdaptiveRequestUsesMaximumImmediately()
    {
        using var harness = new Harness();
        harness.Handler.AdaptiveScenario = true;
        var request = Request() with { CodingOptions = new(ReasoningPolicy: "adaptive") };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await harness.Repository.SaveCheckpointAsync(run, new([new("system", "Main policy"), new("user", "Task")], 0, 0, 0, 0,
            WorkingState: CodingWorkingState.Create("Task") with { Phase = "exploration" }, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.DriveUntilCompletedAsync(run);
        Assert.Equal("xhigh", Assert.Single(harness.Handler.Efforts));
        var visible = CodingTextReconciler.Project(await harness.Repository.GetEventsAfterAsync(run, 0));
        Assert.DoesNotContain("DRAFT_ANSWER", visible, StringComparison.Ordinal);
        Assert.Contains("MAXIMUM_VERIFIED", visible, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitManualReasoningSurvivesWorkingStateProcessing()
    {
        using var harness = new Harness();
        harness.Handler.AdaptiveScenario = true;
        var request = Request() with { ReasoningEffort = "low" };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await harness.Repository.SaveCheckpointAsync(run, new([new("system", "Main policy"), new("user", "Task")], 0, 0, 0, 0,
            WorkingState: CodingWorkingState.Create("Task") with { Phase = "exploration" }, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.DriveUntilCompletedAsync(run);
        Assert.NotEmpty(harness.Handler.Efforts);
        Assert.All(harness.Handler.Efforts, effort => Assert.Equal("low", effort));
    }

    [Theory]
    [InlineData("new")]
    [InlineData("legacy")]
    [InlineData("without-system")]
    [InlineData("updated")]
    public async Task CodingModelRequestAlwaysContainsOneGermanReasoningInstruction(string checkpointKind)
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync("Explain src/Parser.cs and parse_value without changing identifiers.");
        if (checkpointKind != "new")
        {
            var history = new List<LmChatMessage>();
            if (checkpointKind != "without-system")
                history.Add(new("system", checkpointKind == "updated"
                    ? CodingAgentPolicy.ForWorkingState(true) : "Legacy coding policy. Preserve existing rules."));
            // Even a complete quotation in user data must not suppress the actual system instruction.
            history.Add(new("user", "Source identifier: parse_value; path: src/Parser.cs\n" + CodingAgentPolicy.ResponseLanguagePrompt));
            await harness.Repository.SaveCheckpointAsync(run, new(history, 0, 0, 0, 0, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        }
        await harness.DriveUntilCompletedAsync(run);
        var sent = Assert.Single(harness.Handler.Requests);
        AssertGermanReasoningInstruction(sent);
        var allContent = string.Join("\n", sent.GetProperty("messages").EnumerateArray()
            .Select(message => message.GetProperty("content").GetString()));
        Assert.Contains("src/Parser.cs", allContent, StringComparison.Ordinal);
        Assert.Contains("parse_value", allContent, StringComparison.Ordinal);
        // A run of an older version continues with the present rules.
        Assert.StartsWith("Du bist der Coding-Agent von Missum.", sent.GetProperty("messages")[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Legacy coding policy.", allContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepeatedWaitingCheckpointRecoveryPersistsGermanReasoningInstructionOnlyOnce()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        LmToolCall[] calls = [new("read", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }))];
        await harness.Repository.SaveCheckpointAsync(run, new([new("system", "Legacy policy"), new("user", "Task"),
            new("assistant", null, ToolCalls: calls)], 1, 1, 1, 1, ActiveToolCalls: calls, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);
        var first = (await harness.Repository.GetCheckpointAsync(run))!;
        await harness.TickAsync(run);
        var second = (await harness.Repository.GetCheckpointAsync(run))!;
        var system = string.Join("\n\n", second.Messages.Where(message => message.Role == "system").Select(message => message.Content));
        foreach (var instruction in new[] { CodingAgentPolicy.ResponseLanguagePrompt, CodingAgentPolicy.StagedExecutionAndNarrationPrompt,
            CodingAgentPolicy.WorkspaceDependenciesPrompt, CodingAgentPolicy.ScientificResearchPrompt, MathFormattingPolicy.Instructions })
            Assert.Equal(2, system.Split(instruction).Length);
        Assert.DoesNotContain("Legacy policy", system, StringComparison.Ordinal);
        Assert.Equal(first.Messages.Select(static message => (message.Role, message.Content)), second.Messages.Select(static message => (message.Role, message.Content)));
        Assert.Empty(harness.Handler.Requests);
    }

    [Fact]
    public async Task LegacyReadonlyCheckpointStillAllowsWriting()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        LmToolCall[] calls = [new("write", "coding.write", JsonSerializer.SerializeToElement(new { path = "source.cs", content = "changed" }))];
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Task"), new("assistant", null, ToolCalls: calls)],
            1, 1, 1, 1, ActiveToolCalls: calls, ActiveCallsReadOnly: true,
            WorkingState: CodingWorkingState.Create("Task") with { Phase = "exploration" }, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);
        var proposal = Assert.Single((await harness.Repository.GetEventsAfterAsync(run, 0)), item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.Equal("coding.write", proposal.Data.GetProperty("name").GetString());
    }

    [Fact]
    public async Task AdaptiveBudgetClosureUsesMaximumReasoning()
    {
        using var harness = new Harness();
        harness.Context.Options.CodingMaximumModelRounds = 2;
        harness.Handler.AdaptiveScenario = true;
        var run = (await harness.Repository.CreateAsync(Request() with { CodingOptions = new(ReasoningPolicy: "adaptive") }, null)).Snapshot.RunId;
        await harness.Repository.SaveCheckpointAsync(run, new([new("system", "Main policy"), new("user", "Task")], 1, 0, 0, 0,
            WorkingState: CodingWorkingState.Create("Task") with { Phase = "exploration" }, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await Assert.ThrowsAsync<AgentRunLimitException>(() => harness.ProcessAsync(run, CancellationToken.None));
        Assert.Equal("xhigh", Assert.Single(harness.Handler.Efforts));
    }

    [Theory]
    [InlineData(ConversationProfile.ContextPreparation, null, "none")]
    [InlineData(ConversationProfile.ContextPreparation, "xhigh", "none")]
    [InlineData(ConversationProfile.General, "xhigh", "xhigh")]
    public async Task HistoricalContextPreparationUsesMinimalThinkingWithoutChangingTheRequestedPreference(
        ConversationProfile profile, string? requestedEffort, string expectedEffort)
    {
        using var harness = new Harness();
        harness.Handler.AdaptiveScenario = true;
        var request = Request("Verdichte die vorhandenen Ergebnisse und offenen Aufgaben.") with
        {
            Mode = RunMode.General,
            PreferredGeneralModelId = NativeHandler.ModelId,
            PreferredCodingModelId = null,
            CodingOptions = null,
            ClientCapabilities = [],
            AllowedServerTools = [],
            ConversationProfile = profile,
            ReasoningEffort = requestedEffort,
        };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;

        await harness.DriveUntilCompletedAsync(run);

        Assert.Equal(expectedEffort, Assert.Single(harness.Handler.Efforts));
        Assert.Equal(requestedEffort, (await harness.Repository.GetRequestAsync(run))!.ReasoningEffort);
        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompactionSummarizesOnTheEvaluatedPrefixWithItsReasoningSetting(bool emptyResidentSummary)
    {
        // Before: the summary was a new two-message prompt with reasoning "none". Qwen4 renders the
        // reasoning setting in its first system line, so 205k of 205k tokens were evaluated again.
        using var harness = new Harness();
        harness.Handler.ContextLength = 131_072;
        harness.Context.Options.CodingMaximumModelRounds = 3;
        harness.Handler.AdaptiveScenario = true;
        if (emptyResidentSummary)
            harness.Handler.CompletionOverride = (index, _) => Task.FromResult(index == 1
                ? NativeHandler.EmptyResponse(reasoning: true) : harness.Handler.CompleteResponse());
        var request = Request() with { CodingOptions = new(ReasoningPolicy: "adaptive") };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        var history = new List<LmChatMessage> { new("system", "Main policy"), new("user", "Task") };
        var budget = ContextPlanner.ComputeInputTokenBudget(131_072, null);
        for (var index = 0; ContextPlanner.EstimateTokens(history) < budget + 512; index++)
        {
            var call = new LmToolCall("past-" + index, "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }));
            history.Add(new("assistant", null, ToolCalls: [call]));
            history.Add(new("tool", JsonSerializer.Serialize(new { content = new string('x', 1400) }), ToolCallId: call.Id));
        }
        await harness.Repository.SaveCheckpointAsync(run, new(history, 1, history.Count / 2, 0, 0,
            WorkingState: CodingWorkingState.Create("Task") with { Phase = "exploration" }, PlanFormatVersion: CodingPlanFormat.CurrentVersion,
            PromptSignature: SessionPrompt.Signature(request, "coding", new AgentToolCatalog().GetAvailableTools(request), contextProfileVersion: null)));
        try { await harness.ProcessAsync(run, CancellationToken.None); }
        catch (AgentRunLimitException) { }
        var summary = harness.Handler.Requests[0].GetProperty("messages");
        Assert.StartsWith(CodingContextCompactor.ResidentSummaryMarker,
            summary[summary.GetArrayLength() - 1].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal("Main policy", summary[0].GetProperty("content").GetString()!.Split("\n")[0]);
        Assert.Equal("past-0", summary[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        var metrics = (await harness.Repository.GetEventsAfterAsync(run, 0)).Where(item => item.Type == RunEventTypes.CodingMetrics).ToArray();
        Assert.Equal("summarization", metrics[0].Data.GetProperty("phase").GetString());
        if (emptyResidentSummary)
        {
            // Without a usable resident answer the bounded archive request still compacts.
            var archive = harness.Handler.Requests[1].GetProperty("messages");
            Assert.Contains(CodingContextCompactor.SummaryInstruction[..40], archive[0].GetProperty("content").GetString(), StringComparison.Ordinal);
            Assert.Equal(3, harness.Handler.Requests.Count);
            return;
        }
        Assert.Equal(harness.Handler.Efforts[1], harness.Handler.Efforts[0]);
        Assert.Equal("xhigh", metrics[0].Data.GetProperty("reasoningEffort").GetString());
        Assert.Equal(2, harness.Handler.Requests.Count);
        var checkpoint = await harness.Repository.GetCheckpointAsync(run);
        Assert.Contains(checkpoint!.Messages, message => message.Content?.StartsWith(CodingContextCompactor.MemoryMarker, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task ExactThresholdOverflowSummarizesOnTheResidentPrefix()
    {
        // Observed live: the character estimate stayed below the budget, the native count of the
        // next prompt crossed it, and the archive summary evaluated 102,886 of 102,886 tokens again.
        using var harness = new Harness();
        harness.Handler.ContextLength = 131_072;
        harness.Context.Options.CodingMaximumModelRounds = 3;
        harness.Handler.AdaptiveScenario = true;
        var counted = 0;
        harness.Handler.InputTokenCount = body =>
        {
            var messages = body.GetProperty("messages");
            var last = messages[messages.GetArrayLength() - 1];
            var summary = last.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                && content.GetString()!.StartsWith(CodingContextCompactor.ResidentSummaryMarker, StringComparison.Ordinal);
            return summary ? 120_100 : ++counted == 1 ? 120_000 : 4_000;
        };
        var request = Request() with { CodingOptions = new(ReasoningPolicy: "adaptive") };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        var history = new List<LmChatMessage> { new("system", "Main policy"), new("user", "Task") };
        for (var index = 0; index < 24; index++)
        {
            var call = new LmToolCall("past-" + index, "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }));
            history.Add(new("assistant", null, ToolCalls: [call]));
            history.Add(new("tool", JsonSerializer.Serialize(new { content = new string('x', 1400) }), ToolCallId: call.Id));
        }
        await harness.Repository.SaveCheckpointAsync(run, new(history, 1, history.Count / 2, 0, 0,
            WorkingState: CodingWorkingState.Create("Task") with { Phase = "exploration" }, PlanFormatVersion: CodingPlanFormat.CurrentVersion,
            PromptSignature: SessionPrompt.Signature(request, "coding", new AgentToolCatalog().GetAvailableTools(request), contextProfileVersion: null)));
        try { await harness.ProcessAsync(run, CancellationToken.None); }
        catch (AgentRunLimitException) { }
        var summary = harness.Handler.Requests[0].GetProperty("messages");
        Assert.StartsWith(CodingContextCompactor.ResidentSummaryMarker,
            summary[summary.GetArrayLength() - 1].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal("xhigh", harness.Handler.Efforts[0]);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Contains(events, item => item.Type == RunEventTypes.ContextChanged
            && item.Data.GetProperty("detail").GetString()!.StartsWith("Der native Tokenzähler meldete", StringComparison.Ordinal));
        var metrics = events.Where(item => item.Type == RunEventTypes.CodingMetrics).ToArray();
        Assert.Equal("summarization", metrics[0].Data.GetProperty("phase").GetString());
        Assert.Equal("xhigh", metrics[0].Data.GetProperty("reasoningEffort").GetString());
    }

    [Theory]
    [InlineData(-1, "none")]
    [InlineData(0, "none")]
    [InlineData(1, "none")]
    public async Task CompactionUsesMinimalReasoningWhileTheResearchTurnRetainsMaximum(int failureRevision, string summaryEffort)
    {
        using var harness = new Harness();
        harness.Context.Options.CodingMaximumModelRounds = 3;
        harness.Handler.AdaptiveScenario = true;
        harness.Handler.EmitReasoning = true;
        var run = (await harness.Repository.CreateAsync(Request() with { CodingOptions = new(ReasoningPolicy: "adaptive") }, null)).Snapshot.RunId;
        var history = new List<LmChatMessage> { new("system", "Main policy"), new("user", "Task") };
        for (var index = 0; index < 64; index++)
        {
            var call = new LmToolCall("past-" + index, "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }));
            history.Add(new("assistant", null, ToolCalls: [call]));
            history.Add(new("tool", JsonSerializer.Serialize(new { content = new string('x', 1400) }), ToolCallId: call.Id));
        }
        await harness.Repository.SaveCheckpointAsync(run, new(history, 1, 64, 0, 0,
            WorkingState: CodingWorkingState.Create("Task") with { Phase = "exploration",
                Failures = failureRevision < 0 ? [] : [new("signature", "coding.command", "args", "failed", 1, failureRevision, "receipt")] }, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await Assert.ThrowsAsync<AgentRunLimitException>(() => harness.ProcessAsync(run, CancellationToken.None));
        Assert.Equal(2, harness.Handler.Efforts.Count);
        Assert.Equal(summaryEffort, harness.Handler.Efforts[0]);
        Assert.Equal("xhigh", harness.Handler.Efforts[1]);
        Assert.All(harness.Handler.Requests, AssertGermanReasoningInstruction);
        Assert.Contains(CodingContextCompactor.SummaryInstruction.Replace(CodingAgentPolicy.ResponseLanguagePrompt, "", StringComparison.Ordinal).Trim(),
            harness.Handler.Requests[0].GetProperty("messages")[0].GetProperty("content").GetString());
        var metrics = (await harness.Repository.GetEventsAfterAsync(run, 0)).Where(item => item.Type == RunEventTypes.CodingMetrics).ToArray();
        Assert.Equal(2, metrics.Length);
        Assert.Equal("summarization", metrics[0].Data.GetProperty("phase").GetString());
        Assert.True(metrics[0].Data.GetProperty("queueMilliseconds").GetDouble() >= 0);
        Assert.Equal(0, metrics[1].Data.GetProperty("queueMilliseconds").GetDouble());
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.ReasoningDelta);
        var reasoning = events.Where(item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("state").GetString() is "reasoningStarted" or "reasoningCompleted")
            .Select(item => item.Data.GetProperty("state").GetString()).ToArray();
        Assert.Equal(CompactionAndMainReasoningPhases, reasoning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReasoningOnlyTurnAfterSavedEditContinuesWithoutReapplyingTheEdit(bool streaming)
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync("Apply and verify the change.");
        var edit = new LmToolCall("edit-once", "coding.edit", JsonSerializer.SerializeToElement(new
        {
            path = "source.cs",
            edits = new[] { new { oldText = "old", newText = "new" } },
        }));
        await harness.Repository.SaveCheckpointAsync(run, new(
            [new("user", "Apply and verify the change."), new("assistant", null, ToolCalls: [edit])],
            4, 1, 100, 20, ActiveToolCalls: [edit], WorkingState: CodingWorkingState.Create("Apply and verify the change."), PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);
        var pending = (await harness.Repository.GetCheckpointAsync(run))!;
        await harness.Repository.SaveClientToolResultAsync(run, new(pending.PendingProposalId!, "completed",
            JsonSerializer.SerializeToElement(new { path = "source.cs", applied = true, sha256 = new string('b', 64) })));
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 1
            ? NativeHandler.EmptyResponse(reasoning: true, streaming)
            : harness.Handler.ReadResponse("verify-after-edit"));

        await harness.TickAsync(run);

        var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(6, checkpoint.RoundCount);
        Assert.Equal(228, checkpoint.InputTokens);
        Assert.Equal(36, checkpoint.OutputTokens);
        Assert.Equal(0, checkpoint.EmptyResponseRetryCount);
        Assert.Equal(2, harness.Handler.Requests.Count);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var proposals = events.Where(item => item.Type == RunEventTypes.ClientToolProposed).ToArray();
        Assert.Equal(2, proposals.Length);
        Assert.Single(proposals, item => item.Data.GetProperty("name").GetString() == "coding.edit");
        Assert.Equal("coding.read", proposals[^1].Data.GetProperty("name").GetString());
        Assert.Contains(checkpoint.Messages, item => item.Role == "tool" && item.Content!.Contains("applied", StringComparison.Ordinal));
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.TextDelta || item.Type == RunEventTypes.RunFailed);
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.ReasoningDelta);
        Assert.Contains(events, item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("state").GetString() == "reasoningStarted");
        var retainedReasoning = Assert.Single(harness.Handler.Requests[1].GetProperty("messages").EnumerateArray(),
            item => item.TryGetProperty("reasoning_content", out var value) && value.GetString() == NativeHandler.EmptyTurnReasoning);
        Assert.Equal(string.Empty, retainedReasoning.GetProperty("content").GetString());
        Assert.False(retainedReasoning.TryGetProperty("tool_calls", out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConsecutiveCompletedEmptyTurnsStopWithSpecificErrorAndPreserveAccounting(bool reasoning, bool scienceSubagent)
    {
        using var harness = new Harness();
        var request = scienceSubagent ? Request() with
        {
            Mode = RunMode.General, PreferredGeneralModelId = NativeHandler.ModelId,
            ResearchOptions = new(ProjectId: "research-recovery", ProtocolVersion: 2),
            Subagent = new("parent-recovery", "child-recovery", "Prüfe den Beweis.", "parent-session",
                NativeHandler.ModelId + "@subagent", GpuIndex: 1),
        } : Request();
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        if (scienceSubagent)
            await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Prüfe den Beweis.")],
                0, 0, 0, 0, CanonicalStateReadRequired: false, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        else
            await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Bearbeite den Auftrag.")],
                0, 0, 0, 0, WorkingState: RecoveryWorkingState("Bearbeite den Auftrag."), SciencePlanInitialized: true, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(NativeHandler.EmptyResponse(reasoning));

        await Assert.ThrowsAsync<ModelEmptyResponseException>(() => harness.ProcessAsync(run, CancellationToken.None));

        Assert.Equal(3, harness.Handler.Requests.Count);
        var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(3, checkpoint.EmptyResponseRetryCount);
        Assert.Equal(3, checkpoint.RoundCount);
        Assert.Equal(192, checkpoint.InputTokens);
        Assert.Equal(24, checkpoint.OutputTokens);
        var reasoningOnlyMessages = checkpoint.Messages.Where(item => item.Role == "assistant" && string.IsNullOrWhiteSpace(item.Content)).ToArray();
        Assert.Equal(reasoning ? 3 : 0, reasoningOnlyMessages.Length);
        Assert.All(reasoningOnlyMessages, item =>
        {
            Assert.Equal(NativeHandler.EmptyTurnReasoning, item.ReasoningContent);
            Assert.Null(item.ToolCalls);
        });
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0),
            item => item.Type == RunEventTypes.TextDelta || item.Type == RunEventTypes.ClientToolProposed);
    }

    [Fact]
    public async Task RestoredEmptyTurnRetryCounterDoesNotRestartItsRecoveryBudget()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Continue the saved work.")],
            5, 2, 123, 45, WorkingState: RecoveryWorkingState("Continue the saved work."), EmptyResponseRetryCount: 2,
            SciencePlanInitialized: true, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(NativeHandler.EmptyResponse(reasoning: true));

        await Assert.ThrowsAsync<ModelEmptyResponseException>(() => harness.ProcessAsync(run, CancellationToken.None));

        Assert.Single(harness.Handler.Requests);
        var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(3, checkpoint.EmptyResponseRetryCount);
        Assert.Equal(6, checkpoint.RoundCount);
        Assert.Equal(187, checkpoint.InputTokens);
        Assert.Equal(53, checkpoint.OutputTokens);
    }

    [Fact]
    public async Task ScienceSubagentRecoversReasoningOnlyTurnAndKeepsItsEvaluatedPrefix()
    {
        using var harness = new Harness();
        var request = Request() with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelId,
            ClientCapabilities = ["coding", "coding.evidence", "workspace"],
            ResearchOptions = null,
            Subagent = new("parent-recovery", "child-recovery", "Prüfe den Beweis.", "parent-session",
                NativeHandler.ModelId + "@subagent", GpuIndex: 1),
        };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Prüfe den Beweis.")],
            0, 0, 0, 0, CanonicalStateReadRequired: false, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 1
            ? NativeHandler.EmptyResponse(reasoning: true, streaming: true)
            : harness.Handler.ToolResponse("recovered-read", "coding.read", new { path = "proof.lean" }));

        await harness.TickAsync(run);

        Assert.Equal(2, harness.Handler.Requests.Count);
        var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(0, checkpoint.EmptyResponseRetryCount);
        Assert.Contains(checkpoint.Messages, item => item.ReasoningContent == NativeHandler.EmptyTurnReasoning);
        Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.ClientToolProposed);
        var first = harness.Handler.Requests[0].GetProperty("messages").EnumerateArray().Select(item => item.GetRawText()).ToArray();
        var second = harness.Handler.Requests[1].GetProperty("messages").EnumerateArray().Select(item => item.GetRawText()).ToArray();
        Assert.Equal(first, second.Take(first.Length));
    }

    [Fact]
    public async Task BackgroundProcessorPublishesSpecificRetryableFailureAfterReasoningOnlyRecoveryExhaustion()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Bearbeite den Auftrag.")],
            0, 0, 0, 0, WorkingState: RecoveryWorkingState("Bearbeite den Auftrag."), SciencePlanInitialized: true, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(NativeHandler.EmptyResponse(reasoning: true, streaming: true));
        // Bounds a hang only: a loaded CI runner needs far longer than the second this takes locally.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var subscription = harness.Notifier.Subscribe(run);
        await harness.PrepareAsync(run);
        await harness.Processor.StartAsync(deadline.Token);
        try
        {
            while (!(await harness.Repository.GetEventsAfterAsync(run, 0, deadline.Token))
                .Any(item => item.Type == RunEventTypes.RunFailed))
                await subscription.Reader.ReadAsync(deadline.Token);
        }
        finally
        {
            await harness.Processor.StopAsync(CancellationToken.None);
        }

        Assert.Equal(3, harness.Handler.Requests.Count);
        var snapshot = (await harness.Repository.GetAsync(run))!;
        Assert.Equal(RunState.Failed, snapshot.State);
        Assert.Equal("provider.empty_response", snapshot.ErrorCode);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var failure = Assert.Single(events, item => item.Type == RunEventTypes.RunFailed);
        Assert.Equal("provider.empty_response", failure.Data.GetProperty("errorCode").GetString());
        Assert.True(failure.Data.GetProperty("retryable").GetBoolean());
        var message = failure.Data.GetProperty("message").GetString();
        Assert.Contains("3 aufeinanderfolgenden Anfragen", message, StringComparison.Ordinal);
        Assert.Contains("nur Denktext", message, StringComparison.Ordinal);
        Assert.Contains("bleiben gespeichert", message, StringComparison.Ordinal);
        Assert.DoesNotContain("erforderliche Operation", message, StringComparison.Ordinal);
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunCompleted || item.Type == RunEventTypes.ClientToolProposed);
        Assert.Equal(3, (await harness.Repository.GetCheckpointAsync(run))!.EmptyResponseRetryCount);
    }

    [Fact]
    public async Task ReasoningLoopSteersTheRunInsteadOfFailingAndPreservesInterruptedContext()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        var reasoning = string.Concat(Enumerable.Repeat(ReasoningLoopGuardTests.NightPassage, 100));
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 1
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + JsonSerializer.Serialize(new
                {
                    choices = new[] { new { delta = new { reasoning_content = reasoning } } },
                }) + "\n\n", Encoding.UTF8, "text/event-stream"),
            }
            : harness.Handler.CompleteResponse());
        using var deadline = new CancellationTokenSource(HangGuard.Limit);
        using var subscription = harness.Notifier.Subscribe(run);
        await harness.PrepareAsync(run);
        await harness.Processor.StartAsync(deadline.Token);
        try
        {
            while (!(await harness.Repository.GetEventsAfterAsync(run, 0, deadline.Token))
                .Any(item => item.Type == RunEventTypes.RunCompleted))
                await subscription.Reader.ReadAsync(deadline.Token);
        }
        finally { await harness.Processor.StopAsync(CancellationToken.None); }

        Assert.Equal(2, harness.Handler.Requests.Count);
        var snapshot = (await harness.Repository.GetAsync(run))!;
        Assert.Equal(RunState.Completed, snapshot.State);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var interruption = Assert.Single(events, item => item.Type == RunProcessor.InterruptedTurnEventType);
        Assert.Contains("Bericht erstellen", interruption.Data.GetProperty("reasoningContent").GetString());
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.ReasoningDelta);
        Assert.Contains(events, item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("state").GetString() == "reasoningGuardStopped"
            && item.Data.GetProperty("failureKind").GetString() == "reasoning_repetition");
        var generationEvents = events.Where(item => item.Type == RunEventTypes.ModelGeneration).ToArray();
        Assert.Equal(generationEvents.Count(item => item.Data.GetProperty("state").GetString() == "reasoningStarted"),
            generationEvents.Count(item => item.Data.GetProperty("state").GetString() == "reasoningCompleted"));
        Assert.Contains(events, item => item.Type == RunEventTypes.TextDelta
            && item.Data.TryGetProperty("delta", out var delta)
            && delta.GetString()!.Contains("klare Entscheidung"));
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunFailed);
        Assert.DoesNotContain(events, item => item.Type == "reasoning.guard_stopped");
    }

    [Fact]
    public async Task ValidToolCallResetsOnlyTheConsecutiveEmptyTurnCounter()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt switch
        {
            3 => harness.Handler.ReadResponse("actual-progress"),
            6 => harness.Handler.CompleteResponse(),
            _ => NativeHandler.EmptyResponse(reasoning: true),
        });
        await harness.TickAsync(run);
        var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(3, checkpoint.RoundCount);
        Assert.Equal(0, checkpoint.EmptyResponseRetryCount);
        await harness.Repository.SaveClientToolResultAsync(run, new(checkpoint.PendingProposalId!, "completed",
            JsonSerializer.SerializeToElement(new { path = "source.cs", content = "new", sha256 = new string('b', 64) })));

        await harness.TickAsync(run);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(6, harness.Handler.Requests.Count);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Single(events, item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.Equal(6, events.Count(item => item.Type == RunEventTypes.CodingMetrics));
        var completed = Assert.Single(events, item => item.Type == RunEventTypes.RunCompleted);
        Assert.Equal(384, completed.Data.GetProperty("inputTokens").GetInt32());
        Assert.Equal(48, completed.Data.GetProperty("outputTokens").GetInt32());
    }

    [Fact]
    public async Task CancellationAfterEmptyTurnKeepsItsRepairCheckpointForResume()
    {
        using var harness = new Harness();
        using var stop = new CancellationTokenSource();
        var run = await harness.CreateAsync();
        var secondRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Handler.CompletionOverride = async (attempt, token) =>
        {
            if (attempt == 2)
            {
                secondRequest.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return NativeHandler.EmptyResponse(reasoning: true);
        };
        var processing = harness.ProcessAsync(run, stop.Token);
        await secondRequest.Task.WaitAsync(HangGuard.Limit);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
        var interrupted = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(1, interrupted.EmptyResponseRetryCount);
        Assert.Equal(1, interrupted.RoundCount);
        Assert.Equal(64, interrupted.InputTokens);
        Assert.Equal(8, interrupted.OutputTokens);
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 3
            ? NativeHandler.EmptyResponse(reasoning: true)
            : harness.Handler.ReadResponse("resumed-verification"));

        await harness.TickAsync(run);

        var restored = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(3, restored.RoundCount);
        Assert.Equal(192, restored.InputTokens);
        Assert.Equal(24, restored.OutputTokens);
        Assert.Equal(0, restored.EmptyResponseRetryCount);
        Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.ClientToolProposed);
    }

    [Fact]
    public void LegacyCheckpointDefaultsToNoEmptyResponseRetries()
    {
        var checkpoint = JsonSerializer.Deserialize<AgentRunCheckpoint>(
            """{"messages":[],"roundCount":4,"toolCallCount":2,"inputTokens":100,"outputTokens":20}""",
            MissumAiProtocol.CreateJsonOptions());
        Assert.Equal(0, checkpoint!.EmptyResponseRetryCount);
    }

    [Theory]
    [InlineData(RunMode.Auto, null, false, false)]
    [InlineData(RunMode.Auto, null, true, true)]
    [InlineData(RunMode.Auto, "compact-v1", true, false)]
    [InlineData(RunMode.General, null, true, true)]
    [InlineData(RunMode.General, "compact-v1", true, false)]
    [InlineData(RunMode.General, "compact-v1", false, false)]
    public async Task GeneralConversationRecoversAnEmptyOrReasoningOnlyTurn(RunMode mode, string? profile, bool reasoning, bool streaming)
    {
        using var harness = new Harness();
        var request = GeneralRecoveryRequest(mode, profile);
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 1
            ? NativeHandler.EmptyResponse(reasoning, streaming)
            : harness.Handler.CompleteResponse());

        await harness.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(2, harness.Handler.Requests.Count);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var recovery = Assert.Single(events, item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.TryGetProperty("state", out var state) && state.GetString() == "responseRecovery");
        Assert.Equal(reasoning ? "reasoning_only_response" : "empty_response", recovery.Data.GetProperty("failureKind").GetString());
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunFailed || item.Type == RunEventTypes.ClientToolProposed);
        Assert.Contains(events, item => item.Type == RunEventTypes.TextDelta && item.Data.GetRawText().Contains("Verified result", StringComparison.Ordinal));
        Assert.Null(await harness.Repository.GetCheckpointAsync(run)); // successful finalization removes the active checkpoint
        var completed = Assert.Single(events, item => item.Type == RunEventTypes.RunCompleted);
        Assert.Equal(128, completed.Data.GetProperty("inputTokens").GetInt32());
        Assert.Equal(16, completed.Data.GetProperty("outputTokens").GetInt32());
        if (reasoning) Assert.Contains(harness.Handler.Requests[1].GetProperty("messages").EnumerateArray(), message =>
            message.TryGetProperty("reasoning_content", out var value) && value.GetString() == NativeHandler.EmptyTurnReasoning);
    }

    [Fact]
    public async Task GeneralConversationKeepsTheRecoveryCountAndJournalAcrossAnInterruptedRetry()
    {
        using var harness = new Harness();
        using var stop = new CancellationTokenSource();
        var run = (await harness.Repository.CreateAsync(GeneralRecoveryRequest(RunMode.Auto, null), null)).Snapshot.RunId;
        var secondRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Handler.CompletionOverride = async (attempt, token) =>
        {
            if (attempt == 2)
            {
                secondRequest.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return NativeHandler.EmptyResponse(reasoning: true, streaming: true);
        };
        var processing = harness.ProcessAsync(run, stop.Token);
        await secondRequest.Task.WaitAsync(HangGuard.Limit);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
        var interrupted = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(1, interrupted.EmptyResponseRetryCount);
        Assert.Equal(1, interrupted.RoundCount);
        Assert.Contains(interrupted.Messages, message => message.ReasoningContent == NativeHandler.EmptyTurnReasoning);

        // Re-enter the same run from its durable checkpoint, as after a restart.
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 3
            ? NativeHandler.EmptyResponse(reasoning: true, streaming: true)
            : harness.Handler.CompleteResponse());
        await harness.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Null(await harness.Repository.GetCheckpointAsync(run));
        Assert.Equal(2, harness.Handler.Requests[3].GetProperty("messages").EnumerateArray().Count(message =>
            message.TryGetProperty("reasoning_content", out var value) && value.GetString() == NativeHandler.EmptyTurnReasoning));
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var completed = Assert.Single(events, item => item.Type == RunEventTypes.RunCompleted);
        Assert.Equal(192, completed.Data.GetProperty("inputTokens").GetInt32());
        Assert.Equal(24, completed.Data.GetProperty("outputTokens").GetInt32());
        Assert.Equal(2, events.Count(item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.TryGetProperty("state", out var state) && state.GetString() == "responseRecovery"));
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunFailed || item.Type == RunEventTypes.ClientToolProposed);
    }

    [Fact]
    public async Task GeneralConversationRepeatedEmptyTurnsReturnSpecificRetryableFailure()
    {
        using var harness = new Harness();
        var run = (await harness.Repository.CreateAsync(GeneralRecoveryRequest(RunMode.Auto, null), null)).Snapshot.RunId;
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(NativeHandler.EmptyResponse(reasoning: true, streaming: true));
        // Bounds a hang only: a loaded CI runner needs far longer than the second this takes locally.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var subscription = harness.Notifier.Subscribe(run);
        await harness.PrepareAsync(run);
        await harness.Processor.StartAsync(deadline.Token);
        try
        {
            while (!(await harness.Repository.GetEventsAfterAsync(run, 0, deadline.Token)).Any(item => item.Type == RunEventTypes.RunFailed))
                await subscription.Reader.ReadAsync(deadline.Token);
        }
        finally { await harness.Processor.StopAsync(CancellationToken.None); }

        Assert.Equal(3, harness.Handler.Requests.Count);
        var failure = Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.RunFailed);
        Assert.Equal("provider.empty_response", failure.Data.GetProperty("errorCode").GetString());
        Assert.True(failure.Data.GetProperty("retryable").GetBoolean());
        Assert.DoesNotContain("erforderliche Operation", failure.Data.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(3, (await harness.Repository.GetCheckpointAsync(run))!.EmptyResponseRetryCount);
    }

    [Fact]
    public async Task GeneralLegacySelectedToolRemainsSelectedWhenReasoningOnlyTurnIsRetried()
    {
        using var harness = new Harness();
        var request = GeneralRecoveryRequest(RunMode.Auto, null) with { ClientCapabilities = ["visual-tools"] };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Prüfe das Bild.")],
            0, 0, 0, 0, SelectedToolName: WorkspaceTools.ImageInput, SelectedModelId: NativeHandler.ModelId, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 1
            ? NativeHandler.EmptyResponse(reasoning: true, streaming: true)
            : harness.Handler.ToolResponse("actual-image", WorkspaceTools.ImageInput, new { operation = "file", path = "test.png" }));

        await harness.TickAsync(run);

        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(2, harness.Handler.Requests.Count);
        Assert.All(harness.Handler.Requests, body => Assert.Equal("required", body.GetProperty("tool_choice").GetString()));
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var proposal = Assert.Single(events, item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.Equal(WorkspaceTools.ImageInput, proposal.Data.GetProperty("name").GetString());
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunFailed);
        Assert.Equal(0, (await harness.Repository.GetCheckpointAsync(run))!.EmptyResponseRetryCount);
    }

    [Fact]
    public async Task GeneralRecoveryDoesNotRepeatAnAlreadyCompletedTool()
    {
        using var harness = new Harness();
        var run = (await harness.Repository.CreateAsync(GeneralRecoveryRequest(RunMode.Auto, null), null)).Snapshot.RunId;
        var priorCall = new LmToolCall("previous-search", "web.search", JsonSerializer.SerializeToElement(new { query = "KI Beratung" }));
        await harness.Repository.SaveCheckpointAsync(run, new(
            [new("user", "Philosophiere über KI-Beratung."), new("assistant", null, ToolCalls: [priorCall]),
             new("tool", "{\"results\":[\"Bisherige Quelle\"]}", ToolCallId: priorCall.Id)],
            1, 1, 10, 5, SelectedModelId: NativeHandler.ModelId, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt == 1
            ? NativeHandler.EmptyResponse(reasoning: true, streaming: true)
            : harness.Handler.CompleteResponse());

        await harness.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(2, harness.Handler.Requests.Count);
        Assert.All(harness.Handler.Requests, request => Assert.Contains("Bisherige Quelle",
            request.GetProperty("messages").GetRawText(), StringComparison.Ordinal));
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0),
            item => item.Type is RunEventTypes.ServerToolStarted or RunEventTypes.ClientToolProposed);
    }

    private static RunRequest GeneralRecoveryRequest(RunMode mode, string? profile) => Request("Philosophiere über eine selbstständige KI-Beratung.") with
    {
        Mode = mode, ConversationProfile = ConversationProfile.General, SessionId = "general-recovery-session",
        PreferredGeneralModelId = NativeHandler.ModelId, ClientCapabilities = [],
        AllowedServerTools = [], CodingOptions = null, ContextProfileVersion = profile,
    };

    private static CodingWorkingState RecoveryWorkingState(string task) => CodingWorkingState.Create(task) with
    {
        Plan = [new("recovery-step", "Prüfung fortsetzen", "in_progress")],
    };

    [Fact]
    public async Task AnnouncedPlanContinuesToActualToolInsteadOfCompleting()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync("Implement and verify the requested change.");
        harness.Handler.CompletionOverride = (attempt, _) => Task.FromResult(attempt switch
        {
            1 => harness.Handler.AnnouncementResponse(),
            2 => harness.Handler.ReadResponse("next-real-step"),
            _ => harness.Handler.CompleteResponse(),
        });
        await harness.TickAsync(run);
        var saved = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(2, saved.RoundCount);
        Assert.Equal(0, saved.IncompleteResponseRetryCount);
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.RunCompleted);
        await harness.Repository.SaveClientToolResultAsync(run, new(saved.PendingProposalId!, "completed",
            JsonSerializer.SerializeToElement(new { content = "verified source" })));
        await harness.TickAsync(run);
        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(3, harness.Handler.Requests.Count);
    }

    [Fact]
    public async Task PersistentAnnouncementsCannotBecomeFalseSuccessAfterRestart()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync("Implement the requested change.");
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Implement the requested change.")],
            2, 0, 100, 10, IncompleteResponseRetryCount: 2, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(harness.Handler.AnnouncementResponse());
        await Assert.ThrowsAsync<AgentRunLimitException>(() => harness.ProcessAsync(run, CancellationToken.None));
        Assert.Equal(3, (await harness.Repository.GetCheckpointAsync(run))!.IncompleteResponseRetryCount);
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.RunCompleted);
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Cancelled")]
    public async Task NewRunRestoresSessionToolsWithoutReplayingThem(string terminal)
    {
        using var harness = new Harness();
        var request = Request() with { SessionId = "session-continuity", CodingOptions = new(WorkspacePath: "C:/project", ContinueSessionContext: true) };
        var first = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        var call = new LmToolCall("prior-read", "coding.read", JsonSerializer.SerializeToElement(new { path = "source.cs" }));
        var priorState = CodingWorkingState.Create("Original task") with
        {
            Sequence = 224,
            Evidence = Enumerable.Range(0, 224).Select(i => new CodingToolEvidence("historic-" + i,
                "coding.read", true, "source.cs", null, new string('x', 1600), i)).ToArray(),
            Facts = [new("Confirmed project architecture")],
        };
        await harness.Repository.SaveCheckpointAsync(first, new(
            [new("system", "Old policy"), new("user", "Original task"), new("assistant", null, ToolCalls: [call]),
             new("tool", "FULL_PREVIOUS_FILE_CONTENT", ToolCallId: call.Id), new("assistant", "Previous conclusion")],
            8, 4, 100, 20, WorkingState: priorState, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        if (terminal == "Completed") await harness.Repository.FinalizeConversationAsync(first, new(null, "qwen", 100, 20));
        else await harness.Repository.UpdateStateAsync(first, RunState.Cancelled);
        await harness.Repository.DeleteCheckpointAsync(first);
        Assert.Null(await harness.Repository.GetCheckpointAsync(first));
        harness.PreserveNewRunStartup = true;
        var next = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        harness.Handler.CompletionOverride = (ordinal, _) => Task.FromResult(ordinal == 1 ? harness.Handler.PrerequisitePlanResponse() : harness.Handler.ReadResponse("new-read"));
        await harness.TickAsync(next);
        var checkpoint = (await harness.Repository.GetCheckpointAsync(next))!;
        Assert.Contains(checkpoint.Messages, m => m.Role == "tool" && m.Content == "FULL_PREVIOUS_FILE_CONTENT");
        Assert.Contains(checkpoint.Messages, m => m.Content == "Previous conclusion");
        Assert.Equal(2, checkpoint.RoundCount);
        Assert.Equal(0, checkpoint.CompactionCount);
        Assert.Equal("Confirmed project architecture", Assert.Single(checkpoint.WorkingState!.Facts).Text);
        Assert.Equal(224, checkpoint.WorkingState.Evidence.Count);
        var proposals = (await harness.Repository.GetEventsAfterAsync(next, 0)).Where(e => e.Type == RunEventTypes.ClientToolProposed);
        Assert.Single(proposals);
        Assert.DoesNotContain(checkpoint.Messages, m => m.Role == "system" && m.Content == "Old policy");
        Assert.Null(await harness.Repository.GetSessionContextAsync(next, request with { SessionId = "other-session" }));
        Assert.Null(await harness.Repository.GetSessionContextAsync(next, request with { CodingOptions = new(WorkspacePath: "C:/other", ContinueSessionContext: true) }));
        Assert.Null(await harness.Repository.GetSessionContextAsync(next, request with { CodingOptions = new(WorkspacePath: "C:/project", ContinueSessionContext: false) }));
        await harness.Repository.SaveClientToolResultAsync(next, new(checkpoint.PendingProposalId!, "completed",
            JsonSerializer.SerializeToElement(new { content = "NEW_READ_CONTENT" })));
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(harness.Handler.CompleteResponse());
        await harness.TickAsync(next);
        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(next))!.State);
        Assert.Null(await harness.Repository.GetCheckpointAsync(next));
        var third = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        // Reopen the repository to exercise durable storage, not an in-memory cache.
        var reopened = new RunRepository(harness.Context.Database, harness.Notifier);
        var retained = (await reopened.GetSessionContextAsync(third, request))!;
        Assert.True(retained.PreserveSessionPromptPrefix);
        var lastNative = harness.Handler.Requests.Last().GetProperty("messages");
        Assert.Equal(lastNative.GetArrayLength() + 1, retained.Messages.Count);
        Assert.Equal(lastNative.EnumerateArray().Select(m => m.GetProperty("content").GetString()),
            CodingSourceToolContent.Project(retained.Messages.SkipLast(1).ToArray()).Select(m => m.Content ?? string.Empty));
        Assert.Contains(retained.Messages, m => m.Content == "Verified result.");
        Assert.Contains(retained.Messages, m => m.Content == "FULL_PREVIOUS_FILE_CONTENT");
        Assert.Contains(retained.Messages, m => m.Role == "tool" && m.Content!.Contains("NEW_READ_CONTENT", StringComparison.Ordinal));
        var beforeThird = harness.Handler.Requests.Count;
        harness.Handler.CompletionOverride = (ordinal, _) => Task.FromResult(ordinal == beforeThird + 1
            ? harness.Handler.PrerequisitePlanResponse() : harness.Handler.CompleteResponse());
        await harness.TickAsync(third);
        var continuedNative = harness.Handler.Requests.Last().GetProperty("messages");
        // The actual HTTP prompt, including tool definitions/messages and internal
        // hints, keeps the entire previous input as a prefix after repository reopen.
        Assert.Equal(lastNative.EnumerateArray().Select(m => m.GetRawText()),
            continuedNative.EnumerateArray().Take(lastNative.GetArrayLength()).Select(m => m.GetRawText()));
    }

    [Theory]
    [InlineData("Cancelled", true, true)]
    [InlineData("Cancelled", false, false)]
    [InlineData("Completed", true, false)]
    public async Task FortsetzenKeepsTheStoredPlanOfTheStoppedRunWithoutPlanningAgain(string terminal, bool resume, bool reusesPlan)
    {
        using var harness = new Harness();
        var request = Request() with { SessionId = "session-resume", CodingOptions = new(WorkspacePath: "C:/project", ContinueSessionContext: true) };
        var first = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        var stored = CodingWorkingState.Create("Original task") with
        {
            Sequence = 12, Phase = "editing", NextStep = "Phase 2 umsetzen",
            Plan = [new("s1", "Phase 1: Analyse", "completed"), new("s2", "Phase 2: Umsetzung", "in_progress"), new("s3", "Phase 3: Prüfung", "pending")],
            AcceptanceCriteria = [new("a1", "Build ist grün", "pending")],
        };
        await harness.Repository.SaveCheckpointAsync(first, new(
            [new("system", "Old policy"), new("user", "Original task"), new("assistant", "Phase 1 erledigt.")],
            3, 2, 100, 20, WorkingState: stored, SciencePlanInitialized: true, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        if (terminal == "Completed") await harness.Repository.FinalizeConversationAsync(first, new(null, "qwen", 100, 20));
        else await harness.Repository.UpdateStateAsync(first, RunState.Cancelled);
        await harness.Repository.DeleteCheckpointAsync(first);

        harness.PreserveNewRunStartup = true;
        var continuation = request with { CodingOptions = request.CodingOptions! with { ResumeWorkingPlan = resume } };
        var next = (await harness.Repository.CreateAsync(continuation, null)).Snapshot.RunId;
        // The model goes straight to work: no coding.updatePlan first.
        harness.Handler.CompletionOverride = (_, _) => Task.FromResult(harness.Handler.ReadResponse("resume-read"));
        if (!reusesPlan)
        {
            // Without "Fortsetzen" of a stopped run the new run must plan first: the read is refused every time and
            // never executed, so a model that keeps skipping the plan ends the run.
            await Assert.ThrowsAsync<CodingInvalidToolLoopException>(() => harness.TickAsync(next));
            Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(next, 0), e => e.Type == RunEventTypes.ClientToolProposed);
            return;
        }
        await harness.TickAsync(next);
        var checkpoint = (await harness.Repository.GetCheckpointAsync(next))!;
        var proposals = (await harness.Repository.GetEventsAfterAsync(next, 0)).Where(e => e.Type == RunEventTypes.ClientToolProposed).ToArray();
        {
            // The stored plan, position and task continue unchanged; the read runs without a plan round.
            Assert.Single(proposals);
            Assert.True(checkpoint.SciencePlanInitialized);
            Assert.Equal(stored.Plan, checkpoint.WorkingState!.Plan);
            Assert.Equal(stored.AcceptanceCriteria, checkpoint.WorkingState.AcceptanceCriteria);
            Assert.Equal("editing", checkpoint.WorkingState.Phase);
            Assert.Equal("Original task", checkpoint.WorkingState.OriginalTask);
            var scope = Assert.Single(checkpoint.Messages, m => m.Content?.StartsWith(CodingSessionContext.ResumedPlanMarker, StringComparison.Ordinal) == true);
            Assert.Contains("Phase 2: Umsetzung", scope.Content, StringComparison.Ordinal);
            Assert.DoesNotContain(checkpoint.Messages, m => m.Content?.StartsWith(ScienceInitialPlanGuard.Marker, StringComparison.Ordinal) == true);
        }
    }

    [Fact]
    public async Task ToolRoundsAndFollowUpKeepExactNativePrefixAcrossClientWaits()
    {
        using var harness = new Harness();
        var request = Request("Read, edit and verify source.cs.") with
        {
            SessionId = "native-tool-prefix",
            CodingOptions = new(WorkspacePath: "C:/project", ContinueSessionContext: true),
        };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        harness.Handler.EmitReasoning = true;
        harness.Handler.CompletionOverride = (ordinal, _) => Task.FromResult(ordinal switch
        {
            1 => harness.Handler.ReadResponse("read-source"),
            2 => harness.Handler.EditResponse("edit-source", new string('x', 4096)),
            _ => harness.Handler.CompleteResponse(),
        });

        await harness.TickAsync(run);
        var waitingForRead = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.True(waitingForRead.PreserveSessionPromptPrefix);
        Assert.True(waitingForRead.WorkingStatePromptIncluded);
        Assert.Equal("Prüfplan für diesen Modellturn.", waitingForRead.Messages[^1].ReasoningContent);
        await harness.Repository.SaveClientToolResultAsync(run, new(waitingForRead.PendingProposalId!, "completed",
            JsonSerializer.SerializeToElement(new { path = "source.cs", content = new string('x', 4096), sha256 = new string('a', 64) })));

        // Each Tick constructs the processor's local state again from its checkpoint.
        await harness.TickAsync(run);
        var waitingForEdit = (await harness.Repository.GetCheckpointAsync(run))!;
        AssertNativePrefix(harness.Handler.Requests[0], harness.Handler.Requests[1]);
        Assert.Equal(1, CountWorkingStates(harness.Handler.Requests[1]));
        var replayedRead = harness.Handler.Requests[1].GetProperty("messages").EnumerateArray()
            .Single(message => message.TryGetProperty("tool_calls", out var calls)
                && calls[0].GetProperty("id").GetString() == "read-source");
        Assert.Equal("Prüfplan für diesen Modellturn.", replayedRead.GetProperty("reasoning_content").GetString());
        Assert.Single(waitingForEdit.WorkingState!.Evidence);
        await harness.Repository.SaveClientToolResultAsync(run, new(waitingForEdit.PendingProposalId!, "completed",
            JsonSerializer.SerializeToElement(new { path = "source.cs", sha256 = new string('b', 64), written = true })));

        await harness.TickAsync(run);
        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        AssertNativePrefix(harness.Handler.Requests[1], harness.Handler.Requests[2]);
        Assert.Equal(1, CountWorkingStates(harness.Handler.Requests[2]));
        var replayedEdit = harness.Handler.Requests[2].GetProperty("messages").EnumerateArray()
            .Single(message => message.TryGetProperty("tool_calls", out var calls)
                && calls[0].GetProperty("id").GetString() == "edit-source");
        using var editArguments = JsonDocument.Parse(replayedEdit.GetProperty("tool_calls")[0]
            .GetProperty("function").GetProperty("arguments").GetString()!);
        Assert.Equal(new string('x', 4096), editArguments.RootElement.GetProperty("oldText").GetString());
        Assert.False(editArguments.RootElement.TryGetProperty("_goCompletedArguments", out _));
        Assert.False(editArguments.RootElement.TryGetProperty("_missumCompletedArguments", out _));
        Assert.Equal("Prüfplan für diesen Modellturn.", replayedEdit.GetProperty("reasoning_content").GetString());

        harness.PreserveNewRunStartup = true;
        harness.Handler.CompletionOverride = (ordinal, _) => Task.FromResult(ordinal == 4 ? harness.Handler.PrerequisitePlanResponse() : harness.Handler.CompleteResponse());
        var next = (await harness.Repository.CreateAsync(request with
        {
            Messages = [new("user", [new("text", "Which file did you just change?")])],
        }, null)).Snapshot.RunId;
        var persisted = (await new RunRepository(harness.Context.Database, harness.Notifier).GetSessionContextAsync(next, request))!;
        Assert.Equal(2, persisted.WorkingState!.Evidence.Count);
        await harness.TickAsync(next);
        AssertNativePrefix(harness.Handler.Requests[2], harness.Handler.Requests[3]);
        Assert.Equal(2, CountWorkingStates(harness.Handler.Requests[3]));
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0), item =>
            item.Type == RunEventTypes.ContextChanged && item.Data.GetProperty("wasCompacted").GetBoolean());

        static int CountWorkingStates(JsonElement request) => request.GetProperty("messages").EnumerateArray()
            .Count(message => message.TryGetProperty("content", out var content)
                && content.GetString()?.StartsWith(CodingEvidenceContext.Marker, StringComparison.Ordinal) == true);

        static void AssertNativePrefix(JsonElement previous, JsonElement next)
        {
            var prefix = previous.GetProperty("messages");
            Assert.Equal(prefix.EnumerateArray().Select(message => message.GetRawText()),
                next.GetProperty("messages").EnumerateArray().Take(prefix.GetArrayLength()).Select(message => message.GetRawText()));
            Assert.Equal(previous.GetProperty("tools").GetRawText(), next.GetProperty("tools").GetRawText());
        }
    }

    [Fact]
    public async Task UnchangedReviewPlanReceivesRecoveryThenTwoActualCommandsRemainAvailable()
    {
        using var harness = new Harness();
        var request = Request("Run the authorized test command twice and report its actual result.") with
        {
            ClientCapabilities = ["coding", "coding.process", "coding.evidence"],
        };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        var initial = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Run tests"),
            JsonSerializer.Deserialize<JsonElement>("""{"steps":[{"id":"run-tests","title":"Run unit tests","status":"in_progress"}],"phase":"review"}"""));
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Run the tests twice.")], 0, 0, 0, 0, WorkingState: initial, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (ordinal, _) =>
        {
            var offered = harness.Handler.Requests[^1].GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
            Assert.Contains(ModelRuntimeClient.ToTransportToolName(ClientToolNames.CodingCommand), offered);
            if (ordinal <= 2)
                return Task.FromResult(harness.Handler.ToolResponse("plan-noop-" + ordinal, CodingWorkingStateTools.PlanTool,
                    new { steps = new[] { new { id = "run-tests", status = "in_progress" } }, phase = "review" }));
            // The plan tool stays offered after unchanged plans: strict native parsers (llama.cpp peg-native)
            // reject a call to a hidden tool before Missum can answer it.
            Assert.Contains(ModelRuntimeClient.ToTransportToolName(CodingWorkingStateTools.PlanTool), offered);
            return Task.FromResult(ordinal <= 4
                ? harness.Handler.ToolResponse("test-" + ordinal, ClientToolNames.CodingCommand,
                    new { executable = "python", arguments = PlanRecoveryTestArguments })
                : harness.Handler.CompleteResponse());
        };

        for (var index = 0; index < 2; index++)
        {
            await harness.TickAsync(run);
            var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
            Assert.NotNull(checkpoint.PendingProposalId);
            var proposal = (await harness.Repository.GetToolProposalAsync(checkpoint.PendingProposalId!, run))!;
            Assert.Equal(ClientToolNames.CodingCommand, proposal.Name);
            Assert.Equal(index == 0 ? 2 : 0, checkpoint.WorkingState!.ConsecutivePlanNoOps);
            if (index == 0) Assert.Equal(initial.Sequence, checkpoint.WorkingState.Sequence);
            await harness.Repository.SaveClientToolResultAsync(run, new(checkpoint.PendingProposalId!, "completed",
                JsonSerializer.SerializeToElement(new { success = true, exitCode = 0, stdout = "3 tests passed", stderr = "" })));
        }
        await harness.TickAsync(run);
        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var planReceipts = events.Where(item => item.Type == RunEventTypes.ServerToolCompleted).ToArray();
        Assert.Equal(2, planReceipts.Length);
        Assert.All(planReceipts, item =>
        {
            Assert.True(item.Data.GetProperty("success").GetBoolean());
            Assert.False(item.Data.GetProperty("result").GetProperty("changed").GetBoolean());
            Assert.Contains("„run-tests“ weiter", item.Data.GetProperty("result").GetProperty("message").GetString(), StringComparison.Ordinal);
        });
        Assert.Equal(2, events.Count(item => item.Type == RunEventTypes.ClientToolProposed));
    }

    [Fact]
    public async Task PersistentIdenticalPlanLoopStopsAfterBoundedReceiptsAndSurvivesCheckpointReload()
    {
        using var harness = new Harness();
        var run = await harness.CreateAsync();
        var state = CodingWorkingState.Create("Inspect real files") with { Phase = "review" };
        await harness.Repository.SaveCheckpointAsync(run, new([new("user", "Inspect real files")], 0, 0, 0, 0, WorkingState: state, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (ordinal, _) => Task.FromResult(
            harness.Handler.ToolResponse("unchanged-" + ordinal, CodingWorkingStateTools.PlanTool, new { phase = "review" }));
        var error = await Assert.ThrowsAsync<AgentRunLimitException>(() => harness.TickAsync(run));
        Assert.Contains("unveränderten Arbeitsplan", error.Message, StringComparison.Ordinal);
        Assert.Equal(CodingPlanProgressGuard.MaximumNoOps, harness.Handler.Requests.Count);
        Assert.Equal(CodingPlanProgressGuard.MaximumNoOps,
            (await harness.Repository.GetCheckpointAsync(run))!.WorkingState!.ConsecutivePlanNoOps);
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.RunCompleted);
        await Assert.ThrowsAsync<AgentRunLimitException>(() => harness.TickAsync(run));
        Assert.Equal(CodingPlanProgressGuard.MaximumNoOps, harness.Handler.Requests.Count);
    }

    [Fact]
    public async Task ExplicitMediaAnalysisToolFailureProducesFailedRunInsteadOfCompleted()
    {
        using var harness = new Harness();
        var request = Request() with
        {
            Mode = RunMode.General, PreferredCodingModelId = null, ClientCapabilities = [], CodingOptions = null,
            Workload = new(RunWorkloadKind.MediaAnalysis, UploadId: "missing-upload",
                Options: new Dictionary<string, string> { ["mediaType"] = "image/png" }),
        };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await harness.TickAsync(run);
        var snapshot = (await harness.Repository.GetAsync(run))!;
        Assert.Equal(RunState.Failed, snapshot.State);
        Assert.Equal("media.upload_unavailable", snapshot.ErrorCode);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var receipt = Assert.Single(events, item => item.Type == RunEventTypes.ServerToolCompleted);
        Assert.False(receipt.Data.GetProperty("success").GetBoolean());
        Assert.Equal("media.upload_unavailable", receipt.Data.GetProperty("errorCode").GetString());
        Assert.Single(events, item => item.Type == RunEventTypes.RunFailed);
        Assert.DoesNotContain(events, item => item.Type is RunEventTypes.RunCompleted or RunEventTypes.ArtifactCreated);
        Assert.Empty(harness.Handler.Models);
    }

    [Theory]
    [InlineData(RunMode.Coding)]
    [InlineData(RunMode.General)]
    public async Task ConversationCanRecoverFromTheSameMediaToolFailure(RunMode mode)
    {
        using var harness = new Harness();
        var request = Request() with
        {
            Mode = mode, PreferredGeneralModelId = NativeHandler.ModelId,
            PreferredCodingModelId = mode == RunMode.Coding ? NativeHandler.ModelId : null,
            ClientCapabilities = mode == RunMode.Coding ? ["coding"] : [],
            CodingOptions = mode == RunMode.Coding ? new() : null,
            AllowedServerTools = ["media.analyze"],
        };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        LmToolCall[] calls = [new("media-failure", "media.analyze",
            JsonSerializer.SerializeToElement(new { uploadId = "upload-00000000000000000000000000000000", prompt = "Analyze the image." }))];
        await harness.Repository.SaveCheckpointAsync(run,
            new([new("user", "Analyze the image or explain why it cannot be read."), new("assistant", ToolCalls: calls)],
                1, 1, 0, 0, ActiveToolCalls: calls, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.TickAsync(run);
        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var receipt = Assert.Single(events, item => item.Type == RunEventTypes.ServerToolCompleted);
        Assert.False(receipt.Data.GetProperty("success").GetBoolean());
        Assert.Equal("media.upload_unavailable", receipt.Data.GetProperty("errorCode").GetString());
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunFailed);
        Assert.Single(events, item => item.Type == RunEventTypes.RunCompleted);
        Assert.Single(harness.Handler.Models);
    }

    private static void AssertGermanReasoningInstruction(JsonElement request)
    {
        var systemText = string.Join("\n", request.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("role").GetString() == "system")
            .Select(message => message.GetProperty("content").GetString()));
        Assert.Contains(CodingAgentPolicy.ResponseLanguagePrompt, systemText, StringComparison.Ordinal);
        Assert.Equal(2, systemText.Split(CodingAgentPolicy.ResponseLanguagePrompt, StringSplitOptions.None).Length);
    }

    [Fact]
    public async Task ScientificRunCanFinishOpenWithoutClaimingScientificSuccessOrLosingItsState()
    {
        using var harness = new Harness();
        var request = Request("Untersuche die Hypothese.") with
        { WorkflowProfile = ScienceSkill.Profile, CodingOptions = new(WorkspacePath: "C:/science") };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        // This scenario starts after a genuinely saved plan found a concrete
        // external blocker. Initial-plan admission is covered separately.
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(
            CodingWorkingState.Create("Untersuche die Hypothese.") with { Science = new(ScienceSkill.Profile, []) },
            JsonSerializer.Deserialize<JsonElement>("""
                {"steps":[{"id":"hypothesis","title":"Hypothese anhand der Randbedingungen prüfen","status":"pending"}],
                 "scienceStages":[{"id":"hypothesis","question":"Gilt die Hypothese unter den vorgegebenen Randbedingungen?",
                   "strategy":"Voraussetzungen gegen die tatsächlich bereitgestellten Messdaten prüfen",
                   "blockers":["Die ausdrücklich benötigten Messdaten wurden noch nicht bereitgestellt; ohne diese ist keine Entscheidung über die Hypothese möglich."]}]}
                """));
        await harness.Repository.SaveCheckpointAsync(run,
            new(RunProcessor.CreateInitialMessages(request, "coding", []), 1, 0, 0, 0,
                WorkingState: state, SciencePlanInitialized: true, PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        await harness.DriveUntilCompletedAsync(run);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var completed = Assert.Single(events, item => item.Type == RunEventTypes.RunCompleted);
        Assert.Equal("open", completed.Data.GetProperty("scientificOutcome").GetString());
        Assert.Contains(events, item => item.Type == RunEventTypes.TextDelta && item.Data.GetProperty("delta").GetString()!.Contains("Teilabschluss", StringComparison.Ordinal));
        Assert.Contains(harness.Handler.Requests, request => request.GetProperty("messages").GetRawText().Contains(ScienceSkill.Marker.Trim(), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScienceClosureDoesNotIssueAdditionalFileReadsOrHashChecks(bool changedExternally)
    {
        using var harness = new Harness();
        var request = Request("Prüfe die gespeicherte Quelle.") with
        { WorkflowProfile = ScienceSkill.Profile, SessionId = Guid.NewGuid().ToString(), CodingOptions = new(WorkspacePath: "C:/science") };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        harness.Handler.CompletionOverride = async (round, _) =>
        {
            if (round == 1) return harness.Handler.ToolBatchResponse([new("plan", "coding.updatePlan", JsonSerializer.Deserialize<JsonElement>("""
                {"steps":[{"id":"s","title":"Quelle prüfen","status":"in_progress"}],"scienceStages":[{"id":"s","question":"Was belegt die Quelle?","strategy":"Originaldatei lesen","checks":[{"id":"source","kind":"source","required":true}]}]}
                """))]);
            if (round == 2) return harness.Handler.ReadResponse("read");
            if (round == 3)
            {
                // The read receipt stays in the working state as an independent record;
                // the plan closes its stage from the documented outcome alone.
                Assert.Single((await harness.Repository.GetCheckpointAsync(run, CancellationToken.None))!
                    .WorkingState!.Evidence, item => item.Tool == "coding.read");
                return harness.Handler.ToolBatchResponse([new("close", "coding.updatePlan", JsonSerializer.SerializeToElement(new
                {
                    steps = new[] { new { id = "s", title = "Quelle prüfen", status = "completed" } },
                    scienceStages = new[] { new { id = "s", outcome = "clarified" } },
                }))]);
            }
            return harness.Handler.CompleteResponse();
        };
        var proposals = 0;
        for (var i = 0; i < 8; i++)
        {
            await harness.TickAsync(run);
            if ((await harness.Repository.GetAsync(run))!.State == RunState.Completed) break;
            var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
            Assert.NotNull(checkpoint.PendingProposalId);
            var sha = proposals++ == 1 && changedExternally ? new string('b', 64) : new string('a', 64);
            await harness.Repository.SaveClientToolResultAsync(run, new(checkpoint.PendingProposalId!, "completed",
                JsonSerializer.SerializeToElement(new { success = true, path = "source.cs", sha256 = sha, content = "Original source" })));
        }
        Assert.Equal(1, proposals);
        Assert.Equal(4, harness.Handler.Requests.Count);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Equal("clarified", Assert.Single(events, item => item.Type == RunEventTypes.RunCompleted).Data.GetProperty("scientificOutcome").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeveralStagesCompleteInOneBatchAndAnOpenOutcomeOnlyHoldsItsStages(bool outcomeStillOpen)
    {
        using var harness = new Harness();
        var request = Request("Publikation und Rechnung prüfen.") with
        { WorkflowProfile = ScienceSkill.Profile, ContextProfileVersion = "compact-v1", CodingOptions = new(WorkspacePath: "C:/science") };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(
            CodingWorkingState.Create("Publikation und Rechnung prüfen.") with { Science = new(ScienceSkill.Profile, []) },
            JsonSerializer.Deserialize<JsonElement>("""
                {"steps":[{"id":"s1","title":"Phase 1: Publikation prüfen","status":"in_progress"},{"id":"s2","title":"Phase 2: Rechnung prüfen"}],
                 "scienceStages":[{"id":"s1","question":"Ist die Publikation konsistent?","strategy":"Publikation lesen","checks":[
                   {"id":"pub-phase1","kind":"publication","required":true,"paths":["Publikation.md"]}]},
                 {"id":"s2","question":"Ist die Rechnung konsistent?","strategy":"Numerisch prüfen","dependsOn":["s1"],"checks":[
                   {"id":"calc","kind":"numeric","required":true}]}]}
                """));
        state = CodingWorkingStateReducer.ObserveToolResult(state,
            new("publication-receipt", "coding.edit", JsonSerializer.Deserialize<JsonElement>("""{"path":"Publikation.md"}""")),
            """{"success":true,"applied":true,"path":"Publikation.md"}""");
        state = CodingWorkingStateReducer.ObserveToolResult(state,
            new("process-receipt", "coding.command", JsonSerializer.Deserialize<JsonElement>("{}")),
            """{"success":true,"exitCode":0,"stdout":"gamma_n_check.py: OK"}""");
        await harness.Repository.SaveCheckpointAsync(run,
            new(RunProcessor.CreateInitialMessages(request, "coding", [], "compact-v1"), 1, 0, 0, 0,
                WorkingState: state, SciencePlanInitialized: true, ContextProfileVersion: "compact-v1", PlanFormatVersion: CodingPlanFormat.CurrentVersion));
        harness.Handler.CompletionOverride = (round, _) =>
        {
            if (round > 1)
                return Task.FromResult(outcomeStillOpen ? harness.Handler.ReadResponse("read-for-repair") : harness.Handler.CompleteResponse());
            return Task.FromResult(harness.Handler.ToolBatchResponse([new("batch-completion", "coding.updatePlan",
                JsonSerializer.SerializeToElement(new
                {
                    steps = new[] {
                        new { id = "s1", title = "Phase 1: Publikation prüfen", status = "completed" },
                        new { id = "s2", title = "Phase 2: Rechnung prüfen", status = "completed" },
                    },
                    scienceStages = new[] {
                        new { id = "s1", outcome = outcomeStillOpen ? "open" : "clarified" },
                        new { id = "s2", outcome = "clarified" },
                    },
                }))]));
        };
        await harness.TickAsync(run);
        var receipt = Assert.Single(await harness.Repository.GetServerToolCompletedEventsAsync(run));
        var result = receipt.Data.GetProperty("result");
        Assert.True(receipt.Data.GetProperty("success").GetBoolean());
        // Candidate lists belonged to the retired evidence lookup.
        Assert.DoesNotContain("candidates", result.GetRawText(), StringComparison.Ordinal);
        if (outcomeStillOpen)
        {
            var notes = result.GetProperty("notes").EnumerateArray().Select(note => note.GetString()!).ToArray();
            Assert.Contains(notes, note => note.Contains("s1 (outcome)", StringComparison.Ordinal));
            Assert.Contains(notes, note => note.Contains("„s2“ wird abgeschlossen, sobald ihre Voraussetzung abgeschlossen ist: s1.", StringComparison.Ordinal));
            var stages = (await harness.Repository.GetCheckpointAsync(run))!.WorkingState!.Science!.Stages;
            Assert.All(stages, stage => Assert.True(stage.CompletionPending));
            Assert.Equal("clarified", stages[1].Outcome);
        }
        else
            Assert.All(result.GetProperty("storedSteps").EnumerateArray(), step => Assert.Equal("completed", step.GetProperty("status").GetString()));
    }

    private sealed class Harness : IDisposable
    {
        internal TestServerContext Context { get; } = new();
        private readonly ServiceProvider _services;
        private readonly HttpClient _http;
        internal NativeHandler Handler { get; } = new();
        internal RunRepository Repository { get; }
        internal RunProcessor Processor { get; }
        internal RunWorkChannel Queue { get; }
        internal RunEventNotifier Notifier { get; }
        internal Harness()
        {
            Context.Options.ModelRuntimeUri = new("http://native.test");
            _http = new(Handler);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMissumAiServerServices(Context.Options, includeHostedServices: false);
            services.AddSingleton(Context.Database);
            services.AddSingleton(new ModelRuntimeClient(_http, Context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance));
            _services = services.BuildServiceProvider();
            Repository = _services.GetRequiredService<RunRepository>();
            Processor = _services.GetRequiredService<RunProcessor>();
            Queue = _services.GetRequiredService<RunWorkChannel>();
            Notifier = _services.GetRequiredService<RunEventNotifier>();
        }
        internal async Task<string> CreateAsync(string? prompt = null) =>
            (await Repository.CreateAsync(prompt is null ? Request() : Request(prompt), null)).Snapshot.RunId;
        internal bool PreserveNewRunStartup { get; set; }
        internal async Task PrepareAsync(string run)
        {
            // These scenarios exercise post-planning execution. The mandatory first
            // plan round is covered independently by ScienceInitialPlanTests.
            var checkpoint = await Repository.GetCheckpointAsync(run);
            var request = await Repository.GetRequestAsync(run);
            if (checkpoint is null && PreserveNewRunStartup) return;
            if (request?.Mode == RunMode.Coding && request.WorkflowProfile != ScienceSkill.Profile
                && checkpoint?.SciencePlanInitialized != true)
            {
                var state = checkpoint?.WorkingState ?? CodingWorkingState.Create("Fixture execution");
                if (state.Plan.Count == 0)
                    state = state with { Plan = [new("fixture-prerequisite", "Phase 1: Fixture execution", "completed")] };
                checkpoint ??= new(RunProcessor.CreateInitialMessages(request, "coding", []), 0, 0, 0, 0);
                await Repository.SaveCheckpointAsync(run, checkpoint with { WorkingState = state, SciencePlanInitialized = true });
            }
        }
        internal async Task ProcessAsync(string run, CancellationToken token)
        {
            await PrepareAsync(run);
            await Processor.ProcessAsync(run, token);
        }
        internal async Task TickAsync(string run)
        {
            try { await ProcessAsync(run, CancellationToken.None); }
            catch (RunWaitingForClientException) { }
        }
        internal async Task DriveUntilCompletedAsync(string run)
        {
            for (var attempt = 0; attempt < 30; attempt++)
            {
                await TickAsync(run);
                if ((await Repository.GetAsync(run))!.State == RunState.Completed) return;
            }
            Assert.Fail("The single-agent run did not complete.");
        }
        public void Dispose() { _services.Dispose(); _http.Dispose(); Context.Dispose(); }
    }

    private sealed class NativeHandler : HttpMessageHandler
    {
        internal const string ModelId = "coding/Qwen3.8-WorkingStateFixture-Q4~abc123";
        internal int ContextLength { get; set; } = 32768;
        internal Func<JsonElement, int>? InputTokenCount { get; set; }
        private string[] Tags => ["missum-context-train:" + ContextLength];
        private string[] ChildTags => ["missum-context-train:" + ContextLength, "missum-agent-instance:subagent", "missum-base-model:" + ModelId];
        private int _concurrent;
        internal int MaximumConcurrent { get; private set; }
        internal bool AdaptiveScenario { get; set; }
        internal Func<int, CancellationToken, Task<HttpResponseMessage>>? CompletionOverride { get; set; }
        internal List<string?> Efforts { get; } = [];
        internal List<string> Models { get; } = [];
        internal List<JsonElement> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models")
            {
                return Json(new { data = new[]
                {
                    new { id = ModelId, tags = Tags, status = new { value = "loaded" } },
                    new { id = ModelId + "@subagent", tags = ChildTags, status = new { value = "loaded" } },
                } });
            }
            if (path == "/agents/status") return Json(new
            {
                allowed = true, modelId = ModelId, instanceId = ModelId + "@subagent", gpuIndex = 1,
                executionMode = "parallel", requiredBytes = 1_000L, freeBytes = 2_000L,
            });
            if (path == "/props") return Json(new { default_generation_settings = new { n_ctx = ContextLength } });
            if (path is "/sessions/prepare" or "/sessions/save") return Json(new { success = true });
            if (path == "/v1/chat/completions/input_tokens")
            {
                if (InputTokenCount is null) return Json(new { input_tokens = 64 });
                using var counted = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                return Json(new { input_tokens = InputTokenCount(counted.RootElement.Clone()) });
            }
            if (path != "/v1/chat/completions") throw new InvalidOperationException("Unexpected endpoint " + path);
            var concurrent = Interlocked.Increment(ref _concurrent);
            MaximumConcurrent = Math.Max(MaximumConcurrent, concurrent);
            try
            {
                await Task.Delay(2, cancellationToken);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Requests.Add(body.RootElement.Clone());
                Models.Add(body.RootElement.GetProperty("model").GetString()!);
                if (CompletionOverride is not null)
                    return await CompletionOverride(Requests.Count, cancellationToken);
                if (AdaptiveScenario)
                {
                    var effort = body.RootElement.GetProperty("chat_template_kwargs").TryGetProperty("reasoning_effort", out var requestedEffort)
                        ? requestedEffort.GetString() : "none";
                    Efforts.Add(effort);
                    if (effort == "medium")
                    {
                        if (!body.RootElement.TryGetProperty("tools", out var offered) || offered.GetArrayLength() == 0)
                            return Answer("COMPACTED_NOT_FINAL");
                        var names = offered.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
                        Assert.DoesNotContain(ModelRuntimeClient.ToTransportToolName("coding.write"), names);
                        Assert.DoesNotContain(ModelRuntimeClient.ToTransportToolName("coding.edit"), names);
                        Assert.DoesNotContain(ModelRuntimeClient.ToTransportToolName("coding.command"), names);
                        Assert.Contains(ModelRuntimeClient.ToTransportToolName("coding.updatePlan"), names);
                        return Answer("DRAFT_ANSWER");
                    }
                    return Answer("MAXIMUM_VERIFIED");
                }
                return Answer("Single-agent completed.");
            }
            finally { Interlocked.Decrement(ref _concurrent); }
        }
        internal bool EmitReasoning { get; set; }
        internal const string EmptyTurnReasoning = "REASONING_ONLY_NOT_AN_EXECUTABLE_CALL: Die gespeicherte Änderung als Nächstes prüfen.";
        internal HttpResponseMessage PrerequisitePlanResponse() => ToolResponse("initial-plan", "coding.updatePlan",
            new { steps = new[] { new { id = "fixture-prerequisite", title = "Phase 1: Fixture execution", status = "completed" } } });
        internal HttpResponseMessage CompleteResponse() => Answer("Verified result.");
        internal HttpResponseMessage ToolBatchResponse(IEnumerable<LmToolCall> calls) => Answer(null,
            calls.Select(call => (object)new
            {
                id = call.Id, type = "function", function = new
                {
                    name = ModelRuntimeClient.ToTransportToolName(call.Name), arguments = call.Arguments.GetRawText(),
                },
            }).ToArray());
        internal HttpResponseMessage InvalidEditBatchResponse(int attempt, int count) => Answer(null,
            Enumerable.Range(0, count).Select(index => (object)new
            {
                id = $"invalid-{attempt}-{index}", type = "function", function = new
                {
                    name = ModelRuntimeClient.ToTransportToolName("coding.edit"), arguments = "{}",
                },
            }).ToArray());
        internal HttpResponseMessage ToolResponse(string id, string name, object arguments) => Answer(null, new
        {
            id, type = "function", function = new
            {
                name = ModelRuntimeClient.ToTransportToolName(name), arguments = JsonSerializer.Serialize(arguments),
            },
        });
        internal HttpResponseMessage AnnouncementResponse() => Answer("Ich erstelle zunächst einen strukturierten Arbeitsplan für diese mehrstufige Aufgabe, um die verschiedenen Teilschritte nachvollziehbar zu halten.");
        internal HttpResponseMessage ReadResponse(string id) => Answer(null, new
        {
            id, type = "function", function = new
            {
                name = ModelRuntimeClient.ToTransportToolName("coding.read"),
                arguments = JsonSerializer.Serialize(new { path = "source.cs" }),
            },
        });
        internal HttpResponseMessage EditResponse(string id, string oldText) => Answer(null, new
        {
            id, type = "function", function = new
            {
                name = ModelRuntimeClient.ToTransportToolName("coding.edit"),
                arguments = JsonSerializer.Serialize(new { path = "source.cs", oldText, newText = "replacement" }),
            },
        });
        internal static HttpResponseMessage EmptyResponse(bool reasoning, bool streaming = false)
        {
            var message = new { role = "assistant", content = (string?)null, reasoning_content = reasoning ? EmptyTurnReasoning : null };
            if (!streaming)
                return Json(new
                {
                    choices = new[] { new { message, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 64, completion_tokens = 8 },
                });
            var delta = JsonSerializer.Serialize(new { choices = new[] { new { delta = message } } });
            var finish = JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 64, completion_tokens = 8 },
            });
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {delta}\n\ndata: {finish}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
            };
        }
        private HttpResponseMessage Answer(string? content, params object[] calls) => Json(new
        {
            choices = new[] { new { message = new { role = "assistant", content, reasoning_content = EmitReasoning ? "Prüfplan für diesen Modellturn." : null, tool_calls = calls }, finish_reason = calls.Length > 0 ? "tool_calls" : "stop" } },
            usage = new { prompt_tokens = 64, completion_tokens = 8 },
        });
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
