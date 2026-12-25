using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Gateway;

namespace Missum.Ai.Server.Tests;

public sealed class ComputerUseModelTests
{
    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];

    [Fact]
    public void OldComputerObservationsAreRemovedWithoutLosingActionsOrLatestImage()
    {
        var args = JsonSerializer.SerializeToElement(new { });
        var messages = new LmChatMessage[]
        {
            new("system", "policy"), new("user", "task"),
            new("assistant", ToolCalls: [new("old", "computer.observe", args)]),
            new("tool", "large stale window list", ToolCallId: "old"),
            new("user", "old frame", ComputerObservationId: "frame-old", ComputerObservationRunId: "run-1"),
            new("assistant", ToolCalls: [new("action", "computer.act", args)]),
            new("tool", "action completed", ToolCallId: "action"),
            new("assistant", ToolCalls: [new("new", "computer.observe", args)]),
            new("tool", "new window list", ToolCallId: "new"),
            new("user", "new frame", ComputerObservationId: "frame-new", ComputerObservationRunId: "run-1"),
        };
        // Up to the retained number of frames the prompt only grows at its end, so the KV cache of a hybrid model
        // (which can roll back only to an early checkpoint) is never invalidated in its middle.
        Assert.Same(messages, ComputerPromptProjection.KeepLatestObservation(messages, "run-1"));
        var projected = ComputerPromptProjection.KeepLatestObservation(messages, "run-1", retain: 1);
        Assert.Equal(7, projected.Count);
        Assert.DoesNotContain(projected, item => item.ComputerObservationId == "frame-old");
        Assert.DoesNotContain(projected, item => item.ToolCallId == "old");
        Assert.Contains(projected, item => item.ToolCallId == "action" && item.Content == "action completed");
        Assert.Contains(projected, item => item.ComputerObservationId == "frame-new");
        Assert.Equal(10, ComputerPromptProjection.KeepLatestObservation(messages, "another-run", retain: 1).Count);
        Assert.Equal(10, messages.Length); // Projection never mutates the stored messages.
    }

    [Fact]
    public void EarlierRunsObservationsNoLongerReadAsTheCurrentScreen()
    {
        var args = JsonSerializer.SerializeToElement(new { });
        var messages = new LmChatMessage[]
        {
            new("assistant", ToolCalls: [new("earlier", "computer.observe", args)]),
            new("tool", "window list", ToolCallId: "earlier"),
            new("user", "Aktuelle Computer-Beobachtung.", ComputerObservationId: "frame-earlier", ComputerObservationRunId: "run-0"),
            new("assistant", "Fertig."),
            new("user", "Weiter"),
        };
        var projected = ComputerPromptProjection.KeepLatestObservation(messages, "run-1");
        Assert.Equal(messages.Length, projected.Count);
        Assert.Equal(ComputerPromptProjection.PreviousRunObservation, projected[2].Content);
        Assert.Null(projected[2].ComputerObservationId);
        // The same rewrite on every turn keeps the rendered prefix (and its KV cache) unchanged.
        Assert.Equal(projected, ComputerPromptProjection.KeepLatestObservation(projected, "run-1"));
        Assert.Equal("frame-earlier", messages[2].ComputerObservationId);
    }

    [Fact]
    public void ProjectionLeavesUnmatchedToolExchangesIntact()
    {
        var args = JsonSerializer.SerializeToElement(new { });
        var messages = new LmChatMessage[]
        {
            new("assistant", ToolCalls: [new("open", "computer.observe", args), new("other", "computer.act", args)]),
            new("tool", "result", ToolCallId: "open"),
            new("user", "old", ComputerObservationId: "old", ComputerObservationRunId: "run-1"),
            new("user", "new", ComputerObservationId: "new", ComputerObservationRunId: "run-1"),
        };
        Assert.Equal(messages, ComputerPromptProjection.KeepLatestObservation(messages, "run-1"));
    }

    [Fact]
    public void TransientObservationIsBoundToRunAndProposalAndNeverStoredInCheckpoint()
    {
        using var store = new ComputerObservationStore();
        var id = store.Put("run-1", "proposal-1", Png);
        Assert.Equal(Png, store.Get("run-1", id, "proposal-1"));
        Assert.Null(store.Get("run-2", id));
        Assert.Null(store.Get("run-1", id, "proposal-2"));
        Assert.Throws<InvalidOperationException>(() => store.Put("run-1", "proposal-1", Png));
        // A run keeps its recent frames (they stay in its prompt); beyond the bound the oldest go first.
        var recent = Enumerable.Range(2, ComputerPromptProjection.MaximumRetainedObservations)
            .Select(index => store.Put("run-1", "proposal-" + index, Png)).ToArray();
        Assert.Equal(Png, store.Get("run-1", id));
        Assert.All(recent, frame => Assert.Equal(Png, store.Get("run-1", frame)));
        var newest = store.Put("run-1", "proposal-99", Png);
        Assert.Null(store.Get("run-1", id));
        Assert.Equal(Png, store.Get("run-1", newest));
        id = newest;
        var message = new LmChatMessage("user", "screen", ComputerObservationId: id, ComputerObservationRunId: "run-1") { ComputerImage = Png };
        var checkpointJson = JsonSerializer.Serialize(message);
        Assert.DoesNotContain("ComputerImage", checkpointJson);
        Assert.DoesNotContain(Convert.ToBase64String(Png), checkpointJson);
        var projected = ModelRuntimeClient.PrepareNativeRequestMessages([message]);
        var nativeMessage = JsonSerializer.Serialize(ModelRuntimeClient.ToOpenAiMessage(projected[^1]));
        Assert.Contains("data:image/png;base64," + Convert.ToBase64String(Png), nativeMessage);
        store.RemoveRun("run-1");
        Assert.Null(store.Get("run-1", id));
    }

    [Fact]
    public void DesktopToolsJoinEveryOtherToolOfTheRun()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, required = Array.Empty<string>(), additionalProperties = false });
        var request = new RunRequest("1", RunMode.Coding, [], ClientCapabilities: ["computer.use", "coding.process", "workspace", "workspace.open"],
            ClientTools: [new("computer.observe", "Observe", ToolRiskClass.ReadOnly, schema, 300, 10000),
                new("computer.act", "Act", ToolRiskClass.LocalMutation, schema, 300, 10000)]);
        var catalog = new AgentToolCatalog();
        var tools = catalog.GetAvailableTools(request);
        // Desktop control runs through the main agent: it keeps its other tools and starts the Computer-Use agent; only
        // that agent sees computer.observe and computer.act. A client without subagents gets agent.run for it.
        Assert.DoesNotContain(tools, tool => tool.Name is "computer.observe" or "computer.act");
        var run = Assert.Single(tools, tool => tool.Name == InlineAgentCatalog.RunTool);
        Assert.Contains("computer-use", run.Schema.GetRawText());
        Assert.Contains(tools, tool => tool.Name == "workspace.open");
        Assert.Contains(catalog.GetAvailableTools(request with { ClientCapabilities = [] }), tool => tool.Name == InlineAgentCatalog.RunTool);
        Assert.DoesNotContain(tools, tool => SubagentToolNames.All.Contains(tool.Name));
        var withSubagents = catalog.GetAvailableTools(request with { ClientCapabilities = [.. request.ClientCapabilities!, "subagents"] });
        Assert.DoesNotContain(withSubagents, tool => tool.Name == InlineAgentCatalog.RunTool);
        var spawn = Assert.Single(withSubagents, tool => tool.Name == SubagentToolNames.Spawn);
        catalog.Validate(spawn, JsonSerializer.SerializeToElement(new { task = "Rechner öffnen", agent = InlineAgents.ComputerUse }));
        Assert.Equal(tools.Select(static tool => tool.Name).Except([InlineAgentCatalog.RunTool]),
            withSubagents.Select(static tool => tool.Name).Except(SubagentToolNames.All));
        Assert.Equal("subagent.spawn (agent=computer-use)", InlineAgents.MainAgentToolName("computer.act"));
        Assert.Equal("agent.run (agent=computer-use)", InlineAgents.MainAgentToolName("computer.act", subagentsOffered: false));
        // An ordinary subagent never controls the computer, whatever its access level.
        foreach (var access in SubagentAccess.All)
            Assert.DoesNotContain(catalog.GetAvailableTools(request with { Subagent = new("parent", "agent", "Aufgabe", "session", Access: access) }),
                tool => tool.Name is "computer.observe" or "computer.act" || tool.Name == InlineAgentCatalog.RunTool);
        var child = InlineAgentCatalog.CreateChildRequest(request with { SessionId = Guid.NewGuid().ToString() }, InlineAgentCatalog.ComputerUse,
            "Rechner öffnen", "run-parent", "computer-use-1", Guid.NewGuid().ToString(), "model", "operation-1");
        Assert.Equal(["computer.act", "computer.observe"], catalog.GetAvailableTools(child).Select(static tool => tool.Name).Order().ToArray());
        Assert.Equal("Rechner öffnen", Assert.Single(child.Messages).Content[0].Text);
        Assert.True(InlineAgentCatalog.IsInline(child.Subagent));
        Assert.Equal(GpuLeaseMode.Shared, RunProcessor.SubagentLeaseMode(child.Subagent));

        var realRequest = request with { ProtocolVersion = MissumAiProtocol.Version,
            Messages = [new RunMessage("user", [new ContentPart("text", "Test")])],
            ClientCapabilities = ["coding", "computer.use"], CodingOptions = new(WorkspacePath: @"C:\work") };
        RunRequestValidator.Validate(realRequest);
        Assert.False(ScienceInitialPlanGuard.Applies(realRequest));

        // Unreal, Blender and Computer-Use together bring far more than 16 model tools.
        var many = Enumerable.Range(0, 40).Select(index => new ToolDescriptor($"program.tool{index}", "Tool", ToolRiskClass.LocalMutation, schema, 300, 10000))
            .Concat(realRequest.ClientTools!).ToArray();
        RunRequestValidator.Validate(realRequest with { ClientTools = many });
    }

    [Fact]
    public void OlderWebPageStatesGiveWayInBatchesToTheLatestCompletePage()
    {
        var args = JsonSerializer.SerializeToElement(new { });
        static string Page(int n) => JsonSerializer.Serialize(new { status = "completed",
            result = new { surface = "web", observationId = "web-" + n, page = new { title = "Seite " + n, text = new string('x', 500) } } });
        static string Changes(int n) => JsonSerializer.Serialize(new { status = "completed",
            result = new { surface = "web", observationId = "web-" + n, changes = new { text = "neu " + n } } });
        var messages = new List<LmChatMessage> { new("system", "policy"), new("user", "task") };
        void Add(string id, string content)
        {
            messages.Add(new("assistant", ToolCalls: [new(id, "computer.act", args)]));
            messages.Add(new("tool", content, ToolCallId: id));
        }
        Add("a", Page(1));
        Add("b", Changes(2));
        Add("c", Page(3));
        Add("d", Changes(4));
        // A few stale results stay: the prompt only grows at its end and the cached prefix stays valid.
        Assert.Same(messages, ComputerPromptProjection.CompactPageStates(messages));
        var compacted = ComputerPromptProjection.CompactPageStates(messages, retainCount: 2);
        Assert.Equal(ComputerPromptProjection.StalePageState, compacted.Single(item => item.ToolCallId == "a").Content);
        Assert.Equal(ComputerPromptProjection.StalePageState, compacted.Single(item => item.ToolCallId == "b").Content);
        // The latest complete page and the changes after it are what the model works with.
        Assert.Equal(Page(3), compacted.Single(item => item.ToolCallId == "c").Content);
        Assert.Equal(Changes(4), compacted.Single(item => item.ToolCallId == "d").Content);
        Assert.Equal(messages.Count, compacted.Count);
        // Until the next batch has piled up, a further pass changes nothing.
        Assert.Same(compacted, ComputerPromptProjection.CompactPageStates(compacted, retainCount: 2));
        // Desktop results are left to the picture projection.
        var desktop = new List<LmChatMessage>(messages) { new("tool", """{"status":"completed","result":{"surface":"desktop"}}""", ToolCallId: "e") };
        Assert.Contains(ComputerPromptProjection.CompactPageStates(desktop, retainCount: 2), item => item.ToolCallId == "e" && item.Content!.Contains("desktop"));
    }

    [Fact]
    public void OnlyDesktopActionsWithoutPictureAskForAFreshObservation()
    {
        static ClientToolResult Result(object value) => new("p", "completed", JsonSerializer.SerializeToElement(value));
        Assert.False(ComputerObservationGuard.NeedsInstruction(Result(new { surface = "web", observationId = "web-2", changes = new { } })));
        Assert.False(ComputerObservationGuard.NeedsInstruction(Result(new { surface = "desktop", observationTransferId = "t-1" })));
        Assert.True(ComputerObservationGuard.NeedsInstruction(Result(new { surface = "desktop", status = "completed" })));
    }

    [Fact]
    public void ComputerUseAgentStartsWithItsCompleteGuideAndOnlyTheTaskDiffers()
    {
        var web = new RunRequest("1", RunMode.General, [], ClientCapabilities: ["documents"]);
        var desktop = web with { ClientCapabilities = ["documents", InlineAgents.DesktopCapability] };
        var webStart = InlineAgentCatalog.CreateInitialMessages(InlineAgentCatalog.ComputerUse, "Löse das Widget.", web);
        var desktopStart = InlineAgentCatalog.CreateInitialMessages(InlineAgentCatalog.ComputerUse, "Löse das Widget.", desktop);
        // The whole Computer-Use guide is there before the first step: no extra round when the first action runs.
        Assert.Contains(webStart, message => message.Content?.StartsWith("MISSUM_COMPUTER_SKILL_V2\n", StringComparison.Ordinal) == true);
        // Instructions and guide are the same with and without the desktop stage; only the task names it.
        Assert.Equal(webStart[..^1].Select(static message => message.Content), desktopStart[..^1].Select(static message => message.Content));
        Assert.Equal("Löse das Widget.", desktopStart[^1].Content);
        Assert.StartsWith("Löse das Widget.", webStart[^1].Content, StringComparison.Ordinal);
        Assert.Contains("nicht freigegeben", webStart[^1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectingTheDesktopStageKeepsTheSessionToolList()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false });
        var previous = new RunRequest("1", RunMode.Coding, [], ClientCapabilities: ["coding", "documents"],
            ClientTools: [new("computer.observe", "Observe", ToolRiskClass.ReadOnly, schema, 300, 10000),
                new("computer.act", "Act", ToolRiskClass.LocalMutation, schema, 300, 10000)]);
        Assert.Equal(Signature(previous), Signature(previous with { ClientCapabilities = ["coding", "documents", InlineAgents.DesktopCapability] }));
        Assert.NotEqual(Signature(previous), Signature(previous with { ClientTools = [] }));

        static string Signature(RunRequest request) => SessionPrompt.Signature(request, "coding", new AgentToolCatalog().GetAvailableTools(request),
            contextProfileVersion: null);
    }

    [Fact]
    public void PicturesAndPageStatesGiveWayTogetherSoTheCacheIsRebuiltOnce()
    {
        var args = JsonSerializer.SerializeToElement(new { });
        static string Page(int n, int size) => JsonSerializer.Serialize(new { status = "completed", observationTransferId = "t" + n,
            result = new { surface = "web", observationId = "web-" + n, page = new { title = "Seite " + n, text = new string('x', size) } } });
        List<LmChatMessage> Run(int steps, int size)
        {
            var messages = new List<LmChatMessage> { new("system", "policy"), new("user", "task") };
            for (var step = 1; step <= steps; step++)
            {
                messages.Add(new("assistant", ToolCalls: [new("a" + step, "computer.act", args)]));
                messages.Add(new("tool", Page(step, size), ToolCallId: "a" + step));
                messages.Add(new("user", "frame " + step, ComputerObservationId: "f" + step, ComputerObservationRunId: "run-1"));
            }
            return messages;
        }
        // Nothing due: the prompt only grows.
        var few = Run(3, 100);
        Assert.Same(few, ComputerPromptProjection.Compact(few, "run-1", computerRun: true, contextTokens: 1_000_000));
        // Seven pictures are due: the older page states go along in the same rebuild.
        var pictures = ComputerPromptProjection.Compact(Run(7, 100), "run-1", computerRun: true, contextTokens: 1_000_000);
        Assert.Single(pictures, message => message.ComputerObservationId is not null);
        Assert.Equal(6, pictures.Count(message => message.Content == ComputerPromptProjection.StalePageState));
        Assert.Equal(6, pictures.Count(message => message.Content == ComputerPromptProjection.DroppedActionImage));
        // Page states fill a quarter of a small context: the older pictures go along.
        var pages = ComputerPromptProjection.Compact(Run(3, 15_000), "run-1", computerRun: true, contextTokens: 32_000);
        Assert.Equal(2, pages.Count(message => message.Content == ComputerPromptProjection.StalePageState));
        Assert.Single(pages, message => message.ComputerObservationId is not null);
        // The same page states stay in a large context.
        var large = Run(3, 15_000);
        Assert.Same(large, ComputerPromptProjection.Compact(large, "run-1", computerRun: true, contextTokens: 1_000_000));
        Assert.Equal(160_000, ComputerPromptProjection.StalePageCharacters(1_000_000));
        Assert.Equal(24_000, ComputerPromptProjection.StalePageCharacters(16_000));
    }
}
