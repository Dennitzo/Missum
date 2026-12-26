using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Runtime;
using Missum.Ai.Server.Core.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Missum.Ai.Server.Tests;

/// <summary>
/// The life of subagents in the running gateway: two sessions, the slot of the copy, pauses, restarts, cancellation,
/// model switches and write claims. A fixture runtime answers per session (SITZUNG-x) and per task (AUFTRAG-x).
/// </summary>
public sealed partial class SubagentLifecycleTests
{
    private const string Main = "coding/Main-Q4~111111";
    private const string Other = "coding/Other-Q4~222222";
    private const string Copy = Main + "@subagent";

    [Fact]
    public async Task ASequentialResultIsTakenOverOnceAndTheMainPromptOnlyGrows()
    {
        using var gateway = new Gateway(copy: false);
        gateway.Runtime.Respond = turn => turn.Child ? Text("BEFUND " + turn.Name)
            : turn.Number == 1 ? Spawn("AUFTRAG-1") : Text("Fertig.");
        await gateway.StartAsync();
        var parent = await gateway.RunAsync("SITZUNG-A");

        await gateway.UntilAsync(parent, RunState.Completed);

        var turns = gateway.Runtime.Turns.ToArray();
        Assert.Equal(["SITZUNG-A", "AUFTRAG-1", "SITZUNG-A"], turns.Select(static turn => turn.Name));
        Assert.All(turns, static turn => Assert.Equal(Main, turn.Instance));
        Assert.Contains("BEFUND AUFTRAG-1", turns[2].Body);
        Assert.Contains("Bewerte seine Befunde kritisch", turns[2].Body);
        Assert.DoesNotContain("MISSUM_SUBAGENT_RESULTS", turns[2].Body);
        AssertExtends(turns[0], turns[2]);
        Assert.Equal([Main], gateway.Runtime.Discarded);
        Assert.Single(await gateway.Repository.GetEventsAfterAsync(parent, 0), static item => item.Type == SubagentToolNames.ResultConsumedEvent);
        Assert.Equal(0, gateway.RenewedPrompts);
    }

