using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Missum.Ai.Server.Tests;

public sealed class SubagentOrchestrationTests
{
    private const string ModelId = "coding/Qwen-Fixture-Q4~123456";

    [Theory]
    [InlineData(SubagentToolNames.Spawn, false)]
    [InlineData(SubagentToolNames.Spawn, true)]
    public async Task CodingParentReceivesEntireDelegatedReportBeyondOrdinaryToolPreviewLimit(string toolName, bool includeReasoning)
    {
        using var context = new TestServerContext();
        var report = "Anfang des Berichts mit Größen und Einheiten.\n" + new string('a', 20_000)
            + "\nENTSCHEIDENDER_BEFUND_IN_DER_MITTE\n" + new string('b', 20_000) + "\nOffene Punkte am Ende.";
        using var handler = new DualAgentHandler(childImmediatelyComplete: true) { ChildReport = report, EmitChildReasoning = true };
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var request = Request() with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = ModelId,
            AllowedServerTools = ["web.search", "web.fetch", "web.deepResearch"],
            IncludeReasoningText = includeReasoning ? true : null,
        };
        var parent = (await repository.CreateAsync(request, null)).Snapshot;
        var call = new LmToolCall("delegated-report", toolName, JsonSerializer.SerializeToElement(new { task = "Originalquellen auswerten." }));
        await repository.SaveCheckpointAsync(parent.RunId, new(
            [new("system", "Stable parent policy"), new("user", "Vollständige Recherche übernehmen."), new("assistant", ToolCalls: [call])],
            1, 0, 0, 0, ActiveToolCalls: [call], SelectedModelId: ModelId, UseStableSubagentToolCatalog: true,
            WorkingState: CodingWorkingState.Create("Vollständige Recherche übernehmen.") with
            {
                Plan = [new("s1", "Recherche delegieren und Bericht übernehmen", "in_progress")],
            }, PlanFormatVersion: CodingPlanFormat.CurrentVersion, SciencePlanInitialized: true));
        using var timeout = new CancellationTokenSource(HangGuard.Limit);

        await provider.GetRequiredService<RunProcessor>().ProcessAsync(parent.RunId, timeout.Token);

