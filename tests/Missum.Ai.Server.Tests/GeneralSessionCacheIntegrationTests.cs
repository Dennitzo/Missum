using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Data;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using Missum.Ai.Server.Core.Runs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Missum.Ai.Server.Tests;

public sealed class GeneralSessionCacheIntegrationTests
{
    private static readonly int[] ContinuedRequestIndices = [2, 3, 4];

    [Fact]
    public async Task ReusedPreparedSessionHistoryDoesNotReportAnotherCompactionOperation()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.GeneralModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var request = Request("prepared-session", [Message("user", "Arbeite mit dem gespeicherten Arbeitsstand weiter.")],
            NativeHandler.ModelA) with { SessionContext = new("prepared-history", 12, 1, 1000, PreparedByAi: true) };

        var first = await services.CompleteAsync(request);
        var second = await services.CompleteAsync(request with { Messages = [.. request.Messages,
            Message("assistant", native.Answers[0]), Message("user", "Setze mit dem nächsten Punkt fort.")] });

        foreach (var runId in new[] { first, second })
        {
            var changed = Assert.Single(await services.Repository.GetEventsAfterAsync(runId, 0),
                item => item.Type == RunEventTypes.ContextChanged);
            Assert.True(changed.Data.GetProperty("wasCompacted").GetBoolean());
            Assert.True(changed.Data.GetProperty("historyWasCompacted").GetBoolean());
            Assert.False(changed.Data.GetProperty("compactionPerformed").GetBoolean());
        }
    }

    [Fact]
    public async Task CodingContinuationKeepsEvaluatedPolicyOrderAndToolSchemaOrderWithoutFreshGpuAdmission()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var request = Request("pinned-prefix-session", [Message("user", "Prüfe das Projekt.")], NativeHandler.ModelA) with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelA,
            ClientCapabilities = ["coding", "subagents", "math.lean"],
            CodingOptions = new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true),
        };
        var available = new AgentToolCatalog().GetAvailableTools(request);
        var tools = RunProcessor.CreateModelToolDefinitions(available, null, directTools: true).Reverse().ToArray();
        var original = RunProcessor.CreateInitialMessages(request, "coding", available.Select(tool => tool.Name).ToArray());
        Assert.Contains(SubagentAgentPolicy.Manager, original[0].Content, StringComparison.Ordinal);
        // Lean is a skill now: the run lists it in the skill index, its rules follow with the first call.
        Assert.Contains(original, static message => message.Content?.Contains("- Lean-Beweis (math.formalProof): ", StringComparison.Ordinal) == true);
        original[0] = original[0] with { Content = original[0].Content!
            .Replace("\n\n" + SubagentAgentPolicy.Manager, string.Empty, StringComparison.Ordinal)
            + "\n\n" + SubagentAgentPolicy.Manager };
        var evaluated = ModelRuntimeClient.PrepareLanguageBoundMessages(original);
        var checkpoint = new AgentRunCheckpoint([.. evaluated, new("assistant", "Gespeicherte Prüfung.")], 1, 0, 100, 10,
            PreserveSessionPromptPrefix: true, UseStableSubagentToolCatalog: true,
            ContextTools: tools, ToolCatalogSignature: ToolContextProfiles.Signature(tools, NativeHandler.ModelA),
            SubagentToolsetVersion: SessionToolCatalog.SubagentToolsetVersion);
        var previousRun = (await services.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await services.Repository.SaveCheckpointAsync(previousRun, checkpoint);
        Assert.True(await services.Repository.FinalizeConversationAsync(previousRun, new(null, NativeHandler.ModelA, 100, 10)));

        await services.CompleteAsync(request with { Messages = [.. request.Messages,
            Message("assistant", "Gespeicherte Prüfung."), Message("user", "Setze die Prüfung fort.")] });

        var sent = Assert.Single(native.Requests).Body;
        var sentMessages = sent.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(checkpoint.Messages.Count, sentMessages.Take(checkpoint.Messages.Count).Count());
        for (var index = 0; index < checkpoint.Messages.Count; index++)
        {
            Assert.Equal(checkpoint.Messages[index].Role, sentMessages[index].GetProperty("role").GetString());
            Assert.Equal(checkpoint.Messages[index].Content, sentMessages[index].GetProperty("content").GetString());
        }
        Assert.Equal(ModelRuntimeClient.PrepareTransportTools(NativeHandler.ModelA, tools).GetRawText(),
            sent.GetProperty("tools").GetRawText());
        // The offer never depends on the GPUs, so no round asks for an admission.
        Assert.Equal(0, native.SubagentAdmissionChecks);
        Assert.DoesNotContain(native.Operations, operation => operation.Path == "/agents/prepare");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASessionFromBeforeTheIndependentSubagentsKeepsItsExactPolicyAndTools(bool subagentsWereOffered)
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var request = Request("former-subagents-session-" + subagentsWereOffered, [Message("user", "Prüfe das Projekt.")], NativeHandler.ModelA) with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelA, ClientCapabilities = ["coding", "subagents"],
            CodingOptions = new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true),
        };
        var toolset = subagentsWereOffered ? SubagentToolset.Legacy : SubagentToolset.LegacyWithoutSubagents;
        var available = new AgentToolCatalog().GetAvailableTools(request, toolset);
        var saved = RunProcessor.CreateModelToolDefinitions(available, null, directTools: true).ToArray();
        Assert.Equal(subagentsWereOffered, saved.Any(static tool => AgentToolCatalog.IsLegacySubagentTool(tool)));
        var evaluated = ModelRuntimeClient.PrepareLanguageBoundMessages([new("system", "Frühere Regeln mit früherer Delegation."),
            new("user", "Prüfe das Projekt.")]);
        // The stored checkpoint has no toolset version: that is how an older gateway wrote it.
        var checkpoint = new AgentRunCheckpoint([.. evaluated, new("assistant", "Gespeicherte Prüfung.")], 1, 0, 100, 10,
            PreserveSessionPromptPrefix: true, UseStableSubagentToolCatalog: subagentsWereOffered, SelectedModelId: NativeHandler.ModelA,
            ContextTools: saved, ToolCatalogSignature: ToolContextProfiles.Signature(saved, NativeHandler.ModelA));
        Assert.Equal(toolset, SessionToolCatalog.SubagentToolsOf(checkpoint));
        var previousRun = (await services.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await services.Repository.SaveCheckpointAsync(previousRun, checkpoint);
        Assert.True(await services.Repository.FinalizeConversationAsync(previousRun, new(null, NativeHandler.ModelA, 100, 10)));
        var followUp = request with { Messages = [.. request.Messages,
            Message("assistant", "Gespeicherte Prüfung."), Message("user", "Setze die Prüfung nach dem Update fort.")] };

        await services.CompleteAsync(followUp);

        var sent = Assert.Single(native.Requests).Body;
        Assert.Equal(ModelRuntimeClient.PrepareTransportTools(NativeHandler.ModelA, saved).GetRawText(), sent.GetProperty("tools").GetRawText());
        var sentMessages = sent.GetProperty("messages").EnumerateArray().ToArray();
        for (var index = 0; index < checkpoint.Messages.Count; index++)
            Assert.Equal(checkpoint.Messages[index].Content, sentMessages[index].GetProperty("content").GetString());
        // It stays a former session, and its spawn calls without access keep their full rights.
        var nextRun = (await services.Repository.CreateAsync(followUp, null)).Snapshot.RunId;
        var next = (await services.Repository.GetSessionContextAsync(nextRun, followUp))!;
        Assert.Equal(toolset, SessionToolCatalog.SubagentToolsOf(next));
        var spawn = JsonSerializer.SerializeToElement(new { task = "Teilaufgabe" });
        Assert.Equal(SubagentAccess.Edit, AgentToolCatalog.RequestedAccess(spawn, toolset));
        Assert.Equal(SubagentAccess.Read, AgentToolCatalog.RequestedAccess(spawn, SubagentToolset.Current));
    }

    [Fact]
    public async Task AFormerSessionWithoutSubagentsGetsThemWithPlanMode()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var request = Request("former-plan-session", [Message("user", "Prüfe das Projekt.")], NativeHandler.ModelA) with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelA, ClientCapabilities = ["coding", "subagents"],
            CodingOptions = new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true),
        };
        var saved = RunProcessor.CreateModelToolDefinitions(new AgentToolCatalog().GetAvailableTools(request, SubagentToolset.LegacyWithoutSubagents),
            null, directTools: true).ToArray();
        var previousRun = (await services.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await services.Repository.SaveCheckpointAsync(previousRun, new AgentRunCheckpoint(
            [.. ModelRuntimeClient.PrepareLanguageBoundMessages([new("system", "Frühere Regeln."), new("user", "Prüfe das Projekt.")]),
                new("assistant", "Gespeicherte Prüfung.")], 1, 0, 100, 10,
            PreserveSessionPromptPrefix: true, SelectedModelId: NativeHandler.ModelA,
            ContextTools: saved, ToolCatalogSignature: ToolContextProfiles.Signature(saved, NativeHandler.ModelA)));
        Assert.True(await services.Repository.FinalizeConversationAsync(previousRun, new(null, NativeHandler.ModelA, 100, 10)));

        await services.CompleteAsync(request with { ConversationProfile = ConversationProfile.PlanMode, Messages = [.. request.Messages,
            Message("assistant", "Gespeicherte Prüfung."), Message("user", "Plane die Änderung.")] });

        var tools = Assert.Single(native.Requests).Body.GetProperty("tools").GetRawText();
        Assert.Contains(ModelRuntimeClient.ToTransportToolName(SubagentToolNames.Spawn), tools, StringComparison.Ordinal);
        Assert.Contains(ModelRuntimeClient.ToTransportToolName(SubagentToolNames.Wait), tools, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFormerSessionGetsTheCurrentSubagentToolsWithTheNextModel()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var request = Request("former-subagents-next-model", [Message("user", "Prüfe das Projekt.")], NativeHandler.ModelA) with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelA, ClientCapabilities = ["coding", "subagents"],
            CodingOptions = new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true),
        };
        var saved = RunProcessor.CreateModelToolDefinitions(new AgentToolCatalog().GetAvailableTools(request, SubagentToolset.Legacy),
            null, directTools: true).ToArray();
        saved[0] = saved[0] with { Description = saved[0].Description + " (ältere Fassung)" };
        var checkpoint = new AgentRunCheckpoint([new("system", "Frühere Regeln."), new("user", "Prüfe das Projekt."), new("assistant", "Gespeicherte Prüfung.")],
            1, 0, 100, 10, PreserveSessionPromptPrefix: true, UseStableSubagentToolCatalog: true, SelectedModelId: NativeHandler.ModelB, ContextTools: saved);
        var previousRun = (await services.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await services.Repository.SaveCheckpointAsync(previousRun, checkpoint);
        Assert.True(await services.Repository.FinalizeConversationAsync(previousRun, new(null, NativeHandler.ModelB, 100, 10)));
        var followUp = request with { Messages = [.. request.Messages,
            Message("assistant", "Gespeicherte Prüfung."), Message("user", "Weiter mit dem anderen Modell.")] };

        await services.CompleteAsync(followUp);

        var current = RunProcessor.CreateModelToolDefinitions(new AgentToolCatalog().GetAvailableTools(followUp), null, directTools: true);
        Assert.DoesNotContain(current, static tool => AgentToolCatalog.IsLegacySubagentTool(tool));
        Assert.Equal(ModelRuntimeClient.PrepareTransportTools(NativeHandler.ModelA, current).GetRawText(),
            Assert.Single(native.Requests).Body.GetProperty("tools").GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodingContinuationAdvertisesTheExplicitlyChangedClientToolsWithoutRemovingHistory(bool removeTool)
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var extension = new ToolDescriptor("com.example.lookup", "Liest einen ausgewählten lokalen Datensatz.", ToolRiskClass.ReadOnly,
            JsonSerializer.SerializeToElement(new { type = "object", properties = new { query = new { type = "string" } } }),
            TimeoutSeconds: 30, MaximumOutputBytes: 16_384);
        var request = Request("changed-tools-session", [Message("user", "Prüfe das Projekt.")], NativeHandler.ModelA) with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelA,
            ClientCapabilities = ["coding", "subagents"], ClientTools = removeTool ? [extension] : [],
            CodingOptions = new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true),
        };
        var available = new AgentToolCatalog().GetAvailableTools(request);
        var savedTools = RunProcessor.CreateModelToolDefinitions(available, null, directTools: true).Reverse().ToArray();
        var evaluated = ModelRuntimeClient.PrepareLanguageBoundMessages(RunProcessor.CreateInitialMessages(request, "coding",
            available.Select(tool => tool.Name).ToArray()));
        var checkpoint = new AgentRunCheckpoint([.. evaluated, new("assistant", "Gespeicherte Prüfung.")], 1, 0, 100, 10,
            PreserveSessionPromptPrefix: true, UseStableSubagentToolCatalog: true, ContextTools: savedTools,
            SubagentToolsetVersion: SessionToolCatalog.SubagentToolsetVersion);
        var previousRun = (await services.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await services.Repository.SaveCheckpointAsync(previousRun, checkpoint);
        Assert.True(await services.Repository.FinalizeConversationAsync(previousRun, new(null, NativeHandler.ModelA, 100, 10)));
        var followUp = request with { ClientTools = removeTool ? [] : [extension], Messages = [.. request.Messages,
            Message("assistant", "Gespeicherte Prüfung."), Message("user", "Nutze die aktuelle Werkzeugauswahl.")] };

        await services.CompleteAsync(followUp);

        var sent = Assert.Single(native.Requests).Body;
        var sentMessages = sent.GetProperty("messages").EnumerateArray().ToArray();
        for (var index = 0; index < checkpoint.Messages.Count; index++)
        {
            Assert.Equal(checkpoint.Messages[index].Role, sentMessages[index].GetProperty("role").GetString());
            Assert.Equal(checkpoint.Messages[index].Content, sentMessages[index].GetProperty("content").GetString());
        }
        var currentTools = RunProcessor.CreateModelToolDefinitions(new AgentToolCatalog()
            .GetAvailableTools(followUp), null, directTools: true);
        var sentTools = sent.GetProperty("tools");
        Assert.Equal(ModelRuntimeClient.PrepareTransportTools(NativeHandler.ModelA, currentTools).GetRawText(), sentTools.GetRawText());
        Assert.Equal(!removeTool, sentTools.EnumerateArray().Any(tool => tool.GetProperty("function").GetProperty("name").GetString()
            == ModelRuntimeClient.ToTransportToolName(extension.Name)));
        Assert.DoesNotContain(native.Operations, operation => operation.Path == "/agents/prepare");
    }

    private static readonly ToolDescriptor MemoryNotesTool = new(MemoryNoteToolContract.Name, "Pflegt das Projektgedächtnis.",
        ToolRiskClass.LocalMutation, JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = new { action = new { type = "string" } }, required = new[] { "action" }, additionalProperties = false,
        }), TimeoutSeconds: 15, MaximumOutputBytes: 16_384);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestartWithANewAppOrGatewayVersionKeepsTheEvaluatedToolList(bool legacyProfile)
    {
        // The De-Broglie-Bohm session after an update: the app now attaches memory.notes and the
        // gateway describes one tool differently. Same model, same selection: the KV cache stays valid.
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var request = Request("restart-session-" + legacyProfile, [Message("user", "Prüfe das Projekt.")], NativeHandler.ModelA) with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelA, ClientCapabilities = ["coding"],
            CodingOptions = new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true),
        };
        var available = new AgentToolCatalog().GetAvailableTools(request);
        var saved = RunProcessor.CreateModelToolDefinitions(available, null, directTools: true).ToArray();
        saved[0] = saved[0] with { Description = saved[0].Description + " (ältere Fassung)" };
        var evaluated = ModelRuntimeClient.PrepareLanguageBoundMessages(RunProcessor.CreateInitialMessages(request, "coding",
            available.Select(tool => tool.Name).ToArray()));
        var checkpoint = new AgentRunCheckpoint([.. evaluated, new("assistant", "Gespeicherte Prüfung.")], 1, 0, 100, 10,
            PreserveSessionPromptPrefix: true, SelectedModelId: NativeHandler.ModelA,
            ContextTools: legacyProfile ? null : saved, LastModelTools: legacyProfile ? saved : null);
        var previousRun = (await services.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await services.Repository.SaveCheckpointAsync(previousRun, checkpoint);
        Assert.True(await services.Repository.FinalizeConversationAsync(previousRun, new(null, NativeHandler.ModelA, 100, 10)));
        var followUp = request with { ClientTools = [MemoryNotesTool], Messages = [.. request.Messages,
            Message("assistant", "Gespeicherte Prüfung."), Message("user", "Setze die Prüfung nach dem Neustart fort.")] };

        await services.CompleteAsync(followUp);

        var sent = Assert.Single(native.Requests).Body;
        Assert.Equal(ModelRuntimeClient.PrepareTransportTools(NativeHandler.ModelA, saved).GetRawText(), sent.GetProperty("tools").GetRawText());
        var sentMessages = sent.GetProperty("messages").EnumerateArray().ToArray();
        for (var index = 0; index < checkpoint.Messages.Count; index++)
            Assert.Equal(checkpoint.Messages[index].Content, sentMessages[index].GetProperty("content").GetString());
    }

    [Fact]
    public async Task AnotherModelGetsTheCurrentToolList()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var request = Request("switched-model-session", [Message("user", "Prüfe das Projekt.")], NativeHandler.ModelA) with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelA, ClientCapabilities = ["coding"],
            CodingOptions = new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true),
        };
        var available = new AgentToolCatalog().GetAvailableTools(request);
        var saved = RunProcessor.CreateModelToolDefinitions(available, null, directTools: true).ToArray();
        saved[0] = saved[0] with { Description = saved[0].Description + " (ältere Fassung)" };
        var evaluated = ModelRuntimeClient.PrepareLanguageBoundMessages(RunProcessor.CreateInitialMessages(request, "coding",
            available.Select(tool => tool.Name).ToArray()));
        var checkpoint = new AgentRunCheckpoint([.. evaluated, new("assistant", "Gespeicherte Prüfung.")], 1, 0, 100, 10,
            PreserveSessionPromptPrefix: true, SelectedModelId: NativeHandler.ModelB, LastModelTools: saved);
        var previousRun = (await services.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await services.Repository.SaveCheckpointAsync(previousRun, checkpoint);
        Assert.True(await services.Repository.FinalizeConversationAsync(previousRun, new(null, NativeHandler.ModelB, 100, 10)));
        var followUp = request with { Messages = [.. request.Messages,
            Message("assistant", "Gespeicherte Prüfung."), Message("user", "Weiter mit dem anderen Modell.")] };

        await services.CompleteAsync(followUp);

        var sent = Assert.Single(native.Requests).Body;
        var current = RunProcessor.CreateModelToolDefinitions(new AgentToolCatalog().GetAvailableTools(followUp),
            null, directTools: true);
        Assert.Equal(ModelRuntimeClient.PrepareTransportTools(NativeHandler.ModelA, current).GetRawText(), sent.GetProperty("tools").GetRawText());
    }

    [Fact]
    public async Task ExplicitSubagentCapabilityRemovalRetiresItsSchemasWithoutRewritingHistory()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        var request = Request("removed-subagents-session", [Message("user", "Prüfe das Projekt.")], NativeHandler.ModelA) with
        {
            Mode = RunMode.Coding, PreferredCodingModelId = NativeHandler.ModelA,
            ClientCapabilities = ["coding", "subagents"],
            CodingOptions = new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true),
        };
        var available = new AgentToolCatalog().GetAvailableTools(request);
        var evaluated = ModelRuntimeClient.PrepareLanguageBoundMessages(RunProcessor.CreateInitialMessages(request, "coding",
            available.Select(tool => tool.Name).ToArray()));
        var checkpoint = new AgentRunCheckpoint([.. evaluated, new("assistant", "Gespeicherte Prüfung.")], 1, 0, 100, 10,
            PreserveSessionPromptPrefix: true, UseStableSubagentToolCatalog: true,
            ContextTools: RunProcessor.CreateModelToolDefinitions(available, null, directTools: true),
            SubagentToolsetVersion: SessionToolCatalog.SubagentToolsetVersion);
        var previousRun = (await services.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await services.Repository.SaveCheckpointAsync(previousRun, checkpoint);
        Assert.True(await services.Repository.FinalizeConversationAsync(previousRun, new(null, NativeHandler.ModelA, 100, 10)));
        var followUp = request with { ClientCapabilities = ["coding"], Messages = [.. request.Messages,
            Message("assistant", "Gespeicherte Prüfung."), Message("user", "Setze die Prüfung ohne Subagenten fort.")] };

        await services.CompleteAsync(followUp);

        var sent = Assert.Single(native.Requests).Body;
        var sentMessages = sent.GetProperty("messages").EnumerateArray().ToArray();
        for (var index = 0; index < checkpoint.Messages.Count; index++)
        {
            Assert.Equal(checkpoint.Messages[index].Role, sentMessages[index].GetProperty("role").GetString());
            Assert.Equal(checkpoint.Messages[index].Content, sentMessages[index].GetProperty("content").GetString());
        }
        var currentTools = RunProcessor.CreateModelToolDefinitions(new AgentToolCatalog()
            .GetAvailableTools(followUp), null, directTools: true);
        Assert.Equal(ModelRuntimeClient.PrepareTransportTools(NativeHandler.ModelA, currentTools).GetRawText(),
            sent.GetProperty("tools").GetRawText());
        Assert.Equal(0, native.SubagentAdmissionChecks);
        Assert.DoesNotContain(native.Operations, operation => operation.Path == "/agents/prepare");
        var nextRun = (await services.Repository.CreateAsync(followUp, null)).Snapshot.RunId;
        Assert.False((await services.Repository.GetSessionContextAsync(nextRun, followUp))!.UseStableSubagentToolCatalog);
    }

    [Fact]
    public async Task CompletedToolCallSavesNativeSessionBeforeTheClientToolCanStart()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        using var native = new NativeHandler { ReturnToolCall = true };
        using var http = new HttpClient(native);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var result = await runtime.CompleteChatAsync(NativeHandler.ModelA,
            [new("user", "Lies die Datei.")], [new("coding.read", "Read", JsonSerializer.SerializeToElement(new
            {
                type = "object", properties = new { path = new { type = "string" } },
            }))], modelRole: "coding", sessionCacheKey: "tool-session");
        Assert.Single(result.ToolCalls);
        var call = Assert.Single(native.Requests);
        var saved = native.Operations[call.OperationIndex + 1];
        Assert.Equal("/sessions/save", saved.Path);
        Assert.Equal("tool-session", saved.SessionKey);
    }

    [Theory]
    [InlineData(RunMode.General)]
    [InlineData(RunMode.Coding)]
    public async Task StopDuringFirstInferencePreservesNativePrefixAcrossNewRunsInSameSession(RunMode mode)
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.GeneralModelId = NativeHandler.ModelA;
        context.Options.CodingModelId = NativeHandler.ModelA;
        using var native = new NativeHandler { HoldFirstCompletion = true };
        using var services = new Services(context, native);
        var request = Request("stopped-session", [Message("user", "Merke dir EICHE-42 und erkläre ausführlich.")], NativeHandler.ModelA) with
        {
            Mode = mode, PreferredCodingModelId = NativeHandler.ModelA,
            ClientCapabilities = mode == RunMode.Coding ? ["coding"] : [],
            CodingOptions = mode == RunMode.Coding ? new(WorkspacePath: "C:/cache-test", ContinueSessionContext: true) : null,
        };
        var stopped = await services.StopDuringInferenceAsync(request, native.InferenceStarted.Task);
        var checkpoint = await services.Repository.GetCheckpointAsync(stopped);
        Assert.NotNull(checkpoint);
        Assert.True(checkpoint.PreserveSessionPromptPrefix);
        Assert.Equal(RunState.Cancelled, (await services.Repository.GetAsync(stopped))!.State);
        Assert.Contains(native.Operations, operation => operation.Path == "/sessions/save"
            && operation.SessionKey == native.Requests[0].SessionKey);

        var next = request with { Messages = [.. request.Messages, Message("user", "Stop beendet. Nenne nur die Kennung.")] };
        await services.CompleteAsync(next);
        AssertNativePrefix(native.Requests[0].Body, native.Requests[1].Body);
        var third = next with { Messages = [.. next.Messages, Message("assistant", native.Answers[^1]), Message("user", "Bestätige sie noch einmal.")] };
        await services.CompleteAsync(third);
        AssertNativePrefix(native.Requests[1].Body, native.Requests[2].Body);
        Assert.All(native.Requests, item => Assert.Equal(native.Requests[0].SessionKey, item.SessionKey));
        Assert.Equal(3, native.Requests.Count);
    }
    [Fact]
    public async Task GeneralRunsReuseExactNativePrefixAndReasoningAcrossSessionsModelsAndServiceRecreation()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.GeneralModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        var history = new List<RunMessage> { Message("user", "Die Projektkennung ist SONNE-42. Merke sie dir für die nächsten Fragen.") };
        string lastRun;
        using (var firstServices = new Services(context, native))
        {
            lastRun = await firstServices.CompleteAsync(Request("project-session", history, NativeHandler.ModelA));
            history.Add(Message("assistant", native.Answers[0]));
            history.Add(Message("user", "Welche Kennung habe ich genannt?"));

            // A different visible chat between prompts must select another native
            // session identity and must never inherit project-session reasoning.
            await firstServices.CompleteAsync(Request("different-session", [Message("user", "Eine unabhängige Frage zu REGEN-9.")], NativeHandler.ModelA));
            lastRun = await firstServices.CompleteAsync(Request("project-session", history, NativeHandler.ModelA));
            AssertNativePrefix(native.Requests[0].Body, native.Requests[2].Body);
            Assert.Contains(native.Requests[2].Body.GetProperty("messages").EnumerateArray(), message =>
                message.TryGetProperty("reasoning_content", out var reasoning) && reasoning.GetString() == NativeHandler.Reasoning(1));

            history.Add(Message("assistant", native.Answers[2]));
            history.Add(Message("user", "Bestätige die Kennung mit dem anderen Modell."));
            lastRun = await firstServices.CompleteAsync(Request("project-session", history, NativeHandler.ModelB));
            AssertNativePrefix(native.Requests[2].Body, native.Requests[3].Body);
            Assert.Equal(NativeHandler.ModelB, native.Requests[3].Body.GetProperty("model").GetString());
            Assert.Contains(native.Operations, operation => operation.Path == "/models/unload" && operation.Model == NativeHandler.ModelA);
            Assert.Contains(native.Operations, operation => operation.Path == "/models/load" && operation.Model == NativeHandler.ModelB);
            Assert.Null(await firstServices.Repository.GetCheckpointAsync(lastRun));
        }

        // This creates a new database wrapper, repository, processor and runtime
        // client. Continuation must therefore come from SQLite, not an object cache.
        using (var restartedServices = new Services(context, native))
        {
            history.Add(Message("assistant", native.Answers[3]));
            history.Add(Message("user", "Bestätige nach dem Neustart erneut die ursprüngliche Kennung."));
            var restored = await restartedServices.CompleteAsync(Request("project-session", history, NativeHandler.ModelA));
            Assert.NotEqual(lastRun, restored);
            AssertNativePrefix(native.Requests[3].Body, native.Requests[4].Body);
            Assert.Equal(NativeHandler.ModelA, native.Requests[4].Body.GetProperty("model").GetString());
            Assert.Contains(native.Requests[4].Body.GetProperty("messages").EnumerateArray(), message =>
                message.TryGetProperty("reasoning_content", out var reasoning) && reasoning.GetString() == NativeHandler.Reasoning(4));
        }

        Assert.Equal(5, native.Requests.Count);
        var key = native.Requests[0].SessionKey;
        Assert.False(string.IsNullOrWhiteSpace(key));
        Assert.NotEqual(key, native.Requests[1].SessionKey);
        Assert.All(ContinuedRequestIndices, index => Assert.Equal(key, native.Requests[index].SessionKey));
        Assert.DoesNotContain("SONNE-42", native.Requests[1].Body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(native.Requests[1].Body.GetProperty("messages").EnumerateArray(),
            message => message.TryGetProperty("reasoning_content", out _));
        Assert.All(native.Requests, request =>
        {
            Assert.True(request.Body.GetProperty("cache_prompt").GetBoolean());
            Assert.Equal("system", request.Body.GetProperty("messages")[0].GetProperty("role").GetString());
            Assert.Contains(CodingAgentPolicy.ResponseLanguagePrompt,
                request.Body.GetProperty("messages")[0].GetProperty("content").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(request.Body.GetProperty("messages").EnumerateArray(), message => message.GetProperty("content").ValueKind == JsonValueKind.String && message.GetProperty("content").GetString()!.StartsWith("Missum-Laufanweisung zur Sprache:", StringComparison.Ordinal));
            var before = native.Operations[request.OperationIndex - 1];
            var after = native.Operations[request.OperationIndex + 1];
            Assert.Equal("/sessions/prepare", before.Path);
            Assert.Equal(request.SessionKey, before.SessionKey);
            Assert.Equal("/sessions/save", after.Path);
            Assert.Equal(request.SessionKey, after.SessionKey);
            Assert.Equal(request.Body.GetProperty("model").GetString(), after.Model);
        });
        // The fixture proves native requests and durable exact-prefix continuity.
        // Hardware KV cache hits are deliberately not fabricated by this handler.
    }

    [Fact]
    public async Task EditedVisibleGeneralHistoryNeverRecoversAnObsoleteProviderReasoningTail()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.GeneralModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        using var services = new Services(context, native);
        await services.CompleteAsync(Request("edited-session", [Message("user", "Behalte den ursprünglichen Inhalt ALT-123.")], NativeHandler.ModelA));
        await services.CompleteAsync(Request("edited-session",
            [Message("user", "Der sichtbare Verlauf wurde zu NEU-789 geändert."), Message("assistant", native.Answers[0]),
                Message("user", "Nutze nur den bearbeiteten Verlauf.")], NativeHandler.ModelA));
        var sent = native.Requests[1].Body.GetProperty("messages");
        Assert.DoesNotContain("ALT-123", sent.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("NEU-789", sent.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(sent.EnumerateArray(), message => message.TryGetProperty("reasoning_content", out _));
        Assert.Equal(native.Requests[0].SessionKey, native.Requests[1].SessionKey);
    }

    [Fact]
    public async Task NativeTurnsCarryUserProfileAndRemoveForgottenRulesAfterGatewayRestart()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:19090");
        context.Options.GeneralModelId = NativeHandler.ModelA;
        using var native = new NativeHandler();
        const string memory = "Arbeitsweise-EICHE: Tabellen als CSV bereitstellen.";
        const string initialPrompt = "Erkläre das Ergebnis.";
        var request = Request("profile-session", [Message("user", initialPrompt)], NativeHandler.ModelA) with
        {
            UserProfile = new(memory, "client-fingerprint", 1),
        };

        using (var firstGateway = new Services(context, native))
        {
            await firstGateway.CompleteAsync(request);
            var firstMessages = native.Requests[0].Body.GetProperty("messages");
            Assert.Contains(memory, firstMessages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
            Assert.Equal(initialPrompt, firstMessages[1].GetProperty("content").GetString());
            request = request with { Messages = [.. request.Messages, Message("assistant", native.Answers[0]),
                Message("user", "Begründe es noch kurz.")] };
            await firstGateway.CompleteAsync(request);
            AssertNativePrefix(native.Requests[0].Body, native.Requests[1].Body);
            Assert.Equal(native.Requests[0].SessionKey, native.Requests[1].SessionKey);
        }

        using var restartedGateway = new Services(context, native);
        await restartedGateway.CompleteAsync(request with
        {
            UserProfile = null,
            Messages = [.. request.Messages, Message("assistant", native.Answers[1]), Message("user", "Zeige das Endergebnis.")],
        });
        var finalMessages = native.Requests[2].Body.GetProperty("messages");
        Assert.DoesNotContain(memory, finalMessages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Contains(finalMessages.EnumerateArray(),
            message => message.GetProperty("content").GetString() == initialPrompt);
        Assert.Contains(finalMessages.EnumerateArray(), message => message.TryGetProperty("reasoning_content", out var reasoning)
            && reasoning.GetString() == NativeHandler.Reasoning(2));
        Assert.NotEqual(native.Requests[1].SessionKey, native.Requests[2].SessionKey);
    }

    private static RunMessage Message(string role, string text) => new(role, [new("text", text)]);

    private static RunRequest Request(string session, IEnumerable<RunMessage> history, string model) => new(
        MissumAiProtocol.Version, RunMode.General, history.ToArray(), SessionId: session,
        ClientCapabilities: [], AllowedServerTools: [], PreferredGeneralModelId: model);

    private static void AssertNativePrefix(JsonElement previous, JsonElement next)
    {
        var prefix = previous.GetProperty("messages").EnumerateArray().Select(message => message.GetRawText()).ToArray();
        var continued = next.GetProperty("messages").EnumerateArray().Select(message => message.GetRawText()).ToArray();
        Assert.True(continued.Length > prefix.Length);
        Assert.Equal(prefix, continued.Take(prefix.Length));
    }

    private sealed class Services : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly HttpClient _http;
        private readonly MissumAiDatabase _database;
        private readonly ModelRuntimeClient _runtime;
        internal RunRepository Repository { get; }

        internal Services(TestServerContext context, NativeHandler native)
        {
            _database = new MissumAiDatabase(context.WrappedOptions);
            _http = new(native, disposeHandler: false);
            _runtime = new(_http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
            services.AddSingleton(_database);
            services.AddSingleton(_runtime);
            _provider = services.BuildServiceProvider();
            Repository = _provider.GetRequiredService<RunRepository>();
        }

        internal async Task<string> CompleteAsync(RunRequest request)
        {
            var id = (await Repository.CreateAsync(request, null)).Snapshot.RunId;
            await _provider.GetRequiredService<RunProcessor>().ProcessAsync(id, CancellationToken.None);
            Assert.Equal(RunState.Completed, (await Repository.GetAsync(id))!.State);
            var events = await Repository.GetEventsAfterAsync(id, 0);
            Assert.Single(events, item => item.Type == RunEventTypes.RunCompleted);
            Assert.DoesNotContain(events, item => item.Type == RunEventTypes.RunFailed);
            Assert.DoesNotContain(events, item => item.Type == RunEventTypes.ContextChanged
                && item.Data.GetProperty("compactionPerformed").GetBoolean());
            return id;
        }

        internal async Task<string> StopDuringInferenceAsync(RunRequest request, Task started)
        {
            var id = (await Repository.CreateAsync(request, null)).Snapshot.RunId;
            using var stop = new CancellationTokenSource();
            var processing = _provider.GetRequiredService<RunProcessor>().ProcessAsync(id, stop.Token);
            await started.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await Repository.CancelAsync(id));
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
            return id;
        }

        public void Dispose() { _provider.Dispose(); _runtime.Dispose(); _http.Dispose(); _database.Dispose(); }
    }

    private sealed record NativeRequest(JsonElement Body, string? SessionKey, int OperationIndex);
    private sealed record Operation(string Path, string? Model, string? SessionKey);

    private sealed class NativeHandler : HttpMessageHandler
    {
        // The native catalog exposes text GGUFs under coding/, including models
        // selected by the General role (BuildRuntimeStatuses publishes both roles).
        internal const string ModelA = "coding/Qwen3-General-Fixture-A~cachetest";
        internal const string ModelB = "coding/Qwen3-General-Fixture-B~cachetest";
        private static readonly string[] ModelIds = [ModelA, ModelB];
        private static readonly string[] ModelTags = ["missum-context-train:32768"];
        private string? _loaded = ModelA;
        private readonly Dictionary<string, string?> _sessions = new(StringComparer.Ordinal);
        internal List<NativeRequest> Requests { get; } = [];
        internal List<JsonElement> PlanRequests { get; } = [];
        internal List<Operation> Operations { get; } = [];
        internal List<string> Answers { get; } = [];
        internal bool HoldFirstCompletion { get; init; }
        internal bool ReturnToolCall { get; init; }
        internal int SubagentAdmissionChecks { get; private set; }
        internal TaskCompletionSource InferenceStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal static string Reasoning(int ordinal) => $"Ich prüfe den erhaltenen Sitzungskontext im Testschritt {ordinal}.";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models") return Json(new { data = ModelIds.Select(id =>
                new { id, tags = ModelTags, status = new { value = id == _loaded ? "loaded" : "unloaded" } }) });
            if (path == "/props") return Json(new { default_generation_settings = new { n_ctx = 32768 } });
            if (path == "/v1/chat/completions/input_tokens") return Json(new { input_tokens = 256 });
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = document.RootElement;
            var model = body.GetProperty("model").GetString()!;
            var session = body.TryGetProperty("sessionKey", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            Operations.Add(new(path, model, session));
            if (path == "/agents/status")
            {
                SubagentAdmissionChecks++;
                return Json(new { allowed = false, reason = "subagent.insufficient_vram", modelId = model,
                    instanceId = (string?)null, gpuIndex = (int?)null, contextLength = 32768 });
            }
            if (path == "/models/unload") { _loaded = null; return Json(new { success = true }); }
            if (path == "/models/load") { _loaded = model; return Json(new { success = true }); }
            if (path == "/sessions/prepare") { _sessions[model] = session; return Json(new { status = "prepared" }); }
            if (path == "/sessions/save") return Json(new { status = "saved" });
            if (path != "/v1/chat/completions") throw new InvalidOperationException("Unexpected native endpoint: " + path);
            Assert.Equal(_loaded, model);
            // Codex-Hauptläufe verlangen den initialen Arbeitsplan als ersten Werkzeugschritt.
            // Each new run (a new user turn) needs its own plan; a resumed run already has one.
            var planTool = ModelRuntimeClient.ToTransportToolName(Missum.Ai.Server.Core.Coding.CodingWorkingStateTools.PlanTool);
            if (!PlannedSinceLastUserMessage(body, planTool) && body.TryGetProperty("tools", out var offeredTools)
                && offeredTools.EnumerateArray().Any(tool => tool.GetProperty("function").GetProperty("name").GetString() == planTool))
            {
                PlanRequests.Add(body.Clone());
                return Json(new
                {
                    choices = new[] { new { message = new { role = "assistant", content = (string?)null,
                        tool_calls = new[] { new { id = "plan-1", type = "function",
                            function = new { name = ModelRuntimeClient.ToTransportToolName(Missum.Ai.Server.Core.Coding.CodingWorkingStateTools.PlanTool),
                                arguments = JsonSerializer.Serialize(new { steps = new[] { new { id = "p1", title = "Phase 1: Sitzungskontext prüfen" } }, phase = "planning" }) } } } }, finish_reason = "tool_calls" } },
                    usage = new { prompt_tokens = 256, completion_tokens = 32 },
                });
            }
            // The mandatory plan step is bookkeeping, not a content turn: tests count content requests only.
            Requests.Add(new(body.Clone(), _sessions.GetValueOrDefault(model), Operations.Count - 1));
            if (HoldFirstCompletion && Requests.Count == 1)
            {
                InferenceStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (ReturnToolCall)
                return Json(new
                {
                    choices = new[] { new { message = new { role = "assistant", content = (string?)null,
                        tool_calls = new[] { new { id = "read-source", type = "function",
                            function = new { name = ModelRuntimeClient.ToTransportToolName("coding.read"), arguments = "{\"path\":\"source.cs\"}" } } } }, finish_reason = "tool_calls" } },
                    usage = new { prompt_tokens = 256, completion_tokens = 32 },
                });
            var answer = $"Die geprüfte Antwort aus dem bereitgestellten Verlauf ist abgeschlossen (Testschritt {Requests.Count}).";
            Answers.Add(answer);
            return Json(new
            {
                choices = new[] { new { message = new { role = "assistant", content = answer, reasoning_content = Reasoning(Requests.Count) }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 256, completion_tokens = 32 },
            });
        }

        private static bool PlannedSinceLastUserMessage(JsonElement body, string planTool)
        {
            var messages = body.GetProperty("messages").EnumerateArray().ToArray();
            var lastUser = Array.FindLastIndex(messages, message => message.GetProperty("role").GetString() == "user");
            return messages.Skip(lastUser + 1).Any(message => message.TryGetProperty("tool_calls", out var calls)
                && calls.ValueKind == JsonValueKind.Array
                && calls.EnumerateArray().Any(call => call.GetProperty("function").GetProperty("name").GetString() == planTool));
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