    [Fact]
    public async Task ARunThatWasActiveDuringAnUpdateContinuesWithThePresentRulesAndTools()
    {
        using var gateway = new Gateway(copy: false);
        gateway.Runtime.Respond = turn => turn.Child ? Text("BEFUND " + turn.Name)
            : turn is { Name: "SITZUNG-A", Number: 1 } ? Tool(SubagentToolNames.Spawn, new { task = "AUFTRAG-1" }) : Text("Fertig.");
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var formerTools = RunProcessor.CreateModelToolDefinitions(new AgentToolCatalog().GetAvailableTools(Request("SITZUNG-A")), null, directTools: true)
            .Select(static tool => tool with { Description = "OLDER_TOOL_TEXT" }).ToArray();
        await gateway.Repository.SaveCheckpointAsync(parent, new([new("system", "OLDER_RULES"), new("user", "SITZUNG-A"), new("assistant", "ZWISCHENSTAND")],
            3, 0, 0, 0, SelectedModelId: Main, UseStableSubagentToolCatalog: true, ContextTools: formerTools, LastModelTools: formerTools));

        await gateway.StartAsync();
        await gateway.UntilAsync(parent, RunState.Completed);
        var later = await gateway.RunAsync("SITZUNG-B");
        await gateway.UntilAsync(later, RunState.Completed);

        var turns = gateway.Runtime.Turns.Where(static turn => !turn.Child).ToArray();
        Assert.Equal(["SITZUNG-A", "SITZUNG-A", "SITZUNG-B"], turns.Select(static turn => turn.Name));
        Assert.Equal((turns[2].Tools, turns[2].System), (turns[0].Tools, turns[0].System));
        Assert.DoesNotContain("OLDER_", turns[0].Body);
        Assert.Contains("ZWISCHENSTAND", turns[0].Body);
        AssertExtends(turns[0], turns[1]);
        Assert.Equal(1, gateway.RenewedPrompts);
        // It was told now that a subagent without access works like the main agent.
        var (_, request) = Assert.Single(await gateway.Repository.GetSubagentRunsAsync(parent));
        Assert.Equal(SubagentAccess.Edit, request.Subagent!.Access);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanModeCommissionsAnIndependentReadingSubagentAndWorksWithItsResult(bool copy)
    {
        using var gateway = new Gateway(copy);
        gateway.Runtime.Respond = turn => turn.Child ? Text("BEFUND " + turn.Name) : turn.Number switch
        {
            // Even a call that names more access starts; the subagent then only reads.
            1 => Spawn("AUFTRAG-1", "edit"),
            2 when copy => WaitFor(turn, "AUFTRAG-1"),
            _ => Text("Plan."),
        };
        await gateway.StartAsync();
        var parent = await gateway.RunAsync("SITZUNG-A", Request("SITZUNG-A") with { ConversationProfile = ConversationProfile.PlanMode });

        await gateway.UntilAsync(parent, RunState.Completed);

        var (child, request) = Assert.Single(await gateway.Repository.GetSubagentRunsAsync(parent));
        Assert.Equal(RunState.Completed, child.State);
        Assert.Equal(SubagentAccess.Read, request.Subagent!.Access);
        Assert.Equal(ConversationProfile.PlanMode, request.ConversationProfile);
        var last = gateway.Runtime.Turns.Last(static turn => !turn.Child);
        Assert.Contains("BEFUND AUFTRAG-1", last.Body);
        Assert.Contains("Arbeite zutreffende Befunde in deinen Plan", last.Body);
        Assert.Equal(0, gateway.RenewedPrompts);
    }

    [Fact]
    public async Task ToolsAndSystemPromptOfTheMainAgentDoNotDependOnTheCopy()
    {
        var bodies = new List<Turn>();
        foreach (var copy in new[] { true, false })
        {
            using var gateway = new Gateway(copy);
            // The copy disappears between two rounds; nothing of that may reach the main agent's prefix.
            gateway.Runtime.Respond = turn => turn.Number == 1 ? Tool("coding.read", new { path = "a.txt" }) : Text("Fertig.");
            await gateway.StartAsync();
            var parent = await gateway.RunAsync("SITZUNG-A");
            var proposal = await gateway.ProposalAsync(parent);
            gateway.Runtime.CopyLoaded = !copy;
            await gateway.AnswerAsync(proposal);
            await gateway.UntilAsync(parent, RunState.Completed);
            var turns = gateway.Runtime.Turns.ToArray();
            AssertExtends(turns[0], turns[1]);
            bodies.Add(turns[0]);
        }
        Assert.Equal(bodies[0].Tools, bodies[1].Tools);
        Assert.Equal(bodies[0].System, bodies[1].System);
        Assert.Contains("subagent", bodies[0].Tools);
    }

    [Fact]
    public async Task ChildrenOnTheCopyWorkOneAfterTheOtherInTheOrderOfTheirStartsWithTheSamePrefix()
    {
        using var gateway = new Gateway(copy: true);
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var first = gateway.Runtime.Hold("AUFTRAG-1");
        gateway.Runtime.Respond = turn => Text("BEFUND " + turn.Name);
        var receipts = new List<JsonElement>();
        for (var index = 1; index <= 5; index++) receipts.Add((await gateway.SpawnAsync(parent, "AUFTRAG-" + index)).Result);
        await gateway.Runtime.StartedAsync("AUFTRAG-1");

        Assert.All(receipts, static receipt => Assert.Equal("parallel", receipt.GetProperty("mode").GetString()));
        Assert.Equal([null, 1, 2, 3, 4], receipts.Select(static receipt => receipt.TryGetProperty("queuedBehind", out var ahead)
            && ahead.ValueKind == JsonValueKind.Number ? ahead.GetInt32() : (int?)null));
        var full = await gateway.SpawnAsync(parent, "AUFTRAG-6");
        Assert.Equal("subagent.queue_full", full.ErrorCode);
        Assert.Contains("subagent.wait", full.ErrorMessage);
        Assert.Equal(5, (await gateway.Repository.GetSubagentRunsAsync(parent)).Count);

        first.SetResult();
        foreach (var receipt in receipts)
            Assert.Equal("completed", (await gateway.WaitAsync(parent, receipt)).Result.GetProperty("status").GetString());
        var turns = gateway.Runtime.Turns.ToArray();
        Assert.Equal(["AUFTRAG-1", "AUFTRAG-2", "AUFTRAG-3", "AUFTRAG-4", "AUFTRAG-5"], turns.Select(static turn => turn.Name));
        Assert.All(turns, static turn => Assert.Equal(Copy, turn.Instance));
        Assert.All(turns, turn => Assert.Equal((turns[0].Tools, turns[0].System), (turn.Tools, turn.System)));
        Assert.Equal(1, gateway.Runtime.PeakOnCopy);
        // Each session is over before the next child is prepared, so nobody saves it.
        Assert.Equal(5, gateway.Runtime.Discarded.Count);
        Assert.Equal(Enumerable.Range(0, 10).Select(static index => index % 2 == 0 ? "prepare" : "discard"), gateway.Runtime.Sessions);
        // The line has room again.
        Assert.True((await gateway.SpawnAsync(parent, "AUFTRAG-7")).Succeeded);
    }

    [Theory]
    [InlineData("generating")]
    [InlineData("client")]
    [InlineData("preparing")]
    [InlineData("queued")]
    public async Task APausedSessionNeverKeepsTheCopyFromTheOtherSession(string phase)
    {
        using var gateway = new Gateway(copy: true);
        var held = gateway.Runtime.Hold("AUFTRAG-A");
        if (phase == "preparing") gateway.Runtime.HoldPreparation = true;
        gateway.Runtime.Respond = turn => turn.Name switch
        {
            "SITZUNG-A" => turn.Number switch { 1 => Spawn("AUFTRAG-A"), 2 when phase == "queued" => Spawn("AUFTRAG-Q"),
                _ when !turn.Body.Contains("BEFUND AUFTRAG-A") => WaitFor(turn, "AUFTRAG-A"), _ => Text("Fertig A.") },
            "SITZUNG-B" => turn.Number switch { 1 => Spawn("AUFTRAG-B"), 2 => WaitFor(turn, "AUFTRAG-B"), _ => Text("Fertig B.") },
            "AUFTRAG-A" when phase == "client" && turn.Number == 1 => Tool("coding.read", new { path = "a.txt" }),
            _ => Text("BEFUND " + turn.Name),
        };
        await gateway.StartAsync();
        var a = await gateway.RunAsync("SITZUNG-A");
        ToolProposal? pending = null;
        if (phase == "client")
        {
            held.SetResult();
            pending = await gateway.ProposalAsync(await gateway.ChildAsync(a, "AUFTRAG-A"));
        }
        else if (phase == "preparing") await gateway.Runtime.PreparationHeld.Task.WaitAsync(gateway.Token);
        else await gateway.Runtime.StartedAsync("AUFTRAG-A");
        await gateway.Runtime.StartedAsync("SITZUNG-A", phase == "queued" ? 3 : 2);

        // Only the preparation of the first child hangs.
        gateway.Runtime.HoldPreparation = false;
        await gateway.Repository.RequestPauseAsync(a);
        var b = await gateway.RunAsync("SITZUNG-B");
        // Text that is being written is finished first; everything else ends at once.
        if (phase is "generating" or "queued") held.SetResult();
        await gateway.UntilAsync(b, RunState.Completed);
        Assert.NotEqual(RunState.Completed, (await gateway.Repository.GetAsync(a))!.State);
        Assert.DoesNotContain(gateway.Runtime.Turns, static turn => turn.Name == "AUFTRAG-Q");

        if (phase == "preparing") held.SetResult();
        await gateway.ResumeAsync(a);
        if (pending is not null) await gateway.AnswerAsync(pending);
        await gateway.UntilAsync(a, RunState.Completed);
        Assert.All(await gateway.Repository.GetSubagentRunsAsync(a), static child => Assert.Equal(RunState.Completed, child.Snapshot.State));
        Assert.Equal(1, gateway.Runtime.PeakOnCopy);
        Assert.Equal(1, gateway.Runtime.PeakOnMain);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APauseReturnsFromASequentialStartAndTheChildIsAwaitedAgainLater(bool childWaitsForItsClient)
    {
        using var gateway = new Gateway(copy: false);
        var held = gateway.Runtime.Hold("AUFTRAG-A");
        gateway.Runtime.Respond = turn => turn.Name switch
        {
            "SITZUNG-A" => turn.Number == 1 ? Spawn("AUFTRAG-A")
                : turn.Body.Contains("BEFUND AUFTRAG-A") ? Text("Fertig A.") : WaitFor(turn, "AUFTRAG-A"),
            "SITZUNG-B" => turn.Number == 1 ? Spawn("AUFTRAG-B") : Text("Fertig B."),
            "AUFTRAG-A" when turn.Number == 1 => Tool("coding.read", new { path = "a.txt" }),
            _ => Text("BEFUND " + turn.Name),
        };
        await gateway.StartAsync();
        var a = await gateway.RunAsync("SITZUNG-A");
        await gateway.Runtime.StartedAsync("AUFTRAG-A");
        var child = await gateway.ChildAsync(a, "AUFTRAG-A");
        ToolProposal? proposal = null;
        if (childWaitsForItsClient)
        {
            held.SetResult();
            proposal = await gateway.ProposalAsync(child);
        }
        await gateway.PauseAsync(a);
        var b = await gateway.RunAsync("SITZUNG-B");
        // Its client answers during the pause: the child still does not work until its main agent waits again.
        if (proposal is not null) await gateway.AnswerAsync(proposal);
        // It still writes when its main agent leaves: it finishes the text, but its tool call waits as well.
        else held.SetResult();

        await gateway.UntilAsync(b, RunState.Completed);

        Assert.Equal(["SITZUNG-A", "AUFTRAG-A", "SITZUNG-B", "AUFTRAG-B", "SITZUNG-B"], gateway.Runtime.Turns.Select(static turn => turn.Name));
        Assert.Equal(childWaitsForItsClient, (await gateway.Repository.GetEventsAfterAsync(child, 0)).Any(static item => item.Type == RunEventTypes.ClientToolProposed));
        await gateway.ResumeAsync(a);
        if (proposal is null) await gateway.AnswerAsync(await gateway.ProposalAsync(child));
        await gateway.UntilAsync(a, RunState.Completed);
        Assert.Equal(["SITZUNG-A", "AUFTRAG-A", "SITZUNG-A"], gateway.Runtime.Turns.Skip(5).Select(static turn => turn.Name));
        var receipt = (await gateway.Repository.GetEventsAfterAsync(a, 0)).First(static item => item.Type == RunEventTypes.ServerToolCompleted).Data.GetProperty("result");
        Assert.Equal(("running", "sequential"), (receipt.GetProperty("status").GetString(), receipt.GetProperty("mode").GetString()));
        Assert.Equal(1, gateway.Runtime.PeakOnMain);
    }

    [Fact]
    public async Task APauseWhileTheResultsAreCollectedFreesTheRunQueueAndDeliversEachResultOnce()
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => turn.Name switch
        {
            "SITZUNG-A" => turn.Number switch { 1 => Spawn("AUFTRAG-1"), 2 => Spawn("AUFTRAG-2"), _ => Text("Antwort A.") },
            "AUFTRAG-2" when turn.Number == 1 => Tool("coding.read", new { path = "a.txt" }),
            "SITZUNG-B" => Text("Fertig B."),
            _ => Text("BEFUND " + turn.Name),
        };
        await gateway.StartAsync();
        var a = await gateway.RunAsync("SITZUNG-A");
        var proposal = await gateway.ProposalAsync(await gateway.ChildAsync(a, "AUFTRAG-2"));
        await gateway.Runtime.StartedAsync("SITZUNG-A", 3);
        await gateway.Repository.RequestPauseAsync(a);
        var b = await gateway.RunAsync("SITZUNG-B");
        await gateway.UntilAsync(b, RunState.Completed);
        Assert.Equal(RunState.WaitingForClient, (await gateway.Repository.GetAsync(a))!.State);

        await gateway.ResumeAsync(a);
        await gateway.AnswerAsync(proposal);
        await gateway.UntilAsync(a, RunState.Completed);

        var last = gateway.Runtime.Turns.Last(static turn => turn.Name == "SITZUNG-A");
        Assert.Single(Regex.Matches(last.Body, "BEFUND AUFTRAG-1"));
        Assert.Single(Regex.Matches(last.Body, "BEFUND AUFTRAG-2"));
        Assert.Equal(2, (await gateway.Repository.GetEventsAfterAsync(a, 0)).Count(static item => item.Type == SubagentToolNames.ResultConsumedEvent));
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData(null, false, false)]
    [InlineData("parallel", true, false)]
    [InlineData("parallel", false, false)]
    [InlineData("sequential", false, false)]
    [InlineData("sequential", true, false)]
    [InlineData("parallel", true, true)]
    [InlineData("sequential", false, true)]
    public async Task AGatewayRestartFinishesTheSameChildInEveryPhase(string? placement, bool copyLoaded, bool paused)
    {
        using var gateway = new Gateway(copyLoaded);
        gateway.Runtime.Respond = turn => turn.Child ? Text("BEFUND " + turn.Name)
            : turn.Body.Contains("BEFUND AUFTRAG-1") ? Text("Fertig.") : WaitFor(turn, "AUFTRAG-1");
        // What the previous gateway left behind: the main run inside its start call and the child in this phase.
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var call = new LmToolCall("start-call", SubagentToolNames.Spawn, JsonSerializer.SerializeToElement(new { task = "AUFTRAG-1" }));
        await gateway.Repository.SaveCheckpointAsync(parent, new([new("system", "Regeln"), new("user", "SITZUNG-A"), new("assistant", ToolCalls: [call])],
            1, 1, 0, 0, ActiveToolCalls: [call], ActiveCallRound: 1, SelectedModelId: Main, UseStableSubagentToolCatalog: true));
        var operation = RunProcessor.CreateServerToolOperationId(parent, "main", 1, 0, call.Id);
        var (agentId, sessionId) = SubagentSession.Identify(operation);
        var request = SubagentSession.CreateRequest(Request("SITZUNG-A"), "AUFTRAG-1", SubagentAccess.Read, parent, agentId, sessionId, Main, operation);
        if (placement is not null)
            request = request with { Subagent = request.Subagent! with { Placement = placement, GpuIndex = placement == "parallel" ? 1 : 0,
                RuntimeInstanceId = placement == "parallel" ? Copy : Main } };
        var child = await gateway.Repository.CreateSubagentAsync(request,
            SubagentSession.CreateCheckpoint(request, new(Main, "general", 32768), new AgentToolCatalog()), operation);
        await gateway.Repository.UpdateStateAsync(parent, RunState.Running);
        await gateway.Repository.UpdateStateAsync(child.RunId, placement is null ? RunState.Queued : RunState.Running);
        if (paused) await gateway.Repository.RequestPauseAsync(parent);

        await gateway.StartAsync();
        if (paused)
        {
            await gateway.UntilAsync(parent, RunState.WaitingForClient);
            Assert.Empty(gateway.Runtime.Turns);
            await gateway.ResumeAsync(parent);
        }
        await gateway.UntilAsync(parent, RunState.Completed);

        var stored = Assert.Single(await gateway.Repository.GetSubagentRunsAsync(parent));
        Assert.Equal((child.RunId, RunState.Completed), (stored.Snapshot.RunId, stored.Snapshot.State));
        Assert.Equal(copyLoaded ? "parallel" : "sequential", stored.Request.Subagent!.Placement);
        Assert.Equal(copyLoaded ? Copy : Main, Assert.Single(gateway.Runtime.Turns, static turn => turn.Child).Instance);
        Assert.Single(await gateway.Repository.GetEventsAfterAsync(parent, 0), static item => item.Type == SubagentToolNames.ResultConsumedEvent);
        // A child that stays on its instance is not prepared again; its first turn restores its snapshot.
        Assert.Equal(placement == stored.Request.Subagent.Placement ? 0 : 1, gateway.Runtime.Sessions.Count(static item => item == "prepare"));
    }

    [Theory]
    [InlineData("slot")]
    [InlineData("generating")]
    [InlineData("preparing")]
    [InlineData("client")]
    [InlineData("paused")]
    public async Task CancellationInEveryPhaseFreesTheCopyForTheNextSession(string phase)
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => turn.Name == "AUFTRAG-A" && phase is "client" or "paused"
            ? Tool("coding.read", new { path = "a.txt" }) : Text("BEFUND " + turn.Name);
        var a = await gateway.ParentAsync("SITZUNG-A");
        var b = await gateway.ParentAsync("SITZUNG-B");
        TaskCompletionSource? first = null;
        if (phase == "slot")
        {
            first = gateway.Runtime.Hold("AUFTRAG-0");
            _ = await gateway.SpawnAsync(b, "AUFTRAG-0", "SITZUNG-B");
            await gateway.Runtime.StartedAsync("AUFTRAG-0");
        }
        if (phase == "generating") _ = gateway.Runtime.Hold("AUFTRAG-A");
        gateway.Runtime.HoldPreparation = phase == "preparing";
        var child = (await gateway.SpawnAsync(a, "AUFTRAG-A")).Result.GetProperty("runId").GetString()!;
        if (phase == "generating") await gateway.Runtime.StartedAsync("AUFTRAG-A");
        if (phase == "preparing") await gateway.Runtime.PreparationHeld.Task.WaitAsync(gateway.Token);
        if (phase is "client" or "paused") _ = await gateway.ProposalAsync(child);
        if (phase == "paused") await gateway.Repository.RequestPauseAsync(a);

        await gateway.Repository.CancelAsync(a);
        _ = gateway.Processor.Cancel(a);
        await gateway.Processor.CancelSubagentsForTerminalParentAsync(a).WaitAsync(gateway.Token);

        Assert.Equal(RunState.Cancelled, (await gateway.Repository.GetAsync(child))!.State);
        // The runner reports the end by itself when it saw the cancellation first.
        await gateway.EventAsync(a, RunEventTypes.SubagentCompleted);
        // A stopped child keeps its snapshot for resumeRunId.
        Assert.Empty(gateway.Runtime.Discarded);
        gateway.Runtime.HoldPreparation = false;
        first?.SetResult();
        var next = await gateway.SpawnAsync(b, "AUFTRAG-B", "SITZUNG-B");
        Assert.Equal("completed", (await gateway.WaitAsync(b, next.Result, "SITZUNG-B")).Result.GetProperty("status").GetString());
        Assert.Null(gateway.Scheduler.ActiveLease);
        Assert.Equal(0, gateway.Scheduler.QueueLength);
        Assert.Single(await gateway.Repository.GetEventsAfterAsync(a, 0), static item => item.Type == RunEventTypes.SubagentCompleted);
        if (phase == "slot") Assert.DoesNotContain(gateway.Runtime.Turns, static turn => turn.Name == "AUFTRAG-A");
    }