        Assert.Equal(RunState.Completed, (await repository.GetAsync(parent.RunId))!.State);
        Assert.NotNull(handler.FinalDelegatedReceipt);
        using var receipt = JsonDocument.Parse(handler.FinalDelegatedReceipt!);
        var reportField = toolName == "web.deepResearch" ? "summary" : "result";
        Assert.Equal(report, receipt.RootElement.GetProperty(reportField).GetString());
        Assert.False(receipt.RootElement.TryGetProperty("truncated", out _));
        Assert.Equal(1, handler.ChildTurns);
        Assert.Null(handler.PreparedPrefixMismatch);
        var child = Assert.Single(await repository.GetSubagentRunsAsync(parent.RunId));
        // The GPU1 replica stays resident with its main model for the next delegation.
        Assert.False(handler.ReplicaUnloaded.Task.IsCompleted);
        Assert.Equal(report, CodingTextReconciler.Project(await repository.GetVisibleTextEventsAsync(child.Snapshot.RunId)));
        Assert.True(await repository.HasConsumedSubagentResultAsync(parent.RunId, child.Snapshot.RunId));
        var childEvents = await repository.GetEventsAfterAsync(child.Snapshot.RunId, 0);
        // "Denkprozess anzeigen": the app that asked for the reasoning text gets the child's too; the model never does.
        Assert.Equal(includeReasoning, childEvents.Any(item => item.Type == RunEventTypes.ReasoningDelta));
        Assert.DoesNotContain("PRIVATE_CHILD_REASONING", handler.FinalDelegatedReceipt!, StringComparison.Ordinal);
        Assert.Contains(childEvents, item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("state").GetString() == "reasoningStarted");
        Assert.Contains(childEvents, item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("state").GetString() == "reasoningCompleted");
        var parentEvents = await repository.GetEventsAfterAsync(parent.RunId, 0);
        Assert.Equal(includeReasoning, parentEvents.Any(item => item.Data.GetRawText().Contains("PRIVATE_CHILD_REASONING", StringComparison.Ordinal)));
        Assert.All(parentEvents.Where(item => item.Data.GetRawText().Contains("PRIVATE_CHILD_REASONING", StringComparison.Ordinal)), item =>
        {
            Assert.Equal(RunEventTypes.SubagentEvent, item.Type);
            Assert.Equal(RunEventTypes.ReasoningDelta, item.Data.GetProperty("event").GetProperty("type").GetString());
        });
        Assert.Contains(parentEvents, item => item.Type == RunEventTypes.SubagentEvent
            && item.Data.GetProperty("event").GetProperty("type").GetString() == RunEventTypes.ModelGeneration
            && item.Data.GetProperty("event").GetProperty("data").GetProperty("state").GetString() == "reasoningStarted");
    }

    [Fact]
    public void CompletedResumeKeepsFullReportAndCompletionEvidenceAtParentHandoff()
    {
        var result = JsonSerializer.Serialize(new
        {
            status = "completed", runId = "completed-child", resumedFromRunId = "old-child",
            result = new string('ü', 40_000),
            completionEvidence = new[] { new { path = "proof.lean", content = new string('x', 40_000) } },
        });
        foreach (var tool in new[] { SubagentToolNames.Spawn, SubagentToolNames.Wait, InlineAgentCatalog.RunTool })
            Assert.Equal(result, CodingLoopGuard.BoundToolResult(result, tool));
    }

    [Fact]
    public async Task WithoutTheCopyAChildWorksOnTheMainInstanceAndItsResultComesWithTheStartReceipt()
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(childImmediatelyComplete: true) { SharedPrimary = true };
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var request = Request();
        var parent = (await repository.CreateAsync(request, null)).Snapshot;
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var result = await provider.GetRequiredService<RunProcessor>().ExecuteSubagentToolAsync(SubagentToolNames.Spawn,
            JsonSerializer.SerializeToElement(new { task = "Only one model instance is loaded" }), parent.RunId, "sequential-operation",
            request, new(ModelId, "general", 32768), timeout.Token);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(("completed", "sequential", "edit", "general"), (result.Result.GetProperty("status").GetString(),
            result.Result.GetProperty("mode").GetString(), result.Result.GetProperty("access").GetString(), result.Result.GetProperty("agent").GetString()));
        Assert.Equal("Die eigene Aufgabe ist abgeschlossen.", result.Result.GetProperty("result").GetString());
        Assert.Equal(1, handler.PrepareCalls);
        Assert.Equal(1, handler.ChildTurns);
        Assert.Null(handler.PreparedPrefixMismatch);
        Assert.Equal(ModelId, Assert.Single(handler.Discarded));
        var child = Assert.Single(await repository.GetSubagentRunsAsync(parent.RunId));
        Assert.Equal((ModelId, 0, "sequential"), (child.Request.Subagent!.RuntimeInstanceId, child.Request.Subagent.GpuIndex, child.Request.Subagent.Placement));
        // The app learns the place from an update, because it is not known when the child is created.
        var events = await repository.GetEventsAfterAsync(parent.RunId, 0);
        Assert.False(Assert.Single(events, item => item.Type == RunEventTypes.SubagentStarted).Data.TryGetProperty("mode", out var early)
            && early.ValueKind == JsonValueKind.String);
        Assert.Equal("sequential", Assert.Single(events, item => item.Type == RunEventTypes.SubagentUpdated).Data.GetProperty("mode").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SavedChildrenOfEitherPlacementRecoverAfterNativeRestartWhenTheirMainAgentWaits(bool independent, bool legacyResearch)
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(initiallyUnloaded: true, childImmediatelyComplete: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var parent = (await repository.CreateAsync(Request(), null)).Snapshot;
        var childRequest = Request() with { SessionId = "recovered-child", Subagent = new(parent.RunId,
            "recovered-agent", "Saved task", Request().SessionId, ModelId + (independent ? "@subagent" : ""),
            GpuIndex: independent ? 1 : 0, Specialization: legacyResearch ? "deepResearch" : null) };
        var child = await repository.CreateSubagentAsync(childRequest,
            new([new("system", "Subagent mit eigener Sitzung: SAVED_POLICY"), new("user", "Saved task")], 0, 0, 0, 0, SelectedModelId: ModelId), "saved-child");
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        if (!legacyResearch)
        {
            // The main model is restored for the waiting main agent; the copy comes back with it and takes both children.
            var result = await provider.GetRequiredService<RunProcessor>().ExecuteSubagentToolAsync(SubagentToolNames.Wait,
                JsonSerializer.SerializeToElement(new { runId = child.RunId }), parent.RunId, "wait", Request(),
                new(ModelId, "general", 32768), timeout.Token);
            Assert.Equal(("completed", "parallel"), (result.Result.GetProperty("status").GetString(), result.Result.GetProperty("mode").GetString()));
            Assert.Equal(1, handler.MainLoads);
            Assert.Equal(1, handler.ChildTurns);
            // Only the child that worked on the other instance before needs its snapshot moved.
            Assert.Equal(independent ? 0 : 1, handler.PrepareCalls);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRequiredService<RunProcessor>().ProcessAsync(child.RunId, timeout.Token));
            Assert.Equal(0, handler.MainLoads);
            Assert.Equal(0, handler.ChildTurns);
            Assert.Equal(0, handler.PrepareCalls);
        }
        Assert.Equal(0, handler.ParentTurns);
    }

    [Fact]
    public void ResearchReadOnlyAutonomyEnforcesToolRiskWithoutChangingInheritedSchemas()
    {
        var tools = new AgentToolCatalog().GetAvailableTools(Request());
        var read = Assert.Single(tools, tool => tool.Name == ClientToolNames.CodingRead);
        var write = Assert.Single(tools, tool => tool.Name == ClientToolNames.CodingWrite);
        var relation = new SubagentRunContext("parent", "agent", "task", "session", Specialization: "deepResearch",
            ResearchAutonomy: ResearchAutonomyLevel.ReadOnlyResearch);
        Assert.True(RunProcessor.ResearchSubagentAllowsTool(relation, read));
        Assert.False(RunProcessor.ResearchSubagentAllowsTool(relation, write));
        Assert.True(RunProcessor.ResearchSubagentAllowsTool(relation with
            { ResearchAutonomy = ResearchAutonomyLevel.CodingWorkspaceResearch }, write));
        Assert.True(RunProcessor.ResearchSubagentAllowsTool(null, write));
    }

    [Theory]
    [InlineData("restored")]
    [InlineData("miss")]
    [InlineData("unavailable")]
    public async Task StoppedDelegationResumesItsOwnHistoryOnceAndDeliversToTheNewParent(string cacheStatus)
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler { PrepareCacheStatus = cacheStatus };
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var processor = provider.GetRequiredService<RunProcessor>();
        var request = Request() with { SessionId = "resume-parent-session", WorkspacePath = "C:/resume-workspace" };
        var previousParent = await repository.CreateAsync(request, null);
        const string task = "Read child.txt and report its marker.";
        var childRequest = request with { SessionId = "same-child-session",
            Subagent = new(previousParent.Snapshot.RunId, "same-agent", task, request.SessionId, ModelId + "@subagent") };
        var unknownWrite = new LmToolCall("uncertain-write", ClientToolNames.CodingWrite,
            JsonSerializer.SerializeToElement(new { path = "child.txt", content = "Uncertain mutation" }));
        var oldCheckpoint = new AgentRunCheckpoint([new("system", "OWN_CHILD_FORMER_RULES"), new("user", task),
            new("assistant", "SAVED_CHILD_PROGRESS"), new("assistant", ToolCalls: [unknownWrite])],
            4, 3, 120, 60, ActiveToolCalls: [unknownWrite], PreserveSessionPromptPrefix: true, SelectedModelId: ModelId);
        var previousChild = await repository.CreateSubagentAsync(childRequest, oldCheckpoint, "old-assignment");
        await repository.CancelAsync(previousChild.RunId);
        await repository.CancelAsync(previousParent.Snapshot.RunId);
        var newParent = await repository.CreateAsync(request with { Messages = [new("user", [new("text", "Fortsetzen.")])] }, null);
        var parentMessages = new List<LmChatMessage> { new("system", "CURRENT_PARENT_PREFIX"), new("user", "Fortsetzen.") };
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        await processor.AppendSubagentContinuationStateAsync(newParent.Snapshot.RunId, previousParent.Snapshot.RunId,
            request, parentMessages, timeout.Token);
        Assert.Contains(parentMessages, message => message.Content?.Contains("\"state\":\"cancelled\"", StringComparison.Ordinal) == true);
        await repository.SaveCheckpointAsync(newParent.Snapshot.RunId, new(parentMessages, 0, 0, 0, 0));
        var args = JsonSerializer.SerializeToElement(new { task, resumeRunId = previousChild.RunId });
        var selection = new ModelSelection(ModelId, "coding", 32768);
        var started = await processor.ExecuteSubagentToolAsync(SubagentToolNames.Spawn, args,
            newParent.Snapshot.RunId, "first-call", request, selection, timeout.Token);
        Assert.True(started.Succeeded, started.ErrorMessage);
        var resumedRunId = started.Result.GetProperty("runId").GetString()!;
        Assert.NotEqual(previousChild.RunId, resumedRunId);
        var replay = await processor.ExecuteSubagentToolAsync(SubagentToolNames.Spawn, args,
            newParent.Snapshot.RunId, "second-call", request, selection, timeout.Token);
        Assert.Equal(resumedRunId, replay.Result.GetProperty("runId").GetString());
        var resumedRequest = (await repository.GetRequestAsync(resumedRunId))!;
        Assert.Equal("same-agent", resumedRequest.Subagent!.AgentId);
        Assert.Equal("same-child-session", resumedRequest.SessionId);
        Assert.Equal(newParent.Snapshot.RunId, resumedRequest.Subagent.ParentRunId);
        // It was started before access levels existed, so it keeps its full rights.
        Assert.Equal("edit", started.Result.GetProperty("access").GetString());

        var waiting = processor.ExecuteSubagentToolAsync(SubagentToolNames.Wait,
            JsonSerializer.SerializeToElement(new { runId = resumedRunId }), newParent.Snapshot.RunId,
            "wait-call", request, selection, timeout.Token);
        long cursor = 0;
        var executed = new HashSet<string>(StringComparer.Ordinal);
        while (!waiting.IsCompleted)
        {
            foreach (var item in await repository.GetEventsAfterAsync(newParent.Snapshot.RunId, cursor, timeout.Token))
            {
                cursor = item.Id;
                if (item.Type != RunEventTypes.SubagentEvent) continue;
                var forwarded = item.Data.Deserialize<SubagentForwardedEvent>(MissumAiProtocol.CreateJsonOptions())!;
                if (forwarded.Event.Type != RunEventTypes.ClientToolProposed) continue;
                var proposal = forwarded.Event.Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions())!;
                if (!executed.Add(proposal.ProposalId)) continue;
                Assert.Equal(ClientToolNames.CodingRead, proposal.Name); // No uncertain write is replayed.
                Assert.Equal(resumedRunId, proposal.RunId);
                await repository.SaveClientToolResultAsync(proposal.RunId, new(proposal.ProposalId, "completed",
                    JsonSerializer.SerializeToElement(new { path = "child.txt", content = "CHILD_MARKER_731", sha256 = new string('a', 64) })), timeout.Token);
            }
            await Task.Delay(10, timeout.Token);
        }
        var result = await waiting;
        Assert.True(result.Succeeded);
        Assert.Equal(1, handler.PrepareCalls);
        using var preparation = JsonDocument.Parse(handler.LastPrepareBody!);
        Assert.False(preparation.RootElement.TryGetProperty("parentSessionCacheKey", out _));
        Assert.Equal("same-child-session", preparation.RootElement.GetProperty("childSessionId").GetString());
        var preparedText = preparation.RootElement.GetProperty("prefixRequest").GetProperty("messages").GetRawText();
        // Its own history continues behind the present rules, and the prepared session already opens with them.
        Assert.Contains("Dein Zugriff ist edit:", preparedText);
        Assert.DoesNotContain("OWN_CHILD_FORMER_RULES", preparedText);
        Assert.DoesNotContain("CURRENT_PARENT_PREFIX", preparedText);
        Assert.Contains("Dein Zugriff ist edit:", handler.FirstChildSystemPolicy);
        Assert.DoesNotContain("OWN_CHILD_FORMER_RULES", handler.FirstChildMessages);
        Assert.Null(handler.PreparedPrefixMismatch);
        Assert.Contains("SAVED_CHILD_PROGRESS", handler.FirstChildMessages);
        Assert.Contains("outcomeUnknown", handler.FirstChildMessages);
        Assert.DoesNotContain("CURRENT_PARENT_PREFIX", handler.FirstChildMessages);
        Assert.Contains("CHILD_MARKER_731", result.Result.GetProperty("result").GetString());
        Assert.Single(executed);
        Assert.Equal(RunState.Cancelled, (await repository.GetAsync(previousChild.RunId))!.State);
        Assert.Equal(JsonSerializer.Serialize(oldCheckpoint.Messages),
            JsonSerializer.Serialize((await repository.GetCheckpointAsync(previousChild.RunId))!.Messages));
        var completedReplay = await processor.ExecuteSubagentToolAsync(SubagentToolNames.Spawn, args,
            newParent.Snapshot.RunId, "third-call", request, selection, timeout.Token);
        Assert.Equal("completed", completedReplay.Result.GetProperty("status").GetString());
        Assert.Contains("CHILD_MARKER_731", completedReplay.Result.GetProperty("result").GetString());
        Assert.Equal(1, handler.PrepareCalls);
        Assert.Single(await repository.GetSubagentRunsAsync(newParent.Snapshot.RunId));
    }

    [Theory]
    [InlineData(RunMode.General)]
    [InlineData(RunMode.Coding)]
    public void SubagentsAreAlwaysOfferedAndAChildsToolsFollowItsAccessLevel(RunMode mode)
    {
        var catalog = new AgentToolCatalog();
        var request = FullRequest(mode);
        var main = Names(request);
        Assert.Contains(SubagentToolNames.Spawn, main);
        Assert.Contains(SubagentToolNames.Wait, main);
        Assert.DoesNotContain(InlineAgentCatalog.RunTool, main);
        Assert.DoesNotContain(Names(request with { ClientCapabilities = request.ClientCapabilities!.Where(static item => item != "subagents").ToArray() }),
            name => SubagentToolNames.All.Contains(name));
        Assert.DoesNotContain(Names(request with { ConversationProfile = ConversationProfile.ContextPreparation }), name => SubagentToolNames.All.Contains(name));

        var edit = Names(Child(SubagentAccess.Edit));
        // An editing child has everything the main agent has except starting agents.
        Assert.Equal(main.Where(name => !SubagentToolNames.All.Contains(name)), edit);
        Assert.Equal(edit, Names(Child(null)));
        var run = Names(Child(SubagentAccess.ReadAndRun));
        var read = Names(Child(SubagentAccess.Read));
        Assert.Contains(ClientToolNames.CodingCommand, run);
        foreach (var write in new[] { ClientToolNames.CodingWrite, ClientToolNames.CodingEdit })
        {
            Assert.Contains(write, edit);
            Assert.DoesNotContain(write, run);
            Assert.DoesNotContain(write, read);
        }
        Assert.DoesNotContain(ClientToolNames.CodingCommand, read);
        foreach (var inspect in new[] { ClientToolNames.CodingRead, "web.search", "web.fetch" })
            Assert.Contains(inspect, read);
        Assert.True(read.All(run.Contains) && run.All(edit.Contains));

        RunRequest Child(string? access) => request with { Subagent = new("parent", "agent", "Aufgabe", "session", Access: access) };
        string[] Names(RunRequest value) => catalog.GetAvailableTools(value).Select(static tool => tool.Name).ToArray();
    }

    [Fact]
    public void SpawnValidatesAgentAndAccessAndOffersOnlyAgentsWithClientTools()
    {
        var catalog = new AgentToolCatalog();
        var spawn = catalog.Resolve(SubagentToolNames.Spawn, catalog.GetAvailableTools(FullRequest(RunMode.Coding)));
        foreach (var access in SubagentAccess.All)
            catalog.Validate(spawn, JsonSerializer.SerializeToElement(new { task = "Aufgabe", agent = "general", access }));
        Assert.ThrowsAny<ArgumentException>(() => catalog.Validate(spawn, JsonSerializer.SerializeToElement(new { task = "Aufgabe", access = "admin" })));
        Assert.ThrowsAny<ArgumentException>(() => catalog.Validate(spawn, JsonSerializer.SerializeToElement(new { task = "Aufgabe", agent = "unknown" })));
        var properties = spawn.Schema.GetProperty("properties");
        Assert.Equal("general", Assert.Single(properties.GetProperty("agent").GetProperty("enum").EnumerateArray()).GetString());
        Assert.Equal(SubagentAccess.All, properties.GetProperty("access").GetProperty("enum").EnumerateArray().Select(static item => item.GetString()!));
        Assert.Equal(SubagentAccess.Edit, properties.GetProperty("access").GetProperty("default").GetString());
    }

    [Fact]
    public void PlanModeStartsOnlyReadingSubagents()
    {
        var plan = FullRequest(RunMode.Coding) with { ConversationProfile = ConversationProfile.PlanMode };
        Assert.Contains(new AgentToolCatalog().GetAvailableTools(plan), static tool => tool.Name == SubagentToolNames.Spawn);
        // Every start is possible, and whatever the call names, the subagent only reads.
        foreach (var arguments in new object[] { new { task = "Aufgabe" }, new { task = "Aufgabe", access = "read" },
            new { task = "Aufgabe", access = "read+run" }, new { task = "Aufgabe", access = "edit" } })
            Assert.Equal(SubagentAccess.Read, Granted(plan, arguments));
        var coding = FullRequest(RunMode.Coding);
        // Without access a subagent works like the main agent.
        Assert.Equal(SubagentAccess.Edit, Granted(coding, new { task = "Aufgabe" }));
        foreach (var access in SubagentAccess.All)
            Assert.Equal(access, Granted(coding, new { task = "Aufgabe", access }));

        static string Granted(RunRequest request, object arguments) =>
            AgentToolCatalog.GrantedAccess(request, JsonSerializer.SerializeToElement(arguments));
    }

    [Fact]
    public void FindingsOfAPlanModeSubagentGoIntoThePlan()
    {
        foreach (var science in new[] { false, true })
        {
            var text = SubagentAgentPolicy.Acceptance(SubagentAccess.Read, science, compactProfile: true, planMode: true);
            Assert.Contains("Bewerte seine Befunde kritisch", text, StringComparison.Ordinal);
            Assert.Contains("in deinen Plan", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Setze zutreffende Befunde jetzt um", text, StringComparison.Ordinal);
        }
        Assert.Contains("Setze zutreffende Befunde jetzt um",
            SubagentAgentPolicy.Acceptance(SubagentAccess.Read, science: false, compactProfile: true), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TheResultOfAnEditingSubagentIsTreatedByItsTask(bool science, bool compactProfile)
    {
        var text = SubagentAgentPolicy.Acceptance(SubagentAccess.Edit, science, compactProfile);
        Assert.Contains("War der Auftrag eine Prüfung, Analyse oder Fehlersuche, bewerte die Befunde des Subagenten kritisch", text, StringComparison.Ordinal);
        Assert.Contains("begründe kurz, welche du verwirfst", text, StringComparison.Ordinal);
        Assert.Contains(science ? "Erfolgreiche unveränderte Prüfungen nicht erneut ausführen" : "Hat der Subagent Arbeit ausgeführt, übernimm sie", text, StringComparison.Ordinal);
        var receipt = SubagentAgentPolicy.ResultInstruction(SubagentAccess.Edit);
        Assert.Contains("ohne sie zu wiederholen", receipt, StringComparison.Ordinal);
        Assert.Contains("bewertest du kritisch", receipt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RunMode.General)]
    [InlineData(RunMode.Coding)]
    public void AChildStartsFreshWithATaskOnlySessionAndSharesItsPrefixWithEveryChildOfItsKind(RunMode mode)
    {
        var parent = FullRequest(mode) with
        {
            Messages = [new("user", [new("text", Text: "GEHEIMER_ELTERNVERLAUF")])], SessionId = "parent-session",
            CodingOptions = new(WorkspacePath: "C:\\work"), DeepResearch = true, ReasoningEffort = "high",
        };
        var catalog = new AgentToolCatalog();
        var selection = new ModelSelection(ModelId, mode == RunMode.Coding ? "coding" : "general", 32768);
        var (firstRequest, first) = Create("Prüfe Datei A.", "operation-a", SubagentAccess.Read);
        var (secondRequest, second) = Create("Prüfe Datei B.", "operation-b", SubagentAccess.Read);
        var (_, editing) = Create("Prüfe Datei A.", "operation-a", SubagentAccess.Edit);

        Assert.Equal("Prüfe Datei A.", Assert.Single(Assert.Single(firstRequest.Messages).Content).Text);
        Assert.DoesNotContain("subagents", firstRequest.ClientCapabilities!);
        Assert.False(firstRequest.DeepResearch);
        Assert.Equal("high", firstRequest.ReasoningEffort);
        Assert.Equal(parent.WorkspacePath, firstRequest.WorkspacePath);
        Assert.Equal("parent-session", firstRequest.Subagent!.ParentSessionId);
        Assert.NotEqual(firstRequest.SessionId, secondRequest.SessionId);
        Assert.DoesNotContain("GEHEIMER_ELTERNVERLAUF", JsonSerializer.Serialize(first), StringComparison.Ordinal);

        var firstSystem = first.Messages.TakeWhile(static message => message.Role == "system").ToArray();
        Assert.NotEmpty(firstSystem);
        Assert.Equal(firstSystem, second.Messages.TakeWhile(static message => message.Role == "system"));
        Assert.Equal(first.ToolCatalogSignature, second.ToolCatalogSignature);
        Assert.NotEqual(first.ToolCatalogSignature, editing.ToolCatalogSignature);
        var native = ModelRuntimeClient.PrepareLanguageBoundMessages(first.Messages);
        var shared = native.Zip(ModelRuntimeClient.PrepareLanguageBoundMessages(second.Messages))
            .TakeWhile(static pair => pair.First.Content == pair.Second.Content).Count();
        Assert.Equal("system", native[shared - 1].Role);
        // Date, agent and task are behind the shared part.
        Assert.All(native.Take(shared), message => Assert.DoesNotContain(firstRequest.Subagent.AgentId, message.Content!, StringComparison.Ordinal));
        Assert.Contains(native.Skip(shared), static message => message.Content!.Contains("Prüfe Datei A.", StringComparison.Ordinal));
        Assert.Contains(SubagentAgentPolicy.Worker(SubagentAccess.Read), string.Concat(firstSystem.Select(static message => message.Content)), StringComparison.Ordinal);
        Assert.Equal(first.PromptSignature, second.PromptSignature);
        Assert.NotEqual(first.PromptSignature, editing.PromptSignature);

        (RunRequest, AgentRunCheckpoint) Create(string task, string operation, string access)
        {
            var (agentId, sessionId) = SubagentSession.Identify(operation);
            var request = SubagentSession.CreateRequest(parent, task, access, "parent-run", agentId, sessionId, ModelId, operation);
            return (request, SubagentSession.CreateCheckpoint(request, selection, catalog));
        }
    }

    [Fact]
    public void SubagentRelationsAndEventsFromBeforeAccessLevelsStillLoad()
    {
        var options = MissumAiProtocol.CreateJsonOptions();
        var relation = JsonSerializer.Deserialize<SubagentRunContext>(
            """{"parentRunId":"parent","agentId":"agent","assignedTask":"Aufgabe","gpuIndex":1}""", options)!;
        Assert.Null(relation.Access);
        Assert.Equal(SubagentAccess.Edit, SubagentAccess.Effective(relation.Access));
        Assert.Equal(SubagentAccess.Read, SubagentAccess.Effective("anything-else"));
        var item = JsonSerializer.Deserialize<SubagentRunEvent>(
            """{"parentRunId":"parent","runId":"child","agentId":"agent","task":"Aufgabe","modelId":"model","state":"running"}""", options)!;
        Assert.Null(item.Access);
        Assert.Null(item.Mode);
        Assert.Equal(relation with { Access = "read+run", Placement = "sequential" }, JsonSerializer.Deserialize<SubagentRunContext>(
            JsonSerializer.Serialize(relation with { Access = "read+run", Placement = "sequential" }, options), options));
    }

    [Theory]
    [InlineData("read", "Bewerte seine Befunde kritisch")]
    [InlineData("read+run", "Bewerte seine Befunde kritisch")]
    [InlineData("edit", "Dateiinventur")]
    [InlineData(null, "Dateiinventur")]
    public void TheAcceptanceInstructionFollowsTheAccessOfTheResult(string? access, string expected)
    {
        List<LmChatMessage> messages = [new("system", "Regeln")];
        var result = JsonSerializer.SerializeToElement(new { status = "completed", runId = "child", result = "Befund", access });
        Assert.True(RunProcessor.AppendSubagentResultAcceptanceInstruction(messages, result));
        Assert.Contains(expected, messages[^1].Content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SubagentToolNames.Spawn, """{"status":"started","runId":"child","mode":"parallel"}""", null)]
    [InlineData(SubagentToolNames.Spawn, """{"status":"running","runId":"child","mode":"sequential"}""", null)]
    [InlineData(SubagentToolNames.Wait, """{"status":"running","runId":"child","isRunning":true}""", null)]
    [InlineData(SubagentToolNames.Spawn, """{"status":"completed","runId":"child","mode":"sequential","result":"Bericht"}""", "child")]
    [InlineData(InlineAgentCatalog.RunTool, """{"status":"failed","runId":"child","result":""}""", "child")]
    [InlineData("coding.read", """{"status":"completed","runId":"child","result":"Inhalt"}""", null)]
    public void OnlyAReceiptWithTheFinalResultCountsAsDelivered(string tool, string receipt, string? expected)
    {
        using var json = JsonDocument.Parse(receipt);
        Assert.Equal(expected, RunProcessor.DeliveredSubagentRunId(tool, default, json.RootElement));
    }

    [Theory]
    [InlineData(ClientToolNames.CodingWrite, "read")]
    [InlineData(ClientToolNames.CodingCommand, "read")]
    [InlineData(ClientToolNames.CodingWrite, "read+run")]
    public async Task AChildCannotUseAToolOutsideItsAccessLevel(string toolName, string access)
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(childImmediatelyComplete: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var parent = await repository.CreateAsync(Request(), null);
        var request = Request() with { SessionId = "limited-child", Subagent = new(parent.Snapshot.RunId,
            "limited-agent", "Own task", "parent-session", ModelId + "@subagent", Access: access) };
        var call = new LmToolCall("forbidden-call", toolName, toolName == ClientToolNames.CodingWrite
            ? JsonSerializer.SerializeToElement(new { path = "child.txt", content = "Verboten" })
            : JsonSerializer.SerializeToElement(new { command = "echo" }));
        var child = await repository.CreateSubagentAsync(request, new(
            [new("system", "Child policy"), new("user", "Own task"), new("assistant", ToolCalls: [call])],
            1, 1, 0, 0, ActiveToolCalls: [call], SelectedModelId: ModelId), "limited-operation");
        using var timeout = new CancellationTokenSource(HangGuard.Limit);

        await provider.GetRequiredService<RunProcessor>().ProcessAsync(child.RunId, timeout.Token);

        Assert.Equal(RunState.Completed, (await repository.GetAsync(child.RunId))!.State);
        Assert.DoesNotContain(await repository.GetEventsAfterAsync(child.RunId, 0), item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.Contains("subagent.access_denied", handler.FirstChildMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComputerUseStartedWithSpawnUsesTheSameRunnerAndDeliversItsReportOnce(bool copyLoaded)
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(childImmediatelyComplete: true) { SharedPrimary = !copyLoaded };
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false });
        var request = Request() with { ClientTools = [new("computer.observe", "Observe", ToolRiskClass.ReadOnly, schema, 300, 10000),
            new("computer.act", "Act", ToolRiskClass.LocalMutation, schema, 300, 10000)] };
        var parent = (await repository.CreateAsync(request, null)).Snapshot;
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var arguments = JsonSerializer.SerializeToElement(new { task = "Rechner öffnen", agent = InlineAgents.ComputerUse, access = "edit" });

        var processor = provider.GetRequiredService<RunProcessor>();
        var selection = new ModelSelection(ModelId, "general", 32768);
        var result = await processor.ExecuteSubagentToolAsync(SubagentToolNames.Spawn, arguments, parent.RunId,
            "computer-operation", request, selection, timeout.Token);
        if (copyLoaded)
        {
            // On GPU 1 it works next to the main agent like every other subagent.
            Assert.Equal(("started", InlineAgents.ComputerUse, "parallel"), (result.Result.GetProperty("status").GetString(),
                result.Result.GetProperty("agent").GetString(), result.Result.GetProperty("mode").GetString()));
            Assert.Null(RunProcessor.DeliveredSubagentRunId(SubagentToolNames.Spawn, arguments, result.Result));
            result = await processor.ExecuteSubagentToolAsync(SubagentToolNames.Wait, JsonSerializer.SerializeToElement(new
                { runId = result.Result.GetProperty("runId").GetString() }), parent.RunId, "computer-wait", request, selection,
                timeout.Token);
        }

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(("completed", InlineAgents.ComputerUse, copyLoaded ? "parallel" : "sequential"), (result.Result.GetProperty("status").GetString(),
            result.Result.GetProperty("agent").GetString(), result.Result.GetProperty("mode").GetString()));
        var child = Assert.Single(await repository.GetSubagentRunsAsync(parent.RunId));
        Assert.Equal(InlineAgents.ComputerUse, child.Request.Subagent!.Specialization);
        Assert.Equal(child.Snapshot.RunId, RunProcessor.DeliveredSubagentRunId(SubagentToolNames.Spawn, arguments, result.Result));
        Assert.Equal(1, handler.PrepareCalls);
        Assert.Equal(1, handler.ChildTurns);
        Assert.Null(handler.PreparedPrefixMismatch);
        Assert.Equal(copyLoaded ? ModelId + "@subagent" : ModelId, Assert.Single(handler.Discarded));
        // Its report has its own instruction; the rules for access levels do not apply to it.
        Assert.False(RunProcessor.AppendSubagentResultAcceptanceInstruction([], result.Result));
    }

    [Fact]
    public async Task PlanModeResumesOnlyASubagentThatWasStartedToRead()
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler();
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var request = Request();
        var parent = await repository.CreateAsync(request, null);
        var stored = await repository.CreateSubagentAsync(request with { SessionId = "editing-child",
            Subagent = new(parent.Snapshot.RunId, "editing-agent", "Ändere Datei A.", request.SessionId, Access: SubagentAccess.Edit) },
            new([new("system", "SAVED"), new("user", "Ändere Datei A.")], 1, 0, 10, 10), "editing-operation");
        await repository.CancelAsync(stored.RunId);

        var result = await provider.GetRequiredService<RunProcessor>().ExecuteSubagentToolAsync(SubagentToolNames.Spawn,
            JsonSerializer.SerializeToElement(new { task = "Ändere Datei A.", resumeRunId = stored.RunId }), parent.Snapshot.RunId,
            "plan-resume", request with { ConversationProfile = ConversationProfile.PlanMode }, new(ModelId, "general", 32768),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("subagent.plan_mode_read_only", result.ErrorCode);
        Assert.Equal(0, handler.PrepareCalls);
        Assert.Single(await repository.GetSubagentRunsAsync(parent.Snapshot.RunId));
    }

    private static RunRequest FullRequest(RunMode mode) => new(MissumAiProtocol.Version, mode,
        [new("user", [new("text", Text: "Bearbeite zwei unabhängige Dateien.")])],
        ClientCapabilities: ["coding", "coding.process", "coding.evidence", "workspace", "workspace.open", "documents", "documentIo", "visual-tools", "subagents"],
        AllowedServerTools: ["web.search", "web.fetch", "media.analyze", "math.evaluate"], WorkspacePath: "C:\\work");

    [Fact]
    public async Task ChildCreationAtomicallyPersistsPermissionsModelAndExactCheckpoint()
    {
        using var context = new TestServerContext();
        var repository = new RunRepository(context.Database, new RunEventNotifier());
        var parent = await repository.CreateAsync(Request(), null);
        var request = Request() with { SessionId = "child-session", Subagent = new(parent.Snapshot.RunId, "agent", "Task", "parent-session", ModelId + "@subagent") };
        var checkpoint = new AgentRunCheckpoint([new("system", "Exact evaluated parent prefix"), new("user", "Child task")],
            0, 0, 0, 0, PreserveSessionPromptPrefix: true, SelectedModelId: ModelId);

        var child = await repository.CreateSubagentAsync(request, checkpoint, "parent-tool-operation");
        var duplicate = await repository.CreateSubagentAsync(request, checkpoint, "parent-tool-operation");
        var stored = await repository.GetRequestAsync(child.RunId);

        Assert.Equal(child.RunId, duplicate.RunId);
        Assert.Equal(request.ClientCapabilities, stored!.ClientCapabilities);
        Assert.Equal(request.AllowedServerTools, stored.AllowedServerTools);
        Assert.Equal(request.WorkspacePath, stored.WorkspacePath);
        Assert.Equal(request.Subagent, stored.Subagent);
        Assert.Equal(checkpoint.Messages, (await repository.GetCheckpointAsync(child.RunId))!.Messages);
        Assert.Single(await repository.GetSubagentRunsAsync(parent.Snapshot.RunId));
    }

    [Fact]
    public async Task DurableForwardingReplaysOnceAndKeepsOriginalChildProposalIdentity()
    {
        using var context = new TestServerContext();
        var repository = new RunRepository(context.Database, new RunEventNotifier());
        var parent = await repository.CreateAsync(Request(), null);
        var child = await repository.CreateAsync(Request() with { Subagent = new(parent.Snapshot.RunId, "agent", "Task", "session") }, null);
        var proposal = new ToolProposal("proposal-child", child.Snapshot.RunId, ClientToolNames.CodingWrite,
            JsonSerializer.SerializeToElement(new { path = "child.txt", content = "result" }), ToolRiskClass.LocalMutation,
            "Write child result", DateTimeOffset.MaxValue);
        var raw = await repository.AppendEventAsync(child.Snapshot.RunId, RunEventTypes.ClientToolProposed, proposal);
        var forwarded = new SubagentForwardedEvent("agent", parent.Snapshot.RunId, child.Snapshot.RunId, raw);

        Assert.True(await repository.ForwardSubagentEventAsync(forwarded));
        Assert.False(await repository.ForwardSubagentEventAsync(forwarded));
        Assert.Equal(raw.Id, await repository.GetSubagentForwardCursorAsync(parent.Snapshot.RunId, child.Snapshot.RunId));
        var wrapper = Assert.Single(await repository.GetEventsAfterAsync(parent.Snapshot.RunId, 0));
        var replay = wrapper.Data.Deserialize<SubagentForwardedEvent>(MissumAiProtocol.CreateJsonOptions())!;
        Assert.Equal(raw.Id, replay.Event.Id);
        Assert.Equal(child.Snapshot.RunId, replay.Event.RunId);
        Assert.Equal(child.Snapshot.RunId, replay.Event.Data.GetProperty("runId").GetString());
        Assert.Equal("proposal-child", replay.Event.Data.GetProperty("proposalId").GetString());
        // Later events follow in order, and a second subagent keeps a cursor of its own.
        var sibling = await repository.CreateAsync(Request() with { Subagent = new(parent.Snapshot.RunId, "agent-2", "Task", "session-2") }, null);
        var siblingEvent = await repository.AppendEventAsync(sibling.Snapshot.RunId, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("B", 1));
        var next = await repository.AppendEventAsync(child.Snapshot.RunId, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("A", 1));
        Assert.True(await repository.ForwardSubagentEventAsync(new("agent", parent.Snapshot.RunId, child.Snapshot.RunId, next)));
        Assert.False(await repository.ForwardSubagentEventAsync(forwarded));
        Assert.True(await repository.ForwardSubagentEventAsync(new("agent-2", parent.Snapshot.RunId, sibling.Snapshot.RunId, siblingEvent)));
        Assert.Equal(next.Id, await repository.GetSubagentForwardCursorAsync(parent.Snapshot.RunId, child.Snapshot.RunId));
        Assert.Equal(siblingEvent.Id, await repository.GetSubagentForwardCursorAsync(parent.Snapshot.RunId, sibling.Snapshot.RunId));
    }

    [Fact]
    public async Task GatewayRecoveryResumesBothSidesOfInterruptedGeneralDelegation()
    {
        using var context = new TestServerContext();
        var repository = new RunRepository(context.Database, new RunEventNotifier());
        var parent = await repository.CreateAsync(Request(), null);
        var child = await repository.CreateAsync(Request() with { Subagent = new(parent.Snapshot.RunId, "agent", "Task", "session") }, null);
        await repository.UpdateStateAsync(parent.Snapshot.RunId, RunState.Running);
        await repository.UpdateStateAsync(child.Snapshot.RunId, RunState.Running);

        var recovered = await repository.RecoverAsync();

        Assert.Contains(parent.Snapshot.RunId, recovered);
        Assert.Contains(child.Snapshot.RunId, recovered);
        Assert.Equal(RunState.Queued, (await repository.GetAsync(parent.Snapshot.RunId))!.State);
        Assert.Equal(RunState.Queued, (await repository.GetAsync(child.Snapshot.RunId))!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResultConsumptionRequiresCommittedParentReceiptAndSurvivesRepositoryRecovery(bool automaticallyCollected)
    {
        using var context = new TestServerContext();
        var notifier = new RunEventNotifier();
        var repository = new RunRepository(context.Database, notifier);
        var parent = await repository.CreateAsync(Request(), null);
        var childRequest = Request() with { Subagent = new(parent.Snapshot.RunId, "result-agent", "Task", "session") };
        var child = await repository.CreateAsync(childRequest, null);
        await repository.UpdateStateAsync(child.Snapshot.RunId, RunState.Completed);
        var startedReceipt = JsonSerializer.Serialize(new { status = "started", runId = child.Snapshot.RunId });
        await repository.SaveCheckpointAsync(parent.Snapshot.RunId,
            new([new("system", "Parent policy"), new("tool", startedReceipt, ToolCallId: "spawn")], 1, 1, 1, 1));

        // Child completion and fetching its result are insufficient. A crash at
        // this point must still collect its work after recovery.
        Assert.False(await repository.TryConsumeSubagentResultAsync(parent.Snapshot.RunId, child.Snapshot.RunId));
        Assert.False(await repository.HasConsumedSubagentResultAsync(parent.Snapshot.RunId, child.Snapshot.RunId));
        var result = JsonSerializer.SerializeToElement(new { status = "completed", runId = child.Snapshot.RunId, result = "Actual completed child work" });
        var message = automaticallyCollected
            ? new LmChatMessage("user", SubagentToolNames.ResultContextMarker + "Ergebnisse:\n" + JsonSerializer.Serialize(new[] { result }))
            : new LmChatMessage("tool", result.GetRawText(), ToolCallId: "wait");
        List<LmChatMessage> acceptedMessages = [new("system", "Parent policy"), new("tool", startedReceipt, ToolCallId: "spawn"), message];
        var originalPrefix = acceptedMessages.ToArray();
        Assert.True(RunProcessor.AppendSubagentResultAcceptanceInstruction(acceptedMessages, result));
        Assert.Equal(originalPrefix, acceptedMessages.Take(originalPrefix.Length));
        Assert.Equal("Parent policy", acceptedMessages[0].Content);
        Assert.Contains("Dateiinventur", acceptedMessages[^1].Content);
        Assert.Contains("bewerte die Befunde des Subagenten kritisch", acceptedMessages[^1].Content);
        Assert.DoesNotContain("research.deliverables.verify", acceptedMessages[^1].Content);
        await repository.SaveCheckpointAsync(parent.Snapshot.RunId,
            new(acceptedMessages, 2, 2, 2, 2));

        Assert.True(await repository.TryConsumeSubagentResultAsync(parent.Snapshot.RunId, child.Snapshot.RunId));
        Assert.True(await repository.TryConsumeSubagentResultAsync(parent.Snapshot.RunId, child.Snapshot.RunId));
        var recovered = new RunRepository(context.Database, notifier);
        Assert.True(await recovered.HasConsumedSubagentResultAsync(parent.Snapshot.RunId, child.Snapshot.RunId));
        var restored = (await recovered.GetCheckpointAsync(parent.Snapshot.RunId))!.Messages.ToList();
        Assert.Equal(message, restored[^2]);
        Assert.EndsWith(SubagentAgentPolicy.CompletedWork, restored[^1].Content);
        Assert.False(RunProcessor.AppendSubagentResultAcceptanceInstruction(restored, result));
        Assert.False(RunProcessor.AppendSubagentResultAcceptanceInstruction(restored,
            JsonSerializer.SerializeToElement(new { status = "failed", runId = "failed-child", errorCode = "subagent.failed" })));
        Assert.Equal(acceptedMessages.Count, restored.Count);
        await recovered.SaveCheckpointAsync(parent.Snapshot.RunId, new(restored, 2, 2, 2, 2));
        Assert.Single(await recovered.GetEventsAfterAsync(parent.Snapshot.RunId, 0), item => item.Type == SubagentToolNames.ResultConsumedEvent);
    }

    [Fact]
    public async Task ParentWaitReceivesChildClientToolResultWhileMainQueueIsOccupied()
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(emitInitialSpawn: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var processor = provider.GetRequiredService<RunProcessor>();
        var parent = await repository.CreateAsync(Request(), null);
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var processing = processor.ProcessAsync(parent.Snapshot.RunId, timeout.Token);
        long cursor = 0;
        var executed = new HashSet<string>(StringComparer.Ordinal);
        while (!processing.IsCompleted)
        {
            foreach (var item in await repository.GetEventsAfterAsync(parent.Snapshot.RunId, cursor, timeout.Token))
            {
                cursor = item.Id;
                if (item.Type != RunEventTypes.SubagentEvent) continue;
                var forwarded = item.Data.Deserialize<SubagentForwardedEvent>(MissumAiProtocol.CreateJsonOptions())!;
                if (forwarded.Event.Type != RunEventTypes.ClientToolProposed) continue;
                var proposal = forwarded.Event.Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions())!;
                if (!executed.Add(proposal.ProposalId)) continue;
                Assert.NotEqual(parent.Snapshot.RunId, proposal.RunId);
                Assert.Equal(ClientToolNames.CodingRead, proposal.Name);
                await repository.SaveClientToolResultAsync(proposal.RunId, new(proposal.ProposalId, "completed",
                    JsonSerializer.SerializeToElement(new { path = "child.txt", content = "CHILD_MARKER_731", sha256 = new string('a', 64) })), timeout.Token);
            }
            await Task.Delay(10, timeout.Token);
        }
        await processing;
        Assert.Single(executed);
        Assert.True(handler.ParentWorkedWhileChildActive);
        Assert.True(handler.ParentUsedChildResult);
        Assert.NotEmpty(handler.ParentSchemas);
        Assert.NotEmpty(handler.ChildSchemas);
        Assert.All(handler.ParentSchemas, schema => Assert.Equal(handler.ParentSchemas[0], schema));
        Assert.All(handler.ChildSchemas, schema => Assert.Equal(handler.ChildSchemas[0], schema));
        // Without access the child works like the main agent, apart from the tools that start agents.
        foreach (var offered in new[] { ClientToolNames.CodingRead, ClientToolNames.CodingWrite, ClientToolNames.CodingEdit })
            Assert.Contains("\"" + ModelRuntimeClient.ToTransportToolName(offered) + "\"", handler.ChildSchemas[0]);
        foreach (var hidden in new[] { SubagentToolNames.Spawn, SubagentToolNames.Wait })
            Assert.DoesNotContain("\"" + ModelRuntimeClient.ToTransportToolName(hidden) + "\"", handler.ChildSchemas[0]);
        Assert.Null(handler.PreparedPrefixMismatch);
        Assert.Contains("Dein Zugriff ist edit:", handler.FirstChildSystemPolicy);
        Assert.DoesNotContain("Delegate a separate file task.", handler.FirstChildMessages);
        Assert.DoesNotContain(ModelRuntimeClient.ToTransportToolName(AgentToolCatalog.SelectorToolName), handler.ParentToolNames);
        Assert.Equal(RunState.Completed, (await repository.GetAsync(parent.Snapshot.RunId))!.State);
        var childRun = Assert.Single(await repository.GetSubagentRunsAsync(parent.Snapshot.RunId));
        Assert.Equal(RunState.Completed, childRun.Snapshot.State);
        Assert.Equal(ModelId, childRun.Request.PreferredGeneralModelId);
        Assert.Equal(ModelId + "@subagent", childRun.Request.Subagent!.RuntimeInstanceId);
        Assert.Equal(Request().ClientCapabilities!.Where(static item => item != "subagents"), childRun.Request.ClientCapabilities);
        Assert.Contains(await repository.GetEventsAfterAsync(parent.Snapshot.RunId, 0), item => item.Type == RunEventTypes.SubagentCompleted
            && item.Data.GetProperty("access").GetString() == "edit" && item.Data.GetProperty("mode").GetString() == "parallel");
    }

    private static RunRequest Request() => new(MissumAiProtocol.Version, RunMode.General,
        [new("user", [new("text", Text: "Delegate a separate file task.")])], ClientCapabilities: ["workspace", "coding", "subagents"],
        AllowedServerTools: [], PreferredGeneralModelId: ModelId, SessionId: "parent-session", WorkspacePath: "C:\\subagent-fixture");

    [Theory]
    [InlineData("transport")]
    [InlineData("native")]
    public async Task AFailedPreparationOnlyCostsTheCacheAndTheChildStillDeliversItsResult(string failure)
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(emitInitialSpawn: true, childImmediatelyComplete: true) { PrepareFailure = failure };
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var parent = await repository.CreateAsync(Request(), null);
        using var timeout = new CancellationTokenSource(HangGuard.Limit);

        await provider.GetRequiredService<RunProcessor>().ProcessAsync(parent.Snapshot.RunId, timeout.Token);

        Assert.Equal(RunState.Completed, (await repository.GetAsync(parent.Snapshot.RunId))!.State);
        var child = Assert.Single(await repository.GetSubagentRunsAsync(parent.Snapshot.RunId));
        Assert.Equal(RunState.Completed, child.Snapshot.State);
        Assert.Equal(1, handler.PrepareCalls);
        Assert.Equal(1, handler.ChildTurns);
        Assert.Equal("failed", Assert.Single(await repository.GetEventsAfterAsync(child.Snapshot.RunId, 0),
            item => item.Type == "subagent.sessionPrepared").Data.GetProperty("cacheStatus").GetString());
        var events = await repository.GetEventsAfterAsync(parent.Snapshot.RunId, 0);
        Assert.Single(events, item => item.Type == RunEventTypes.SubagentStarted);
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScienceDelegationUsesTheChildsOwnToolsAndDoesNotMutateTheParentsCheckpoint(bool storedTools)
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(childImmediatelyComplete: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var request = Request() with
        {
            ClientCapabilities = ["workspace", "coding", "subagents", "math.lean", "research.deliverables"],
            ResearchOptions = new(ProjectId: "research-shared-parent-project", ProtocolVersion: 2),
        };
        var parent = await repository.CreateAsync(request, null);
        var tools = RunProcessor.CreateModelToolDefinitions(new AgentToolCatalog().GetAvailableTools(request), null, true);
        // A persisted catalog can predate current description/schema versions.
        if (storedTools) tools[0] = tools[0] with { Description = "EXACT_PREVIOUS_PARENT_SCHEMA" };
        var messages = new List<LmChatMessage> { new("system", "EXACT_PARENT_PREFIX"), new("user", "Task") };
        var checkpoint = new AgentRunCheckpoint(messages, 2, 1, 138_000, 100,
            ContextTools: storedTools ? tools : null, UseStableSubagentToolCatalog: true);
        await repository.SaveCheckpointAsync(parent.Snapshot.RunId, checkpoint);
        using var timeout = new CancellationTokenSource(HangGuard.Limit);

        var result = await provider.GetRequiredService<RunProcessor>().ExecuteSubagentToolAsync(SubagentToolNames.Spawn,
            JsonSerializer.SerializeToElement(new { task = "Prüfe ausschließlich den Lean-Beweis." }), parent.Snapshot.RunId,
            "legacy-science-fork", request, new(ModelId, "coding", 32768), timeout.Token);

        Assert.True(result.Succeeded, result.ErrorMessage);
        var childRunId = result.Result.GetProperty("runId").GetString()!;
        _ = await provider.GetRequiredService<RunProcessor>().ExecuteSubagentToolAsync(SubagentToolNames.Wait,
            JsonSerializer.SerializeToElement(new { runId = childRunId }), parent.Snapshot.RunId, "science-wait", request,
            new(ModelId, "coding", 32768), timeout.Token);
        using var preparation = JsonDocument.Parse(handler.LastPrepareBody!);
        var actual = preparation.RootElement.GetProperty("prefixRequest").GetProperty("tools");
        Assert.DoesNotContain("EXACT_PREVIOUS_PARENT_SCHEMA", actual.GetRawText());
        Assert.DoesNotContain("EXACT_PARENT_PREFIX", handler.LastPrepareBody);
        Assert.Contains(ModelRuntimeClient.ToTransportToolName(ClientToolNames.CodingRead), actual.GetRawText());
        Assert.DoesNotContain("\"" + ModelRuntimeClient.ToTransportToolName(SubagentToolNames.Spawn) + "\"", actual.GetRawText());
        Assert.DoesNotContain("research-shared-parent-project", actual.GetRawText());
        Assert.Equal(JsonSerializer.Serialize(checkpoint with { PlanFormatVersion = CodingPlanFormat.CurrentVersion }),
            JsonSerializer.Serialize(await repository.GetCheckpointAsync(parent.Snapshot.RunId)));
        Assert.Single(await repository.GetSubagentRunsAsync(parent.Snapshot.RunId));
    }

    [Fact]
    public async Task AResumeWithAFailedPreparationContinuesColdAndPreservesTheStoppedChildHistory()
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(childImmediatelyComplete: true) { PrepareFailure = "native" };
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var processor = provider.GetRequiredService<RunProcessor>();
        var request = Request();
        var oldParent = await repository.CreateAsync(request, null);
        const string task = "Continue own proof.";
        var oldRequest = request with { SessionId = "old-child", Subagent = new(oldParent.Snapshot.RunId, "proof-agent", task, request.SessionId) };
        // Stopped by this version: its evaluated prompt still holds.
        var signature = SubagentSession.CreateCheckpoint(SubagentSession.CreateRequest(request, task, SubagentAccess.Edit, oldParent.Snapshot.RunId,
            "proof-agent", "old-child", ModelId, "old-operation"), new(ModelId, "coding", 32768), new AgentToolCatalog()).PromptSignature;
        var oldCheckpoint = new AgentRunCheckpoint([new("system", "SAVED_CHILD"), new("user", task)], 3, 2, 100, 50, PromptSignature: signature);
        var oldChild = await repository.CreateSubagentAsync(oldRequest, oldCheckpoint, "old-operation");
        await repository.CancelAsync(oldChild.RunId);
        await repository.CancelAsync(oldParent.Snapshot.RunId);
        var parent = await repository.CreateAsync(request, null);
        var messages = new List<LmChatMessage> { new("system", "CURRENT_PARENT") };
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        await processor.AppendSubagentContinuationStateAsync(parent.Snapshot.RunId, oldParent.Snapshot.RunId, request, messages, timeout.Token);
        await repository.SaveCheckpointAsync(parent.Snapshot.RunId, new(messages, 0, 0, 0, 0));

        var result = await processor.ExecuteSubagentToolAsync(SubagentToolNames.Spawn,
            JsonSerializer.SerializeToElement(new { task, resumeRunId = oldChild.RunId }), parent.Snapshot.RunId,
            "resume-fails", request, new(ModelId, "coding", 32768), timeout.Token);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(oldChild.RunId, result.Result.GetProperty("resumedFromRunId").GetString());
        var final = await processor.ExecuteSubagentToolAsync(SubagentToolNames.Wait, JsonSerializer.SerializeToElement(new
            { runId = result.Result.GetProperty("runId").GetString() }), parent.Snapshot.RunId, "resume-wait", request,
            new(ModelId, "coding", 32768), timeout.Token);
        Assert.Equal("completed", final.Result.GetProperty("status").GetString());
        Assert.Equal(RunState.Cancelled, (await repository.GetAsync(oldChild.RunId))!.State);
        Assert.Equal(JsonSerializer.Serialize(oldCheckpoint with { PlanFormatVersion = CodingPlanFormat.CurrentVersion }),
            JsonSerializer.Serialize(await repository.GetCheckpointAsync(oldChild.RunId)));
        Assert.Single(await repository.GetSubagentRunsAsync(parent.Snapshot.RunId));
        Assert.Equal(1, handler.ChildTurns);
        Assert.Contains("SAVED_CHILD", handler.FirstChildMessages);
    }

    [Fact]
    public async Task MissingVramForTheCopyRunsTheChildOneAfterTheOtherAndKeepsTheToolsOffered()
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(denySubagent: true, childImmediatelyComplete: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var processor = provider.GetRequiredService<RunProcessor>();
        var parent = await repository.CreateAsync(Request(), null);
        var spawn = new LmToolCall("spawn-denied", SubagentToolNames.Spawn, JsonSerializer.SerializeToElement(new { task = "Work on GPU1" }));
        await repository.SaveCheckpointAsync(parent.Snapshot.RunId, new AgentRunCheckpoint(
            [new("system", "Test policy"), new("user", "Task"), new("assistant", ToolCalls: [spawn])],
            1, 1, 10, 10, ActiveToolCalls: [spawn], SelectedModelId: ModelId,
            UseStableSubagentToolCatalog: true));
        using var timeout = new CancellationTokenSource(HangGuard.Limit);

        await processor.ProcessAsync(parent.Snapshot.RunId, timeout.Token);

        var child = Assert.Single(await repository.GetSubagentRunsAsync(parent.Snapshot.RunId));
        Assert.Equal((RunState.Completed, "sequential"), (child.Snapshot.State, child.Request.Subagent!.Placement));
        Assert.Equal(1, handler.ChildTurns);
        // The result came with the start; it is neither collected again nor injected a second time.
        Assert.Equal(1, handler.ParentTurns);
        Assert.True(await repository.HasConsumedSubagentResultAsync(parent.Snapshot.RunId, child.Snapshot.RunId));
        Assert.Contains(ModelRuntimeClient.ToTransportToolName(SubagentToolNames.Spawn), handler.ParentToolNames);
        Assert.Equal(RunState.Completed, (await repository.GetAsync(parent.Snapshot.RunId))!.State);
    }

    [Fact]
    public async Task InitiallyUnloadedMainModelOffersSubagentToolsAndPolicyWithoutAnyAdmissionQuery()
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(initiallyUnloaded: true, pauseParent: true);
        using var http = new HttpClient(handler, disposeHandler: false);
        using var workerHttp = new HttpClient(handler, disposeHandler: false);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        services.AddSingleton(new WorkerApiClient(workerHttp, context.WrappedOptions));
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var parent = await repository.CreateAsync(Request(), null);
        using var timeout = new CancellationTokenSource(HangGuard.Limit);

        var processing = provider.GetRequiredService<RunProcessor>().ProcessAsync(parent.Snapshot.RunId, timeout.Token);
        await handler.ParentStarted.Task.WaitAsync(timeout.Token);
        // Completion atomically deletes the transient checkpoint. Inspect the
        // durable schema decision while the first model turn is still active.
        Assert.True((await repository.GetCheckpointAsync(parent.Snapshot.RunId))!.UseStableSubagentToolCatalog);
        handler.ContinueParent.TrySetResult();
        await processing;

        Assert.Equal(0, handler.StatusCalls);
        Assert.Equal(1, handler.MainLoads);
        Assert.Contains(ModelRuntimeClient.ToTransportToolName(SubagentToolNames.Spawn), handler.ParentToolNames);
        Assert.Contains(ModelRuntimeClient.ToTransportToolName(SubagentToolNames.Wait), handler.ParentToolNames);
        Assert.DoesNotContain(ModelRuntimeClient.ToTransportToolName(AgentToolCatalog.SelectorToolName), handler.ParentToolNames);
        Assert.Contains("jederzeit mit subagent.spawn", handler.FirstParentSystemPolicy);
        Assert.Null(await repository.GetCheckpointAsync(parent.Snapshot.RunId));
        Assert.Equal(RunState.Completed, (await repository.GetAsync(parent.Snapshot.RunId))!.State);
    }

    [Fact]
    public async Task PersistedParentCancellationCancelsGpu1AndCannotBeOverwrittenByLateCompletion()
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(holdChild: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var processor = provider.GetRequiredService<RunProcessor>();
        var parent = await repository.CreateAsync(Request(), null);
        var childRequest = Request() with { SessionId = "cancel-child-session", Subagent = new(parent.Snapshot.RunId,
            "cancel-agent", "Long child task", "parent-session", ModelId + "@subagent") };
        var child = await repository.CreateSubagentAsync(childRequest,
            new([new("system", "Test"), new("user", "Long child task")], 0, 0, 0, 0, SelectedModelId: ModelId), "cancel-child-operation");
        var wait = new LmToolCall("wait-child", SubagentToolNames.Wait, JsonSerializer.SerializeToElement(new { runId = child.RunId }));
        await repository.SaveCheckpointAsync(parent.Snapshot.RunId, new AgentRunCheckpoint(
            [new("system", "Test"), new("user", "Wait"), new("assistant", ToolCalls: [wait])],
            1, 1, 10, 10, ActiveToolCalls: [wait], SelectedModelId: ModelId,
            UseStableSubagentToolCatalog: true));
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var processing = processor.ProcessAsync(parent.Snapshot.RunId, timeout.Token);
        await handler.ChildStarted.Task.WaitAsync(timeout.Token);

        Assert.True(await repository.CancelAsync(parent.Snapshot.RunId, timeout.Token));
        Assert.True(processor.Cancel(parent.Snapshot.RunId));
        await processing;

        Assert.Equal(RunState.Cancelled, (await repository.GetAsync(parent.Snapshot.RunId))!.State);
        Assert.Equal(RunState.Cancelled, (await repository.GetAsync(child.RunId))!.State);
        Assert.Equal(0, handler.ParentTurns);
        Assert.False(await repository.FinalizeConversationAsync(parent.Snapshot.RunId, new("Late answer", ModelId, 0, 0)));
        Assert.DoesNotContain(await repository.GetEventsAfterAsync(child.RunId, 0), item => item.Type == RunEventTypes.RunCompleted);
    }

    [Theory]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Cancelled)]
    public async Task TerminalParentStopsActiveGpu1InferenceAndDrainsItsCancellationBeforeReturning(RunState parentState)
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(holdChild: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var processor = provider.GetRequiredService<RunProcessor>();
        var parent = await repository.CreateAsync(Request(), null);
        var childRequest = Request() with { SessionId = "terminal-child-session", Subagent = new(parent.Snapshot.RunId,
            "terminal-agent", "Long child task", "parent-session", ModelId + "@subagent") };
        var child = await repository.CreateSubagentAsync(childRequest,
            new([new("system", "Test"), new("user", "Long child task")], 0, 0, 0, 0, SelectedModelId: ModelId), "terminal-child-operation");
        var wait = new LmToolCall("terminal-wait", SubagentToolNames.Wait, JsonSerializer.SerializeToElement(new { runId = child.RunId }));
        await repository.SaveCheckpointAsync(parent.Snapshot.RunId, new(
            [new("system", "Test"), new("user", "Wait"), new("assistant", ToolCalls: [wait])],
            1, 1, 10, 10, ActiveToolCalls: [wait], SelectedModelId: ModelId,
            UseStableSubagentToolCatalog: true));
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var processing = processor.ProcessAsync(parent.Snapshot.RunId, timeout.Token);
        await handler.ChildStarted.Task.WaitAsync(timeout.Token);
        await repository.UpdateStateAsync(parent.Snapshot.RunId, parentState, errorCode: "fixture.terminal_parent");

        await processor.CancelSubagentsForTerminalParentAsync(parent.Snapshot.RunId).WaitAsync(timeout.Token);
        await processing.WaitAsync(timeout.Token);

        Assert.True(handler.ChildInferenceCancelled);
        Assert.Equal(parentState, (await repository.GetAsync(parent.Snapshot.RunId))!.State);
        Assert.Equal(RunState.Cancelled, (await repository.GetAsync(child.RunId))!.State);
        Assert.Equal(0, handler.ParentTurns);
        Assert.False(await repository.FinalizeConversationAsync(child.RunId, new("Late child answer", ModelId, 0, 0)));
        Assert.DoesNotContain(await repository.GetEventsAfterAsync(child.RunId, 0), item => item.Type == RunEventTypes.RunCompleted);
        Assert.Contains(await repository.GetEventsAfterAsync(parent.Snapshot.RunId, 0), item => item.Type == RunEventTypes.SubagentCompleted
            && item.Data.GetProperty("runId").GetString() == child.RunId);
    }

    [Theory]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Cancelled)]
    public async Task TerminalParentCancelsPersistedBranchesIdempotentlyAndPreservesCompletedAndForeignChildren(RunState parentState)
    {
        using var context = new TestServerContext();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var processor = provider.GetRequiredService<RunProcessor>();
        var parent = (await repository.CreateAsync(Request(), null)).Snapshot;
        var foreignParent = (await repository.CreateAsync(Request() with { SessionId = "foreign-parent" }, null)).Snapshot;
        var childRequest = Request() with { SessionId = "persisted-child", Subagent = new(parent.RunId,
            "persisted-agent", "Assigned task", "parent-session", ModelId + "@subagent") };
        var queued = await repository.CreateSubagentAsync(childRequest, new([], 0, 0, 0, 0), "persisted-queued");
        var completed = await repository.CreateSubagentAsync(childRequest with { SessionId = "completed-child" },
            new([], 0, 0, 0, 0), "persisted-completed");
        await repository.AppendEventAsync(completed.RunId, RunEventTypes.TextDelta, new TextDeltaEvent("Useful completed child result"));
        await repository.UpdateStateAsync(completed.RunId, RunState.Completed);
        var foreign = await repository.CreateSubagentAsync(childRequest with { SessionId = "foreign-child",
            Subagent = childRequest.Subagent! with { ParentRunId = foreignParent.RunId } }, new([], 0, 0, 0, 0), "persisted-foreign");
        await repository.UpdateStateAsync(parent.RunId, parentState);

        await processor.CancelSubagentsForTerminalParentAsync(parent.RunId);
        await processor.CancelSubagentsForTerminalParentAsync(parent.RunId);
        // The central terminal hook is also invoked for a child's own failure.
        // It must return immediately rather than touching its parent/siblings.
        await processor.CancelSubagentsForTerminalParentAsync(queued.RunId);

        Assert.Equal(parentState, (await repository.GetAsync(parent.RunId))!.State);
        Assert.Equal(RunState.Cancelled, (await repository.GetAsync(queued.RunId))!.State);
        Assert.Equal(RunState.Completed, (await repository.GetAsync(completed.RunId))!.State);
        Assert.Equal(RunState.Queued, (await repository.GetAsync(foreign.RunId))!.State);
        Assert.Single(await repository.GetEventsAfterAsync(queued.RunId, 0), item => item.Type == RunEventTypes.RunCancelled);
        Assert.Single(await repository.GetEventsAfterAsync(parent.RunId, 0), item => item.Type == RunEventTypes.SubagentCompleted
            && item.Data.GetProperty("runId").GetString() == queued.RunId);
        Assert.Equal("Useful completed child result", CodingTextReconciler.Project(await repository.GetVisibleTextEventsAsync(completed.RunId)));
    }

    [Theory]
    [InlineData(SubagentToolNames.Spawn)]
    [InlineData(SubagentToolNames.Wait)]
    public async Task AChildNeitherSeesNorExecutesRecursiveDelegation(string toolName)
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(childImmediatelyComplete: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var parent = await repository.CreateAsync(Request(), null);
        var request = Request() with { SessionId = "recursive-child", ContextProfileVersion = ToolContextProfiles.Current,
            Subagent = new(parent.Snapshot.RunId, "recursive-agent", "Own task", "parent-session", ModelId + "@subagent") };
        var arguments = toolName == SubagentToolNames.Spawn
            ? JsonSerializer.SerializeToElement(new { task = "Forbidden nested task" })
            : JsonSerializer.SerializeToElement(new { runId = parent.Snapshot.RunId });
        var call = new LmToolCall("recursive-call", toolName, arguments);
        var child = await repository.CreateSubagentAsync(request, new(
            [new("system", "FORMER_CHILD_RULES"), new("user", "Own task"), new("assistant", ToolCalls: [call])],
            1, 1, 0, 0, ActiveToolCalls: [call], SelectedModelId: ModelId, UseStableSubagentToolCatalog: true), "recursive-operation");
        using var timeout = new CancellationTokenSource(HangGuard.Limit);

        await provider.GetRequiredService<RunProcessor>().ProcessAsync(child.RunId, timeout.Token);

        var events = await repository.GetEventsAfterAsync(child.RunId, 0);
        Assert.DoesNotContain(events, item => item.Type is RunEventTypes.ServerToolStarted or RunEventTypes.SubagentStarted);
        Assert.Contains("subagent.access_denied", handler.FirstChildMessages);
        Assert.Empty(await repository.GetSubagentRunsAsync(child.RunId));
        Assert.Equal(0, handler.PrepareCalls);
        Assert.Contains("Subagent mit eigener Sitzung:", handler.FirstChildSystemPolicy);
        Assert.DoesNotContain("FORMER_CHILD_RULES", handler.FirstChildMessages);
        var expectedSchemas = JsonSerializer.Serialize(new AgentToolCatalog().GetAvailableTools(request)
            .Select(static tool => ModelRuntimeClient.ToTransportToolName(tool.Name)).ToArray());
        using var actualSchemas = JsonDocument.Parse(Assert.Single(handler.ChildSchemas));
        Assert.Equal(expectedSchemas, JsonSerializer.Serialize(actualSchemas.RootElement.EnumerateArray()
            .Select(static tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray()));
    }

    [Fact]
    public async Task PersistedStableSchemasStayTheSameWithoutTheCopy()
    {
        using var context = new TestServerContext();
        using var handler = new DualAgentHandler(denySubagent: true, pauseParent: true, childImmediatelyComplete: true);
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var parent = await repository.CreateAsync(Request(), null);
        var spawn = new LmToolCall("stable-spawn-denied", SubagentToolNames.Spawn,
            JsonSerializer.SerializeToElement(new { task = "Cannot fit GPU1" }));
        await repository.SaveCheckpointAsync(parent.Snapshot.RunId, new(
            [new("system", "Stable parent"), new("user", "Task"), new("assistant", ToolCalls: [spawn])],
            1, 1, 0, 0, ActiveToolCalls: [spawn], SelectedModelId: ModelId, UseStableSubagentToolCatalog: true));
        using var timeout = new CancellationTokenSource(HangGuard.Limit);

        var processing = provider.GetRequiredService<RunProcessor>().ProcessAsync(parent.Snapshot.RunId, timeout.Token);
        await handler.ParentStarted.Task.WaitAsync(timeout.Token);
        Assert.True((await repository.GetCheckpointAsync(parent.Snapshot.RunId))!.UseStableSubagentToolCatalog);
        handler.ContinueParent.TrySetResult();
        await processing;

        Assert.Contains(ModelRuntimeClient.ToTransportToolName(SubagentToolNames.Spawn), handler.ParentToolNames);
        Assert.Contains(ModelRuntimeClient.ToTransportToolName(SubagentToolNames.Wait), handler.ParentToolNames);
        Assert.Equal(RunState.Completed, Assert.Single(await repository.GetSubagentRunsAsync(parent.Snapshot.RunId)).Snapshot.State);
        Assert.Contains(await repository.GetEventsAfterAsync(parent.Snapshot.RunId, 0), item => item.Type == RunEventTypes.ServerToolCompleted
            && item.Data.GetProperty("success").GetBoolean() && item.Data.GetProperty("result").GetProperty("mode").GetString() == "sequential");
        Assert.Null(await repository.GetCheckpointAsync(parent.Snapshot.RunId));
    }

    private sealed class DualAgentHandler(bool denySubagent = false, bool holdChild = false, bool initiallyUnloaded = false,
        bool childImmediatelyComplete = false, bool emitInitialSpawn = false, bool pauseParent = false) : HttpMessageHandler
    {
        private static readonly string[] ParentTags = ["missum-context-train:32768"];
        private static readonly string[] ChildTags = ["missum-context-train:32768", "missum-agent-instance:subagent", "missum-base-model:" + ModelId];
        private readonly TaskCompletionSource _childStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _parentTurns;
        private int _childTurns;
        private bool _primaryLoaded = !initiallyUnloaded;
        private bool _secondaryLoaded = !initiallyUnloaded;
        public bool ParentWorkedWhileChildActive { get; private set; }
        public bool ParentUsedChildResult { get; private set; }
        public TaskCompletionSource ChildStarted => _childStarted;
        public TaskCompletionSource ParentStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueParent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PrepareCalls { get; private set; }
        public string? LastPrepareBody { get; private set; }
        public string PrepareCacheStatus { get; init; } = "seeded";
        public string? PrepareFailure { get; init; }
        public List<string> Discarded { get; } = [];
        public int ChildTurns => Volatile.Read(ref _childTurns);
        public int ParentTurns => Volatile.Read(ref _parentTurns);
        public string[] ParentToolNames { get; private set; } = [];
        public List<string> ParentSchemas { get; } = [];
        public List<string> ChildSchemas { get; } = [];
        public string? FirstParentSystemPolicy { get; private set; }
        public string? FirstChildSystemPolicy { get; private set; }
        public string? FirstChildMessages { get; private set; }
        public string? PreparedPrefixMismatch { get; private set; } = "No child turn followed a preparation.";
        public int StatusCalls { get; private set; }
        public int MainLoads { get; private set; }
        public bool ChildInferenceCancelled { get; private set; }
        public bool SharedPrimary { get; init; }
        public bool ResearchParentAnswer { get; init; }
        public string? ChildReport { get; init; }
        public bool EmitChildReasoning { get; init; }
        public string? FinalDelegatedReceipt { get; private set; }
        public TaskCompletionSource ReplicaUnloaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models") return Json(new { data = new[]
            {
                new { id = ModelId, tags = ParentTags, status = new { value = _primaryLoaded ? "loaded" : "unloaded" } },
                new { id = ModelId + "@subagent", tags = ChildTags, status = new { value = _secondaryLoaded ? "loaded" : "unloaded" } },
            } });
            if (path == "/props") return Json(new { default_generation_settings = new { n_ctx = 32768 } });
            if (path == "/release") return Json(new { success = true });
            if (path == "/models/unload")
            {
                using var unload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal(ModelId + "@subagent", unload.RootElement.GetProperty("model").GetString());
                _secondaryLoaded = false;
                ReplicaUnloaded.TrySetResult();
                return Json(new { success = true });
            }
            if (path == "/models/load")
            {
                using var load = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal(ModelId, load.RootElement.GetProperty("model").GetString());
                // Loaded-primary companion reconciliation is idempotent; it
                // must not count as another physical primary load.
                if (!_primaryLoaded) MainLoads++;
                // The supervisor loads the copy together with its main model.
                _primaryLoaded = _secondaryLoaded = true;
                return Json(new { success = true });
            }
            if (path is "/agents/status" or "/agents/prepare")
            {
                if (path == "/agents/prepare")
                {
                    PrepareCalls++;
                    LastPrepareBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                    if (PrepareFailure == "transport") throw new TaskCanceledException("Native preparation transport deadline.");
                    if (PrepareFailure == "native") return Json(new { allowed = false, reason = "subagent.preparation_timeout",
                        detail = "Fünf Minuten ohne Promptfortschritt.", modelId = ModelId });
                    if (!SharedPrimary && !denySubagent && _primaryLoaded) _secondaryLoaded = true;
                }
                else StatusCalls++;
                var parallel = _primaryLoaded && !denySubagent && !SharedPrimary;
                return Json(new { allowed = parallel, reason = !_primaryLoaded ? "subagent.primary_not_loaded"
                        : denySubagent ? "subagent.vram_insufficient" : SharedPrimary ? "subagent.copy_not_resident" : null, modelId = ModelId,
                    instanceId = !_primaryLoaded ? null : parallel ? ModelId + "@subagent" : ModelId,
                    gpuIndex = !_primaryLoaded ? (int?)null : parallel ? 1 : 0,
                    contextLength = 32768, cacheStatus = PrepareCacheStatus, cachedTokens = 10,
                    executionMode = !_primaryLoaded ? "unavailable" : parallel ? "parallel" : "sequential",
                    requiredBytes = 3_000_000_000L, freeBytes = 8_000_000_000L });
            }
            if (path == "/sessions/discard")
            {
                using var discard = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Discarded.Add(discard.RootElement.GetProperty("model").GetString()!);
                return Json(new { success = true });
            }
            if (path is "/sessions/prepare" or "/sessions/save") return Json(new { success = true });
            if (path == "/v1/chat/completions/input_tokens") return Json(new { input_tokens = 100 });
            if (path != "/v1/chat/completions") throw new InvalidOperationException("Unexpected endpoint " + request.RequestUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var root = body.RootElement;
            var messages = root.GetProperty("messages").EnumerateArray().ToArray();
            var isChild = root.GetProperty("model").GetString() == ModelId + "@subagent"
                || messages.Any(static message => message.GetProperty("role").GetString() == "system"
                    && message.GetProperty("content").ToString() is { } policy && (policy.Contains("Subagent mit eigener Sitzung:", StringComparison.Ordinal)
                        || policy.Contains("MISSUM_COMPUTER_SKILL_V2", StringComparison.Ordinal)));
            var schemas = root.TryGetProperty("tools", out var tools) ? tools.GetRawText() : "[]";
            if (isChild)
            {
                _childStarted.TrySetResult();
                var turn = Interlocked.Increment(ref _childTurns);
                ChildSchemas.Add(schemas);
                if (turn == 1)
                {
                    FirstChildSystemPolicy = messages.First(static message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString();
                    if (LastPrepareBody is not null)
                    {
                        // The prepared prefix is only worth anything when the first inference opens with exactly it.
                        using var prepared = JsonDocument.Parse(LastPrepareBody);
                        var prefix = prepared.RootElement.GetProperty("prefixRequest");
                        var shared = prefix.GetProperty("messages").EnumerateArray().Select(static message => message.GetRawText()).ToArray();
                        PreparedPrefixMismatch = shared.SequenceEqual(messages.Take(shared.Length).Select(static message => message.GetRawText()))
                            && prefix.GetProperty("tools").GetRawText() == schemas
                            && prefix.GetProperty("parallel_tool_calls").GetRawText() == root.GetProperty("parallel_tool_calls").GetRawText()
                            ? null : prefix.GetProperty("messages").GetRawText() + "\n---\n" + root.GetProperty("messages").GetRawText();
                    }
                    FirstChildMessages = string.Join("\n", messages.Select(static message => message.GetProperty("content").ToString()));
                }
                if (holdChild)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        ChildInferenceCancelled = true;
                        throw;
                    }
                }
                if (childImmediatelyComplete) return EmitChildReasoning
                    ? TextWithReasoning(ChildReport ?? "Die eigene Aufgabe ist abgeschlossen.")
                    : Text(ChildReport ?? "Die eigene Aufgabe ist abgeschlossen.");
                return turn switch
                {
                    1 => Tool(ClientToolNames.CodingRead, new { path = "child.txt" }),
                    _ => Text("Das delegierte Dateiergebnis lautet CHILD_MARKER_731."),
                };
            }
            var parentTurn = Interlocked.Increment(ref _parentTurns);
            ParentSchemas.Add(schemas);
            ParentToolNames = tools.ValueKind == JsonValueKind.Array
                ? tools.EnumerateArray().Select(static item => item.GetProperty("function").GetProperty("name").GetString()!).ToArray() : [];
            if (parentTurn == 1)
                FirstParentSystemPolicy = messages.First(static message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString();
            ParentStarted.TrySetResult();
            if (pauseParent) await ContinueParent.Task.WaitAsync(cancellationToken);
            if (ChildReport is not null)
            {
                foreach (var message in messages.Where(static message => message.GetProperty("role").GetString() == "tool"))
                {
                    var receiptText = message.GetProperty("content").GetString();
                    if (receiptText is null) continue;
                    using var receipt = JsonDocument.Parse(receiptText);
                    if (!receipt.RootElement.TryGetProperty("status", out var status) || status.GetString() != "completed") continue;
                    FinalDelegatedReceipt = receiptText;
                    return Text("Das vollständige delegierte Ergebnis wurde übernommen.");
                }
            }
            if (ResearchParentAnswer)
            {
                Assert.Equal(1, ChildTurns);
                Assert.Contains(messages, message => message.GetProperty("role").GetString() == "tool"
                    && message.GetProperty("content").GetString()?.Contains("\"status\":\"completed\"", StringComparison.Ordinal) == true);
                return Text("Das abgeschlossene Rechercheergebnis wurde übernommen.");
            }
            if (denySubagent || holdChild || initiallyUnloaded) return Text("Der Hauptagent hat seine verfügbare Arbeit abgeschlossen.");
            if (emitInitialSpawn && parentTurn == 1)
                return Tool(SubagentToolNames.Spawn, new { task = "Read child.txt and report its marker." });
            if (parentTurn == (emitInitialSpawn ? 2 : 1))
            {
                var receipts = messages.Where(static item => item.GetProperty("role").GetString() == "tool")
                    .Select(static item => item.GetProperty("content").GetString()).ToArray();
                var receipt = receipts.FirstOrDefault(static text => text?.Contains("\"status\":\"started\"", StringComparison.Ordinal) == true);
                Assert.True(receipt is not null, string.Join("\n", receipts));
                await _childStarted.Task.WaitAsync(cancellationToken);
                ParentWorkedWhileChildActive = true;
                using var receiptJson = JsonDocument.Parse(receipt!);
                return Tool(SubagentToolNames.Wait, new { runId = receiptJson.RootElement.GetProperty("runId").GetString() });
            }
            ParentUsedChildResult = messages.Any(static message => message.GetProperty("content").ValueKind == JsonValueKind.String
                && message.GetProperty("content").GetString()?.Contains("CHILD_MARKER_731", StringComparison.Ordinal) == true);
            return Text("Ich habe das delegierte Ergebnis CHILD_MARKER_731 direkt verwendet.");
        }

        private static HttpResponseMessage Tool(string name, object arguments) => Sse(new { tool_calls = new[]
        {
            new { index = 0, id = Guid.NewGuid().ToString("N"), type = "function", function = new
            { name = ModelRuntimeClient.ToTransportToolName(name), arguments = JsonSerializer.Serialize(arguments) } },
        } }, "tool_calls");
        private static HttpResponseMessage Text(string content) => Sse(new { content }, "stop");
        private static HttpResponseMessage TextWithReasoning(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent("data: " + JsonSerializer.Serialize(new
                { choices = new[] { new { delta = new { reasoning_content = "PRIVATE_CHILD_REASONING" } } } })
                + "\n\ndata: " + JsonSerializer.Serialize(new
                { choices = new[] { new { delta = new { content }, finish_reason = "stop" } } })
                + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
        };
        private static HttpResponseMessage Sse(object delta, string finish) => new(HttpStatusCode.OK)
        {
            Content = new StringContent("data: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta, finish_reason = finish } } })
                + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
        };
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