    [Fact]
    public async Task AChildWhoseCopyDisappearsContinuesOnTheMainInstanceOnlyWhileTheMainAgentWaits()
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => turn.Number == 1 ? Tool("coding.read", new { path = "a.txt" }) : Text("BEFUND " + turn.Name);
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var started = await gateway.SpawnAsync(parent, "AUFTRAG-1");
        var queued = await gateway.SpawnAsync(parent, "AUFTRAG-2");
        var proposal = await gateway.ProposalAsync(started.Result.GetProperty("runId").GetString()!);
        gateway.Runtime.CopyLoaded = false;
        await gateway.AnswerAsync(proposal);
        await Task.Delay(2500);
        // Nobody waits: neither the working child nor the queued one touches the main agent's instance.
        Assert.Single(gateway.Runtime.Turns);

        // The queued one first: the other child has left the slot and does not stand in its way.
        var waiting = gateway.WaitAsync(parent, queued.Result);
        await gateway.AnswerAsync(await gateway.ProposalAsync(queued.Result.GetProperty("runId").GetString()!));
        var second = (await waiting).Result;
        var first = (await gateway.WaitAsync(parent, started.Result)).Result;

        Assert.Equal(("completed", "sequential"), (first.GetProperty("status").GetString(), first.GetProperty("mode").GetString()));
        Assert.Equal(("completed", "sequential"), (second.GetProperty("status").GetString(), second.GetProperty("mode").GetString()));
        Assert.Equal([(Copy, "AUFTRAG-1"), (Main, "AUFTRAG-2"), (Main, "AUFTRAG-2"), (Main, "AUFTRAG-1")],
            gateway.Runtime.Turns.Select(static turn => (turn.Instance, turn.Name)));
        var modes = (await gateway.Repository.GetEventsAfterAsync(parent, 0)).Where(item => item.Type == RunEventTypes.SubagentUpdated
            && item.Data.GetProperty("runId").GetString() == started.Result.GetProperty("runId").GetString()).Select(static item => item.Data.GetProperty("mode").GetString());
        Assert.Equal(["parallel", "waiting", "sequential"], modes);
    }

    [Fact]
    public async Task AQueuedChildLeavesTheLineOfALostCopyAlthoughItsOwnerStillWaitsForTheClient()
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => turn.Name == "AUFTRAG-1" && turn.Number == 1
            ? Tool("coding.read", new { path = "a.txt" }) : Text("BEFUND " + turn.Name);
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var owner = await gateway.SpawnAsync(parent, "AUFTRAG-1");
        var queued = await gateway.SpawnAsync(parent, "AUFTRAG-2");
        var proposal = await gateway.ProposalAsync(owner.Result.GetProperty("runId").GetString()!);
        gateway.Runtime.CopyLoaded = false;

        // Nobody has answered the first child yet.
        var second = (await gateway.WaitAsync(parent, queued.Result)).Result;

        Assert.Equal(("completed", "sequential"), (second.GetProperty("status").GetString(), second.GetProperty("mode").GetString()));
        await gateway.AnswerAsync(proposal);
        Assert.Equal("completed", (await gateway.WaitAsync(parent, owner.Result)).Result.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AChildThatLostItsPlaceIsShownAsWaitingUntilItWorksAgain()
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => turn.Number == 1 ? Tool("coding.read", new { path = "a.txt" }) : Text("BEFUND " + turn.Name);
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var started = await gateway.SpawnAsync(parent, "AUFTRAG-1");
        var child = started.Result.GetProperty("runId").GetString()!;
        var proposal = await gateway.ProposalAsync(child);
        gateway.Runtime.CopyLoaded = false;
        await gateway.AnswerAsync(proposal);
        while (await LastModeAsync() != "waiting") await Task.Delay(20, gateway.Token);
        // Only the display changes; its place is decided again.
        Assert.Equal("parallel", (await gateway.Repository.GetRequestAsync(child))!.Subagent!.Placement);
        gateway.Runtime.CopyLoaded = true;
        Assert.Equal("completed", (await gateway.WaitAsync(parent, started.Result)).Result.GetProperty("status").GetString());
        Assert.Equal("parallel", await LastModeAsync());

        async Task<string?> LastModeAsync() => (await gateway.Repository.GetEventsAfterAsync(parent, 0))
            .Last(static item => item.Type == RunEventTypes.SubagentUpdated).Data.GetProperty("mode").GetString();
    }

    [Fact]
    public async Task ASubagentStartedWhileAnImageIsDrawnQueuesBehindItInsteadOfStoppingTheMainAgent()
    {
        using var gateway = new Gateway(copy: false);
        gateway.Runtime.ImageDrawing = true;
        var parent = await gateway.ParentAsync("SITZUNG-A");

        // The call returns at once: the main agent goes on although no copy can be loaded right now.
        var receipt = await gateway.SpawnAsync(parent, "AUFTRAG-1");
        Assert.Equal("started", receipt.Result.GetProperty("status").GetString());
        await Task.Delay(700, gateway.Token);
        Assert.Empty(gateway.Runtime.Turns);

        gateway.Runtime.CopyLoaded = true;
        gateway.Runtime.ImageDrawing = false;
        await gateway.UntilAsync(await gateway.ChildAsync(parent, "AUFTRAG-1"), RunState.Completed);
        Assert.All(gateway.Runtime.Turns, static turn => Assert.Equal(Copy, turn.Instance));
    }

    [Fact]
    public async Task AnUnansweredStatusRequestDoesNotMoveAChildToTheMainInstance()
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => Text("BEFUND " + turn.Name);
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var held = gateway.Runtime.Hold("AUFTRAG-1");
        _ = await gateway.SpawnAsync(parent, "AUFTRAG-1");
        var queued = await gateway.SpawnAsync(parent, "AUFTRAG-2");
        await gateway.Runtime.StartedAsync("AUFTRAG-1");
        var waiting = gateway.WaitAsync(parent, queued.Result);
        gateway.Runtime.LostStatusRequests = 2;
        held.SetResult();

        Assert.Equal("parallel", (await waiting).Result.GetProperty("mode").GetString());
        Assert.True(gateway.Runtime.LostStatusRequests <= 0);
        // Not even for a moment.
        Assert.All((await gateway.Repository.GetEventsAfterAsync(parent, 0)).Where(static item => item.Type == RunEventTypes.SubagentUpdated),
            static item => Assert.Equal("parallel", item.Data.GetProperty("mode").GetString()));
        Assert.All(gateway.Runtime.Turns, static turn => Assert.Equal(Copy, turn.Instance));
    }

    [Fact]
    public async Task APausedChildSavesItsSessionBeforeItGivesUpTheCopy()
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => turn.Number == 1 ? Tool("coding.read", new { path = "a.txt" }) : Text("BEFUND " + turn.Name);
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var started = await gateway.SpawnAsync(parent, "AUFTRAG-1");
        var proposal = await gateway.ProposalAsync(started.Result.GetProperty("runId").GetString()!);
        Assert.Empty(gateway.Runtime.Flushed);

        await gateway.Repository.RequestPauseAsync(parent);
        while (gateway.Runtime.Flushed.IsEmpty) await Task.Delay(20, gateway.Token);
        // Its runner looks again every half second, but there is nothing left to save.
        await Task.Delay(1200, gateway.Token);
        Assert.Equal([Copy], gateway.Runtime.Flushed);

        _ = await gateway.Repository.ResumeAsync(parent);
        await gateway.AnswerAsync(proposal);
        Assert.Equal("completed", (await gateway.WaitAsync(parent, started.Result)).Result.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AResultWhoseDeliveryWasNotNotedBeforeARestartIsNotCollectedAgain()
    {
        using var gateway = new Gateway(copy: false);
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var children = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var task in new[] { "AUFTRAG-1", "AUFTRAG-2" })
        {
            var (agentId, sessionId) = SubagentSession.Identify(task);
            var request = SubagentSession.CreateRequest(Request("SITZUNG-A"), task, SubagentAccess.Read, parent, agentId, sessionId, Main, task);
            children[task] = (await gateway.Repository.CreateSubagentAsync(request,
                SubagentSession.CreateCheckpoint(request, Selection, new AgentToolCatalog()), task)).RunId;
            await gateway.Repository.UpdateStateAsync(children[task], RunState.Completed);
        }
        // A pause ended the collection while the second child still worked; then the gateway stopped.
        var collected = SubagentToolNames.ResultContextMarker + "Ergebnisse:\n" + JsonSerializer.Serialize(new object[]
        {
            new { status = "completed", runId = children["AUFTRAG-1"], result = "BEFUND AUFTRAG-1", isRunning = false },
            new { status = "running", runId = children["AUFTRAG-2"], isRunning = true },
        });
        await gateway.Repository.SaveCheckpointAsync(parent, new([new("system", "Regeln"), new("user", "SITZUNG-A"), new("user", collected)],
            1, 0, 0, 0, SelectedModelId: Main));
        gateway.Runtime.Respond = static _ => Text("Fertig.");

        await gateway.StartAsync();
        await gateway.UntilAsync(parent, RunState.Completed);

        var turns = gateway.Runtime.Turns.ToArray();
        Assert.Equal(2, turns.Length);
        var added = string.Join("\n", turns[1].Messages.Skip(turns[0].Messages.Length));
        Assert.Contains(children["AUFTRAG-2"], added);
        Assert.DoesNotContain(children["AUFTRAG-1"], added);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("./")]
    [InlineData("src/..")]
    [InlineData("C:\\subagent-fixture")]
    public async Task NamingTheProjectFolderIsAResetOfEverything(string path)
    {
        using var gateway = new Gateway(copy: true);
        var held = gateway.Runtime.Hold("AUFTRAG-1", 2);
        gateway.Runtime.Respond = turn => turn.Name switch
        {
            "AUFTRAG-1" => turn.Number == 1 ? Tool("coding.undo", new { path }) : Text("BEFUND AUFTRAG-1"),
            _ => turn.Number switch { 1 => Spawn("AUFTRAG-1", "edit"), 2 => Tool("coding.undo", new { path }), 3 => WaitFor(turn, "AUFTRAG-1"), _ => Text("Fertig.") },
        };
        await gateway.StartAsync();
        var parent = await gateway.RunAsync("SITZUNG-A");
        // The child has not claimed any file.
        await gateway.Runtime.StartedAsync("SITZUNG-A", 3);
        held.SetResult();
        await gateway.UntilAsync(parent, RunState.Completed);

        foreach (var runId in new[] { parent, await gateway.ChildAsync(parent, "AUFTRAG-1") })
        {
            var events = await gateway.Repository.GetEventsAfterAsync(runId, 0);
            Assert.DoesNotContain(events, static item => item.Type == RunEventTypes.ClientToolProposed);
            Assert.Single(events, static item => item.Type == RunEventTypes.ModelGeneration
                && item.Data.TryGetProperty("failureKind", out var kind) && kind.GetString() == SubagentWriteConflictException.ErrorCode);
        }
    }

    [Fact]
    public async Task AModelSwitchWaitsForTheWorkingChildAndCancelsOneThatHasNotStarted()
    {
        using var gateway = new Gateway(copy: true);
        var held = gateway.Runtime.Hold("AUFTRAG-1");
        var again = gateway.Runtime.Hold("SITZUNG-A", 3);
        gateway.Runtime.Respond = turn => turn.Name == "SITZUNG-A"
            ? turn.Number switch { 1 => Spawn("AUFTRAG-1"), 2 => Spawn("AUFTRAG-2"), 3 => Tool("coding.read", new { path = "a.txt" }), _ => Text("Fertig.") }
            : Text("BEFUND " + turn.Name);
        await gateway.StartAsync();
        var parent = await gateway.RunAsync("SITZUNG-A");
        await gateway.Runtime.StartedAsync("AUFTRAG-1");
        await gateway.Runtime.StartedAsync("SITZUNG-A", 3);
        await gateway.Repository.RequestModelSelectionAsync(parent, new("SITZUNG-A", Other));
        again.SetResult();
        await gateway.AnswerAsync(await gateway.ProposalAsync(parent));
        await gateway.UntilAsync(await gateway.ChildAsync(parent, "AUFTRAG-2"), RunState.Cancelled);
        Assert.DoesNotContain(gateway.Runtime.Turns, static turn => turn.Instance == Other);
        held.SetResult();
        await gateway.UntilAsync(parent, RunState.Completed);

        Assert.DoesNotContain(gateway.Runtime.Turns, static turn => turn.Name == "AUFTRAG-2");
        var children = await gateway.Repository.GetSubagentRunsAsync(parent);
        Assert.Equal([(RunState.Completed, null), (RunState.Cancelled, RunProcessor.SubagentModelSwitchCode)],
            children.Select(static child => (child.Snapshot.State, child.Snapshot.ErrorCode)));
        var last = gateway.Runtime.Turns.Last();
        Assert.Equal(Other, last.Instance);
        Assert.Contains("BEFUND AUFTRAG-1", last.Body);
        Assert.Contains("wegen des Modellwechsels nicht gestartet", last.Body);
    }

    [Fact]
    public async Task AFileOfAnEditingChildIsRefusedToTheMainAgentUntilTheChildEnds()
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => turn.Name switch
        {
            "AUFTRAG-1" => turn.Number == 1 ? Tool("coding.write", new { path = "src/a.txt", content = "Kind" }) : Text("BEFUND AUFTRAG-1"),
            _ => turn.Number switch
            {
                1 => Spawn("AUFTRAG-1", "edit"),
                2 => Tool("coding.read", new { path = "warten.txt" }),
                3 => Tool("coding.edit", new { path = "C:\\subagent-fixture\\SRC\\.\\A.txt", oldText = "a", newText = "b" }),
                4 => Tool("coding.undo", new { }),
                5 => Tool("coding.undo", new { path = "src" }),
                6 => Tool("coding.read", new { path = "src/a.txt" }),
                7 => WaitFor(turn, "AUFTRAG-1"),
                8 => Tool("coding.edit", new { path = "C:\\subagent-fixture\\SRC\\.\\A.txt", oldText = "a", newText = "b" }),
                _ => Text("Fertig."),
            },
        };
        await gateway.StartAsync();
        var parent = await gateway.RunAsync("SITZUNG-A");
        var childRunId = await gateway.ChildAsync(parent, "AUFTRAG-1");
        var write = await gateway.ProposalAsync(childRunId);
        await gateway.AnswerAsync(await gateway.ProposalAsync(parent));
        var read = await gateway.ProposalAsync(parent, 2);
        // Editing, resetting everything and resetting its folder were refused; reading the same file was not.
        Assert.Equal((ClientToolNames.CodingRead, "src/a.txt"), (read.Name, read.Arguments.GetProperty("path").GetString()));
        await gateway.AnswerAsync(read);
        await gateway.AnswerAsync(write);
        var edit = await gateway.ProposalAsync(parent, 3);
        Assert.Equal(ClientToolNames.CodingEdit, edit.Name);
        await gateway.AnswerAsync(edit);
        await gateway.UntilAsync(parent, RunState.Completed);

        var refusals = (await gateway.Repository.GetEventsAfterAsync(parent, 0)).Where(static item => item.Type == RunEventTypes.ModelGeneration
            && item.Data.TryGetProperty("failureKind", out var kind) && kind.GetString() == SubagentWriteConflictException.ErrorCode).ToArray();
        Assert.Equal(3, refusals.Length);
        Assert.All(refusals, item => Assert.Contains(childRunId, item.Data.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task AnAgentDrawsOnItsOwnGpuWhileTheOtherOneWorks()
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => turn.Name == "AUFTRAG-1"
            ? turn.Number == 1 ? Tool("image.generate", new { prompt = "Ein Fuchs", name = "fuchs" }) : Text("BEFUND AUFTRAG-1")
            : turn.Number switch
            {
                1 => Spawn("AUFTRAG-1", "edit"),
                2 => Tool("coding.read", new { path = "warten.txt" }),
                3 => Tool("image.generate", new { prompt = "Ein Luchs", name = "luchs" }),
                4 => WaitFor(turn, "AUFTRAG-1"),
                _ => Text("Fertig."),
            };
        var drawing = gateway.Runtime.HoldDrawing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await gateway.StartAsync();
        var parent = await gateway.RunAsync("SITZUNG-A", Request("SITZUNG-A") with { AllowedServerTools = ["image.generate"] });
        var child = await gateway.ChildAsync(parent, "AUFTRAG-1");
        await gateway.Runtime.DrawingStarted.Task.WaitAsync(gateway.Token);
        await gateway.AnswerAsync(await gateway.ProposalAsync(parent));
        // The main agent has worked on beside the drawing; its own images wait for that one, and its model stays meanwhile.
        await gateway.EventAsync(parent, RunEventTypes.ServerToolProgress);
        Assert.Equal([(1, "Ein Fuchs", true, false)], gateway.Runtime.Drawings);
        drawing.SetResult();
        await gateway.UntilAsync(parent, RunState.Completed);

        Assert.Equal([(1, "Ein Fuchs", true, false), (0, "Ein Luchs", false, true)], gateway.Runtime.Drawings);
        Assert.All(gateway.Runtime.Turns, static turn => Assert.Equal(turn.Child ? Copy : Main, turn.Instance));
        Assert.Equal([Copy, Main], gateway.Runtime.Flushed);
        foreach (var (runId, name) in new[] { (child, "fuchs"), (parent, "luchs") })
        {
            var turns = gateway.Runtime.Turns.Where(turn => turn.Child == (runId == child)).ToArray();
            AssertExtends(turns[^2], turns[^1]);
            var artifact = Assert.Single(await gateway.Repository.GetEventsAfterAsync(runId, 0), static item => item.Type == RunEventTypes.ArtifactCreated);
            Assert.Contains("assets/images/" + name, artifact.Data.GetRawText(), StringComparison.Ordinal);
        }
        Assert.Single(await gateway.Repository.GetSubagentRunsAsync(parent));
    }

    [Fact]
    public async Task AChildOnTheSharedModelDrawsWhileItsMainAgentWaitsAndBothGoOn()
    {
        using var gateway = new Gateway(copy: false);
        gateway.Runtime.Respond = turn => turn.Name == "AUFTRAG-1"
            ? turn.Number == 1 ? Tool("image.generate", new { prompt = "Ein Fuchs", name = "fuchs" }) : Text("BEFUND AUFTRAG-1")
            : turn.Number == 1 ? Spawn("AUFTRAG-1", "edit") : Text("Fertig.");
        await gateway.StartAsync();
        var parent = await gateway.RunAsync("SITZUNG-A", Request("SITZUNG-A") with { AllowedServerTools = ["image.generate"] });
        await gateway.UntilAsync(parent, RunState.Completed);

        Assert.Equal([(0, "Ein Fuchs", false, false)], gateway.Runtime.Drawings);
        var turns = gateway.Runtime.Turns.ToArray();
        Assert.Equal(["SITZUNG-A", "AUFTRAG-1", "AUFTRAG-1", "SITZUNG-A"], turns.Select(static turn => turn.Name));
        Assert.All(turns, static turn => Assert.Equal(Main, turn.Instance));
        Assert.Contains("BEFUND AUFTRAG-1", turns[^1].Body);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyOneAgentUsesTheComputerAndTheOtherOneIsToldWhy(bool childFirst)
    {
        using var gateway = new Gateway(copy: true);
        gateway.Runtime.Respond = turn => (turn.Name, turn.Number) switch
        {
            ("AUFTRAG-1", 1) => Tool(ComputerUseTools.Observe, new { }),
            ("AUFTRAG-1", _) => Text("BEFUND AUFTRAG-1"),
            (_, 1) => Spawn("AUFTRAG-1", "edit"),
            (_, 2) => childFirst ? Tool("coding.read", new { path = "warten.txt" }) : Tool(ComputerUseTools.Observe, new { }),
            (_, 3) => childFirst ? Tool(ComputerUseTools.Observe, new { }) : WaitFor(turn, "AUFTRAG-1"),
            (_, 4) when childFirst => WaitFor(turn, "AUFTRAG-1"),
            (_, 5) => Tool(ComputerUseTools.Observe, new { }),
            _ => Text("Fertig."),
        };
        var held = childFirst ? null : gateway.Runtime.Hold("AUFTRAG-1");
        await gateway.StartAsync();
        var parent = await gateway.RunAsync("SITZUNG-A", ComputerRequest() with { ClientCapabilities = ["workspace", "coding", "subagents"] });
        var child = await gateway.ChildAsync(parent, "AUFTRAG-1");
        var refused = childFirst ? parent : child;
        // The first agent has the computer from its call on, and between its steps as well.
        var step = await gateway.ProposalAsync(childFirst ? child : parent);
        if (childFirst) await gateway.AnswerAsync(await gateway.ProposalAsync(parent));
        else held!.SetResult();
        RunEvent[] events = [], failures = [];
        while (failures.Length == 0)
        {
            await Task.Delay(20, gateway.Token);
            events = [.. await gateway.Repository.GetEventsAfterAsync(refused, 0)];
            failures = [.. events.Where(static item => item.Type == RunEventTypes.ServerToolCompleted
                && item.Data.GetProperty("tool").GetString() == ComputerUseTools.Observe)];
        }

        // A failed step with its reason, and nothing has reached the app.
        var failure = Assert.Single(failures).Data;
        Assert.Equal((false, ComputerUseTools.InUseErrorCode), (failure.GetProperty("success").GetBoolean(),
            failure.GetProperty("result").GetProperty("errorCode").GetString()));
        var message = failure.GetProperty("result").GetProperty("error").GetString()!;
        Assert.StartsWith("Computer-Use wird gerade von " + (childFirst ? "Subagent" : "dem Hauptagenten"), message, StringComparison.Ordinal);
        Assert.Contains(childFirst ? "subagent.wait" : "versuche es danach erneut", message, StringComparison.Ordinal);
        Assert.DoesNotContain(events, static item => item.Type == RunEventTypes.ClientToolProposed
            && item.Data.GetProperty("name").GetString() == ComputerUseTools.Observe);

        await gateway.AnswerAsync(step);
        // The end of the first agent gives the computer back.
        if (childFirst) await gateway.AnswerAsync(await gateway.ProposalAsync(parent, 2));
        await gateway.UntilAsync(parent, RunState.Completed);
        Assert.Contains(gateway.Runtime.Turns, turn => turn.Child != childFirst && turn.Body.Contains("Computer-Use wird gerade von", StringComparison.Ordinal));
    }

    /// <summary>A run that was stored by an earlier version, with the separate agents for Computer-Use and images.</summary>
    [Theory]
    [InlineData(FormerAgents.ComputerUse)]
    [InlineData(FormerAgents.Image)]
    public async Task AFormerAgentEndsAndTheCallerLearnsThatItHasTheToolsItself(string agent)
    {
        using var gateway = new Gateway(copy: true);
        var parent = await gateway.ParentAsync("SITZUNG-A");
        var stored = await gateway.Repository.CreateSubagentAsync(Request("ALT") with { Subagent = new(parent, "former", "AUFTRAG-1", "SITZUNG-A",
            Specialization: agent) }, new([new("system", "Regeln"), new("user", "AUFTRAG-1")], 1, 0, 0, 0, SelectedModelId: Main), "former-operation");

        var result = await gateway.WaitAsync(parent, JsonSerializer.SerializeToElement(new { runId = stored.RunId }));
        var again = await gateway.Processor.ExecuteSubagentToolAsync(SubagentToolNames.Spawn, JsonSerializer.SerializeToElement(new
            { task = "AUFTRAG-1", resumeRunId = stored.RunId }), parent, "resume", Request("SITZUNG-A"), Selection, gateway.Token);

        Assert.Equal((RunState.Cancelled, RunProcessor.FormerAgentCode), await gateway.Repository.GetAsync(stored.RunId) is { } ended
            ? (ended.State, ended.ErrorCode) : default);
        Assert.Contains("rufst du jetzt selbst auf", result.Result.GetProperty("instruction").GetString(), StringComparison.Ordinal);
        Assert.Equal(RunProcessor.FormerAgentCode, again.ErrorCode);
        Assert.Empty(gateway.Runtime.Turns);
    }

    [Fact]
    public void ResultsOfOneTurnStayTogetherBeforeThePictureOfTheFirst()
    {
        List<LmChatMessage> messages = [new("user", "Auftrag"), new("assistant", ToolCalls: [new("a", "computer.observe", default), new("b", "coding.read", default)])];
        RunProcessor.AddToolResult(messages, new("tool", "1", ToolCallId: "a"));
        messages.Add(new("user", "Bild"));
        RunProcessor.AddToolResult(messages, new("tool", "2", ToolCallId: "b"));
        Assert.Equal(["Auftrag", null, "1", "2", "Bild"], messages.Select(static message => message.Content));
    }

    [Theory]
    [InlineData("C:\\Work", "src/A.txt", "c:/work/SRC/./b/../a.TXT", true)]
    [InlineData("C:\\Work\\", "a.txt", "\\\\?\\C:\\work\\a.txt", true)]
    [InlineData("C:\\Work", "a.txt. ", "a.txt", true)]
    [InlineData("C:\\Work", "größe.txt", "GRÖßE.txt", true)]
    [InlineData("C:\\Work", "..\\other\\a.txt", "C:\\other\\a.txt", true)]
    [InlineData("C:\\Work", "a.txt", "b/a.txt", false)]
    [InlineData("C:\\Work", "D:\\a.txt", "C:\\a.txt", false)]
    public void OneFileHasOneClaimHoweverItIsNamed(string workspace, string first, string second, bool same) =>
        Assert.Equal(same, SubagentCoordinator.NormalizePath(workspace, first) == SubagentCoordinator.NormalizePath(workspace, second));

    [Fact]
    public void ClaimsBelongToOneMainRunAndEndWithTheirChild()
    {
        var subagents = new SubagentCoordinator();
        Assert.Null(subagents.ClaimWrite("main", "C:/A/B", "child-1"));
        Assert.Null(subagents.ClaimWrite("main", "C:/A/B", "child-1"));
        Assert.Equal("child-1", subagents.ClaimWrite("main", "C:/A/B", "child-2"));
        Assert.Equal("child-1", subagents.WriterOf("main", "C:/A/B", "main"));
        Assert.Null(subagents.WriterOf("main", "C:/A/B", "child-1"));
        Assert.Equal("child-1", subagents.WriterWithin("main", "C:/A", "main"));
        Assert.Null(subagents.WriterWithin("main", "C:/A/B2", "main"));
        Assert.Null(subagents.WriterOf("other", "C:/A/B", "other"));
        subagents.Forget("child-1");
        Assert.Null(subagents.ClaimWrite("main", "C:/A/B", "child-2"));
    }

    [Fact]
    public void AChildEitherStartsOrIsGivenUp()
    {
        var subagents = new SubagentCoordinator();
        Assert.True(subagents.TryStart("started"));
        Assert.False(subagents.TryAbandon("started"));
        Assert.True(subagents.TryAbandon("waiting"));
        Assert.False(subagents.TryStart("waiting"));
    }

    private static ModelSelection Selection => new(Main, "general", 32768);

    private static RunRequest Request(string session) => new(MissumAiProtocol.Version, RunMode.General, [new("user", [new("text", Text: session)])],
        ClientCapabilities: ["workspace", "coding", "subagents"], AllowedServerTools: [], PreferredGeneralModelId: Main,
        SessionId: session, WorkspacePath: "C:\\subagent-fixture");

    private static RunRequest ComputerRequest()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false });
        return Request("SITZUNG-A") with { ClientCapabilities = ["workspace"], ClientTools =
            [new("computer.observe", "Observe", ToolRiskClass.ReadOnly, schema, 300, 10000), new("computer.act", "Act", ToolRiskClass.LocalMutation, schema, 300, 10000)] };
    }

    private static void AssertExtends(Turn earlier, Turn later)
    {
        Assert.Equal(earlier.Tools, later.Tools);
        Assert.Equal(earlier.Messages, later.Messages.Take(earlier.Messages.Length));
    }

    private static Reply Text(string content) => new(new { content }, "stop");
    private static Reply Spawn(string task, string access = "read") => Tool(SubagentToolNames.Spawn, new { task, access });
    private static Reply WaitFor(Turn turn, string task) => Tool(SubagentToolNames.Wait, new { runId = FixtureRuntime.RunIdOf(turn, task) });
    private static Reply Tool(string name, object arguments) => new(new { tool_calls = new[]
    {
        new { index = 0, id = Guid.NewGuid().ToString("N"), type = "function",
            function = new { name = ModelRuntimeClient.ToTransportToolName(name), arguments = JsonSerializer.Serialize(arguments) } },
    } }, "tool_calls");

    private sealed record Reply(object Delta, string Finish);

    private sealed record Turn(string Instance, bool Child, string Name, int Number, string Tools, string System,
        string[] Messages, string Body);

    /// <summary>The gateway around the fixture runtime. Runs go through its real queue once it is started.</summary>
    private sealed class Gateway : IDisposable
    {
        private readonly TestServerContext _context = new();
        private readonly HttpClient _http;
        private readonly HttpClient _workerHttp;
        private readonly ModelRuntimeClient _client;
        private readonly ServiceProvider _services;
        private readonly CancellationTokenSource _deadline = new(HangGuard.Limit);
        private bool _started;

        internal Gateway(bool copy)
        {
            Runtime = new() { CopyLoaded = copy };
            _http = new HttpClient(Runtime, disposeHandler: false);
            _workerHttp = new HttpClient(Runtime, disposeHandler: false);
            _client = new ModelRuntimeClient(_http, _context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMissumAiServerServices(_context.Options, includeHostedServices: false);
            services.AddSingleton(_context.Database);
            services.AddSingleton(_client);
            services.AddSingleton(new WorkerApiClient(_workerHttp, _context.WrappedOptions));
            _services = services.BuildServiceProvider();
            Runtime.Token = Token;
        }

        internal FixtureRuntime Runtime { get; }
        internal CancellationToken Token => _deadline.Token;
        internal RunRepository Repository => _services.GetRequiredService<RunRepository>();
        internal RunProcessor Processor => _services.GetRequiredService<RunProcessor>();
        internal GpuLeaseScheduler Scheduler => _services.GetRequiredService<GpuLeaseScheduler>();
        /// <summary>How often a chat or subagent took over rules and tools that differ from its stored ones.</summary>
        internal int RenewedPrompts => _services.GetRequiredService<ServerRuntimeState>().GetLogs()
            .Count(static entry => entry.EventId == "session.prompt.renewed");

        internal async Task StartAsync()
        {
            _started = true;
            await Processor.StartAsync(Token);
        }

        /// <summary>A main run without a turn of its own; the test calls its tools.</summary>
        internal async Task<string> ParentAsync(string session) => (await Repository.CreateAsync(Request(session), null)).Snapshot.RunId;

        internal async Task<string> RunAsync(string session, RunRequest? request = null)
        {
            var runId = request is null ? await ParentAsync(session) : (await Repository.CreateAsync(request, null)).Snapshot.RunId;
            await _services.GetRequiredService<RunWorkChannel>().EnqueueAsync(runId, Token);
            return runId;
        }

        /// <summary>
        /// Pauses a main run and waits until it has left the run queue. It notices the pause only at its next look, so
        /// what a child does right after the request may still happen before or after that.
        /// </summary>
        internal async Task PauseAsync(string runId)
        {
            while ((await Repository.RequestPauseAsync(runId)).State != "paused") await StepAsync(runId + " is not paused");
        }

        internal async Task ResumeAsync(string runId)
        {
            if ((await Repository.ResumeAsync(runId, Token)).Enqueue)
                await _services.GetRequiredService<RunWorkChannel>().EnqueueAsync(runId, Token);
        }

        internal Task<AgentToolExecutionResult> SpawnAsync(string parent, string task, string session = "SITZUNG-A") =>
            Processor.ExecuteSubagentToolAsync(SubagentToolNames.Spawn, JsonSerializer.SerializeToElement(new { task }), parent,
                "operation-" + task, Request(session), Selection, Token);

        internal Task<AgentToolExecutionResult> WaitAsync(string parent, JsonElement receipt, string session = "SITZUNG-A") =>
            Processor.ExecuteSubagentToolAsync(SubagentToolNames.Wait, JsonSerializer.SerializeToElement(new { runId = receipt.GetProperty("runId").GetString() }),
                parent, "wait", Request(session), Selection, Token);

        internal async Task UntilAsync(string runId, RunState state)
        {
            while (await Repository.GetAsync(runId) is { } run && run.State != state)
            {
                if (run.State is RunState.Failed or RunState.Completed or RunState.Cancelled or RunState.Interrupted)
                    Assert.Fail(await DescribeAsync(runId, run));
                await StepAsync($"{runId} is {run.State}, expected {state}");
            }
        }

        internal async Task<string> ChildAsync(string parent, string task)
        {
            while (true)
            {
                foreach (var (child, request) in await Repository.GetSubagentRunsAsync(parent))
                    if (request.Subagent!.AssignedTask == task) return child.RunId;
                await StepAsync("child " + task);
            }
        }

        internal async Task EventAsync(string runId, string type)
        {
            while ((await Repository.GetEventsAfterAsync(runId, 0)).All(item => item.Type != type)) await StepAsync(type + " of " + runId);
        }

        internal async Task<ToolProposal> ProposalAsync(string runId, int number = 1)
        {
            while (true)
            {
                var proposals = (await Repository.GetEventsAfterAsync(runId, 0)).Where(static item => item.Type == RunEventTypes.ClientToolProposed).ToArray();
                if (proposals.Length >= number) return proposals[number - 1].Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions())!;
                if (await Repository.GetAsync(runId) is { State: RunState.Failed or RunState.Completed or RunState.Cancelled } ended)
                    Assert.Fail(await DescribeAsync(runId, ended));
                await StepAsync($"proposal {number} of {runId}");
            }
        }

        /// <summary>Like the gateway endpoint: saves the client's result and queues the run when it waits for it.</summary>
        internal async Task AnswerAsync(ToolProposal proposal)
        {
            await Repository.SaveClientToolResultAsync(proposal.RunId, new(proposal.ProposalId, "completed",
                JsonSerializer.SerializeToElement(new { path = "a.txt", content = "Inhalt" })), Token);
            if (await Repository.TryQueueClientToolContinuationAsync(proposal.RunId, proposal.ProposalId, Token))
                await _services.GetRequiredService<RunWorkChannel>().EnqueueAsync(proposal.RunId, Token);
        }

        private async Task<string> DescribeAsync(string runId, RunSnapshot run)
        {
            // The state is saved just before the problem is noted.
            await Task.Delay(200);
            return $"{runId} ended as {run.State}\n" + Log();
        }

        /// <summary>What the gateway noted about problems; its run events name them only in general terms.</summary>
        private string Log() => string.Join("\n", _services.GetRequiredService<ServerRuntimeState>().GetLogs()
            .Where(static entry => entry.Level is not "Information").Select(static entry => entry.EventId + ": " + entry.Message));

        private async Task StepAsync(string expectation)
        {
            Assert.False(Token.IsCancellationRequested, expectation + "; turns: " + string.Join(", ", Runtime.Turns.Select(static turn => turn.Name + "@" + turn.Instance)) + "\n" + Log());
            await Task.Delay(20);
        }

        public void Dispose()
        {
            if (_started) Processor.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            // Runners of calls the test made itself have no host that stops them.
            foreach (var (child, _) in Repository.GetSubagentRunsAsync(activeOnly: !_started).GetAwaiter().GetResult())
            {
                _ = Repository.CancelAsync(child.RunId).GetAwaiter().GetResult();
                _ = Processor.Cancel(child.RunId);
            }
            Processor.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            _services.Dispose();
            _client.Dispose();
            _http.Dispose();
            _workerHttp.Dispose();
            _deadline.Dispose();
            _context.Dispose();
        }
    }

    private sealed partial class FixtureRuntime : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _numbers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _held = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, bool> _writing = new(StringComparer.Ordinal);
        private readonly object _gate = new();
        private int _onMain, _onCopy;
        private volatile string _loaded = Main;

        internal Func<Turn, Reply> Respond { get; set; } = static _ => Text("Fertig.");
        internal volatile bool CopyLoaded;
        internal volatile bool HoldPreparation;
        /// <summary>An image occupies GPU 1: the copy is admitted again only when it is finished.</summary>
        internal volatile bool ImageDrawing;
        internal volatile int LostStatusRequests;
        /// <summary>Keeps the first drawing going until it is set.</summary>
        internal TaskCompletionSource? HoldDrawing { get; set; }
        internal TaskCompletionSource DrawingStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Every image with its GPU and which language models were loaded meanwhile.</summary>
        internal ConcurrentQueue<(int Gpu, string Prompt, bool MainLoaded, bool CopyLoaded)> Drawings { get; } = new();
        internal CancellationToken Token { get; set; }
        internal ConcurrentQueue<Turn> Turns { get; } = new();
        internal ConcurrentQueue<string> Discarded { get; } = new();
        internal ConcurrentQueue<string> Sessions { get; } = new();
        /// <summary>Instances whose session was saved at once, not left to a later save.</summary>
        internal ConcurrentQueue<string> Flushed { get; } = new();
        internal TaskCompletionSource PreparationHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int PeakOnMain { get; private set; }
        internal int PeakOnCopy { get; private set; }

        /// <summary>Keeps this turn in the writing phase until the returned source is set.</summary>
        internal TaskCompletionSource Hold(string name, int number = 1) =>
            _held.GetOrAdd(name + "#" + number, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        /// <summary>
        /// Waits until the gateway has read this turn's first token. The arrival of the request is not enough:
        /// a pause before the first token rightly ends the call, and the round runs again later.
        /// </summary>
        internal async Task StartedAsync(string name, int number = 1)
        {
            while (!_writing.ContainsKey(name + "#" + number))
            {
                Assert.False(Token.IsCancellationRequested, $"turn {number} of {name}");
                await Task.Delay(20);
            }
        }

        /// <summary>The run ID the main agent finds in the receipts of its own prompt.</summary>
        internal static string RunIdOf(Turn turn, string task)
        {
            foreach (var message in turn.Messages)
            {
                using var json = JsonDocument.Parse(message);
                if (json.RootElement.GetProperty("role").GetString() != "tool") continue;
                using var receipt = JsonDocument.Parse(json.RootElement.GetProperty("content").GetString()!);
                if (receipt.RootElement.TryGetProperty("runId", out var runId)
                    && (!receipt.RootElement.TryGetProperty("task", out var assigned) || assigned.GetString() == task)) return runId.GetString()!;
            }
            throw new InvalidOperationException("No receipt for " + task);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            switch (path)
            {
                case "/v1/models": return Json(new { data = new[] { Model(Main), Model(Other), Model(Copy) } });
                case "/props": return Json(new { default_generation_settings = new { n_ctx = 32768 } });
                case "/sessions/save":
                    using (var save = JsonDocument.Parse(body))
                        if (save.RootElement.GetProperty("force").GetBoolean()) Flushed.Enqueue(save.RootElement.GetProperty("model").GetString()!);
                    return Json(new { success = true });
                case "/sessions/barrier": return Json(new { status = "idle" });
                case "/release" or "/sessions/prepare": return Json(new { success = true });
                case "/models/unload":
                    if (body.Contains(Copy, StringComparison.Ordinal)) CopyLoaded = false;
                    else _loaded = "";
                    return Json(new { success = true });
                case "/images/plan":
                {
                    // Like the supervisor: the ordering agent gives up its own instance and GPU.
                    using var order = JsonDocument.Parse(body);
                    var onCopy = order.RootElement.GetProperty("instance").GetString() == Copy;
                    return Json(new { modelId = "image/fixture~0123456789ab", displayName = "Bildmodell", gpuIndex = onCopy ? 1 : 0,
                        unload = onCopy ? CopyLoaded ? new[] { Copy } : [] : _loaded.Length > 0 ? [_loaded] : [] });
                }
                case "/images/generate":
                {
                    using var order = JsonDocument.Parse(body);
                    var gpu = order.RootElement.GetProperty("gpuIndex").GetInt32();
                    var prompt = order.RootElement.GetProperty("images")[0].GetProperty("prompt").GetString()!;
                    Drawings.Enqueue((gpu, prompt, _loaded == Main, CopyLoaded));
                    DrawingStarted.TrySetResult();
                    if (HoldDrawing is { } held) await held.Task.WaitAsync(cancellationToken);
                    // The copy belongs to the loaded main model and returns with the end of the drawing.
                    if (gpu == 1) CopyLoaded = _loaded == Main;
                    return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { image = new { order = 0, number = 0, seed = 7,
                        data = Convert.ToBase64String([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 4, 0, 0, 0, 4, 0, 8]) } })
                        + "\n{\"finished\":true}\n", Encoding.UTF8, "application/x-ndjson") };
                }
                case "/models/load":
                    _loaded = body.Contains(Other, StringComparison.Ordinal) ? Other : Main;
                    return Json(new { success = true });
                case "/v1/chat/completions/input_tokens": return Json(new { input_tokens = 100 });
                case "/sessions/discard":
                    using (var discard = JsonDocument.Parse(body)) Discarded.Enqueue(discard.RootElement.GetProperty("model").GetString()!);
                    Sessions.Enqueue("discard");
                    return Json(new { success = true });
                case "/agents/status":
                    return Interlocked.Decrement(ref LostStatusRequests) >= 0 ? throw new HttpRequestException("lost") : Json(Status());
                case "/agents/prepare":
                    Sessions.Enqueue("prepare");
                    if (HoldPreparation)
                    {
                        PreparationHeld.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    return Json(Status());
                case "/v1/chat/completions": return await CompleteAsync(body, cancellationToken);
                default: throw new InvalidOperationException("Unexpected endpoint " + request.RequestUri);
            }
        }

        private async Task<HttpResponseMessage> CompleteAsync(string body, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var instance = root.GetProperty("model").GetString()!;
            var messages = root.GetProperty("messages").EnumerateArray().Select(static message => message.Clone()).ToArray();
            var policy = string.Join("\n", messages.TakeWhile(static message => message.GetProperty("role").GetString() == "system").Select(static message => message.GetProperty("content").ToString()));
            var child = policy.Contains("Subagent mit eigener Sitzung:", StringComparison.Ordinal);
            var name = messages.Where(static message => message.GetProperty("role").GetString() == "user")
                .Select(message => Label().Match(message.GetProperty("content").ToString())).First(static match => match.Success).Value;
            var turn = new Turn(instance, child, name, _numbers.AddOrUpdate(name, 1, static (_, count) => count + 1),
                root.TryGetProperty("tools", out var tools) ? tools.GetRawText() : "", policy,
                messages.Select(static message => message.GetRawText()).ToArray(), Regex.Unescape(root.GetProperty("messages").GetRawText().Replace("\\\"", "\"", StringComparison.Ordinal)));
            var copy = instance == Copy;
            Assert.True(copy ? CopyLoaded : instance == _loaded, instance + " is not loaded");
            lock (_gate)
            {
                if (copy) PeakOnCopy = Math.Max(PeakOnCopy, ++_onCopy); else PeakOnMain = Math.Max(PeakOnMain, ++_onMain);
            }
            Turns.Enqueue(turn);
            var reply = Respond(turn);
            var key = name + "#" + turn.Number;
            var gate = _held.GetValueOrDefault(key);
            return new(HttpStatusCode.OK) { Content = new StreamContent(new ReplyStream(reply, gate?.Task, () => _writing[key] = true, () =>
            {
                lock (_gate) _ = copy ? --_onCopy : --_onMain;
            })) { Headers = { ContentType = new("text/event-stream") } } };
        }

        private object Model(string id) => new
        {
            id, status = new { value = id == Copy ? CopyLoaded ? "loaded" : "unloaded" : id == _loaded ? "loaded" : "unloaded" },
            tags = id == Copy ? new[] { "missum-context-train:32768", "missum-agent-instance:subagent", "missum-base-model:" + Main } : ["missum-context-train:32768"],
        };

        private object Status()
        {
            // The copy goes on while its main model is away for an image.
            var parallel = CopyLoaded && !ImageDrawing && _loaded is Main or "";
            var primary = parallel || _loaded == Main;
            return new
            {
                allowed = parallel, reason = !primary ? "subagent.primary_not_loaded" : parallel ? null
                    : ImageDrawing ? "subagent.gpu_busy_image" : "subagent.copy_not_resident", modelId = Main,
                instanceId = !primary ? null : parallel ? Copy : Main, gpuIndex = !primary ? (int?)null : parallel ? 1 : 0,
                executionMode = !primary ? "unavailable" : parallel ? "parallel" : "sequential",
                contextLength = 32768, requiredBytes = 3_000_000_000L, freeBytes = 8_000_000_000L, cacheStatus = "miss", cachedTokens = 0,
            };
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

        [GeneratedRegex("(?:SITZUNG|AUFTRAG)-[A-Z0-9]")]
        private static partial Regex Label();
    }

    /// <summary>Sends a first token at once and the rest after the gate, so a held turn is a turn that writes.</summary>
    private sealed class ReplyStream(Reply reply, Task? gate, Action writing, Action ended) : Stream
    {
        private readonly Queue<byte[]> _parts = new([Encode(new { index = 0, delta = (object)new { reasoning_content = "Ich denke." } }),
            [.. Encode(new { index = 0, delta = reply.Delta, finish_reason = reply.Finish }), .. Encoding.UTF8.GetBytes("data: [DONE]\n\n")]]);
        private byte[] _current = [];
        private int _offset;
        private int _ended;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset == _current.Length)
            {
                if (_parts.Count == 0) { End(); return 0; }
                // The reader comes back for more only after it has handled the first token.
                if (_parts.Count == 1) writing();
                if (_parts.Count == 1 && gate is not null) await gate.WaitAsync(cancellationToken);
                _current = _parts.Dequeue();
                _offset = 0;
            }
            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing) { End(); base.Dispose(disposing); }
        private void End() { if (Interlocked.Exchange(ref _ended, 1) == 0) ended(); }
        private static byte[] Encode(object choice) => Encoding.UTF8.GetBytes("data: " + JsonSerializer.Serialize(new { choices = new[] { choice } }) + "\n\n");
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
