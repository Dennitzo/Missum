using System.Net;
using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Missum.Ai.Server.Tests;

public sealed class BackgroundProcessTests
{
    private static JsonElement J(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static readonly LmToolCall Build = new("call-build", ClientToolNames.CodingCommand,
        J("""{"executable":"dotnet","arguments":["build","Missum.sln"]}"""));
    private static readonly LmToolCall Train = new("call-train", ClientToolNames.CodingCommand,
        J("""{"executable":"python","arguments":["train.py","--epochs","40"]}"""));
    private static readonly LmToolCall Proof = new("call-proof", ClientToolNames.MathFormalProof,
        J("""{"projectId":"lean-project","operation":"check","path":"Proof.lean"}"""));
    private static readonly LmToolCall ReadReadme = new("call-readme", ClientToolNames.CodingRead, J("""{"path":"README.md"}"""));
    private static readonly LmToolCall ReadSource = new("call-source", ClientToolNames.CodingRead, J("""{"path":"src/App.cs"}"""));

    // ---- Task 1: the stall race --------------------------------------------------------------

    [Fact]
    public async Task ResultSavedWhileAResumedRunIsQueuedStillRequeuesIt()
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(RepositoryRequest(), null)).Snapshot.RunId;
        await repository.SaveToolProposalAsync(Proposal(run, "command", ClientToolNames.CodingCommand));
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: "command", PendingToolCallId: "call"));
        Assert.NotNull(await repository.EnsureClientToolProposedEventAsync(run, "command"));
        Assert.Equal(RunState.WaitingForClient, (await repository.GetAsync(run))!.State);
        // A no-op resume (formerly every progress heartbeat) keeps the run Queued while it is processed.
        await repository.UpdateStateAsync(run, RunState.Queued);
        await repository.SaveClientToolResultAsync(run, new("command", "completed", J("""{"success":true,"exitCode":0}""")));

        Assert.True(await repository.TryQueueClientToolContinuationAsync(run, "command"));
        Assert.Equal(RunState.Queued, (await repository.GetAsync(run))!.State);
        Assert.False(await repository.TryQueueClientToolContinuationAsync(run, "unrelated"));
    }

    [Fact]
    public async Task SweepRescuesAQueuedRunWhoseQueueEntryWasLostAfterItsResultArrived()
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(RepositoryRequest(), null)).Snapshot.RunId;
        await repository.SaveToolProposalAsync(Proposal(run, "command", ClientToolNames.CodingCommand));
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: "command", PendingToolCallId: "call"));
        await repository.SaveClientToolResultAsync(run, new("command", "completed", J("""{"success":true,"exitCode":0}""")));
        // A freshly queued run is still owned by its queue entry.
        Assert.Empty(await repository.QueueDueBackgroundWorkAsync(DateTimeOffset.UtcNow));
        await SetUpdatedAtAsync(environment, run, DateTimeOffset.UtcNow.AddHours(-12));

        Assert.Equal(run, Assert.Single(await repository.QueueDueBackgroundWorkAsync(DateTimeOffset.UtcNow)));
        // Claimed once per stale period; a second sweep does not flood the serial queue.
        Assert.Empty(await repository.QueueDueBackgroundWorkAsync(DateTimeOffset.UtcNow));

        var queue = new RunWorkChannel();
        var service = new ClientToolDeadlineService(repository, queue, new ServerRuntimeState(environment.WrappedOptions));
        await SetUpdatedAtAsync(environment, run, DateTimeOffset.UtcNow.AddHours(-12));
        Assert.Equal(1, await service.QueueExpiredAsync(DateTimeOffset.UtcNow));
        Assert.Equal(run, await ReadQueuedAsync(queue));
    }

    [Fact]
    public async Task ResumedSuspensionThatFindsTheResultContinuesInsteadOfStalling()
    {
        using var harness = new Harness();
        var run = await harness.SeedAsync();
        var proposal = await harness.SeedPendingAsync(run, Build);
        Assert.NotNull(await harness.Repository.EnsureClientToolProposedEventAsync(run, proposal));
        await harness.Repository.UpdateStateAsync(run, RunState.Queued); // the resume keeps the run Queued
        await harness.AnswerEverySuspensionAsync();
        harness.Handler.Responses.Enqueue(Harness.Text("Der Build ist erfolgreich abgeschlossen."));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await harness.Processor.ProcessAsync(run, timeout.Token);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        var request = Assert.Single(harness.Handler.MainBodies);
        Assert.Contains(request.GetProperty("messages").EnumerateArray(), message =>
            message.GetProperty("role").GetString() == "tool" && message.GetProperty("content").GetString()!.Contains("fertig", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FreshDispatchAnsweredBeforeItsSuspensionCommitsContinues()
    {
        using var harness = new Harness();
        var run = await harness.SeedAsync();
        await harness.AnswerEverySuspensionAsync();
        harness.Handler.Responses.Enqueue(Harness.Calls(Build));
        harness.Handler.Responses.Enqueue(Harness.Text("Der Build ist erfolgreich abgeschlossen."));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await harness.Processor.ProcessAsync(run, timeout.Token);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(2, harness.Handler.MainBodies.Count);
    }

    [Fact]
    public async Task ResultEndpointRequeuesARunThatIsQueuedForAResume()
    {
        await using var gateway = new ResultEndpointFixture();
        var run = (await gateway.Repository.CreateAsync(RepositoryRequest(), null)).Snapshot.RunId;
        await gateway.Repository.SaveToolProposalAsync(Proposal(run, "command", ClientToolNames.CodingCommand));
        await gateway.Repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: "command", PendingToolCallId: "call"));
        await gateway.Repository.EnsureClientToolProposedEventAsync(run, "command");
        await gateway.Repository.UpdateStateAsync(run, RunState.Queued);

        var status = await gateway.SubmitAsync(run, new ClientToolResult("command", "completed",
            J("""{"success":true,"exitCode":0,"stdout":"fertig"}""")));

        Assert.Equal(StatusCodes.Status204NoContent, status);
        Assert.Equal(run, await ReadQueuedAsync(gateway.Queue));
    }

    // ---- Task 2: background processes --------------------------------------------------------

    [Fact]
    public async Task LongCommandDetachesWithInterimReceiptAndDeliversItsFinalResultWithTheOriginalIdentity()
    {
        using var harness = new Harness();
        var run = await harness.SeedAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        harness.Handler.Responses.Enqueue(Harness.Calls(Build));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));
        var pending = (await harness.Repository.GetCheckpointAsync(run))!;
        var proposal = pending.PendingProposalId!;
        Assert.Equal(Build.Id, pending.PendingToolCallId);
        Assert.InRange(pending.PendingDetachAt!.Value, DateTimeOffset.UtcNow.AddSeconds(5), DateTimeOffset.UtcNow.AddSeconds(11));
        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);
        // The grace period is not over; neither the sweep nor a heartbeat wakes the run.
        Assert.Empty(await harness.Repository.QueueDueBackgroundWorkAsync(DateTimeOffset.UtcNow));
        await harness.Repository.SaveClientToolProgressAsync(run, new(proposal, 1, 4_000, "Restore", "", false));
        Assert.False(await harness.Repository.TryQueueClientToolProgressAsync(run, proposal));

        // After the grace period the gateway itself wakes the run, independent of the app.
        await harness.ExpireGracePeriodAsync(run);
        Assert.Equal(run, Assert.Single(await harness.Repository.QueueDueBackgroundWorkAsync(DateTimeOffset.UtcNow)));
        harness.Handler.Responses.Enqueue(Harness.Calls(ReadReadme));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));

        var working = (await harness.Repository.GetCheckpointAsync(run))!;
        var interim = Assert.Single(working.Messages, message => message.Role == "tool" && message.ToolCallId == Build.Id);
        var receipt = J(interim.Content!);
        Assert.Equal("running", receipt.GetProperty("status").GetString());
        Assert.False(receipt.GetProperty("final").GetBoolean());
        Assert.True(receipt.GetProperty("background").GetBoolean());
        Assert.Equal(proposal, receipt.GetProperty("processId").GetString());
        Assert.Equal(ClientToolNames.CodingCommand, receipt.GetProperty("tool").GetString());
        Assert.Equal(BackgroundProcessPolicy.RunningMessage, receipt.GetProperty("message").GetString());
        var background = Assert.Single(working.BackgroundProcesses!);
        Assert.Equal(proposal, background.ProposalId);
        Assert.False(background.Delivered);
        Assert.Equal("dotnet build Missum.sln", background.Summary);
        Assert.Equal(ReadReadme.Id, working.PendingToolCallId);
        Assert.DoesNotContain(working.WorkingState!.Evidence, item => item.Tool == ClientToolNames.CodingCommand);
        Assert.Contains(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == BackgroundProcessPolicy.DetachedEventType
            && item.Data.GetProperty("proposalId").GetString() == proposal);
        Assert.Equal(2, harness.Handler.MainBodies.Count);

        // The complete output arrives later; it reaches the model unshortened.
        // Larger than the former 32,000-character receipt bound, within the fixture's context.
        var output = "Build erfolgreich\n" + new string('x', 45_000);
        await harness.Repository.SaveClientToolResultAsync(run, new(proposal, "completed",
            JsonSerializer.SerializeToElement(new { success = true, exitCode = 0, stdout = output, stderr = "" })));
        // An active run collects it before its next model turn; it is not at its barrier.
        Assert.False(await harness.Repository.TryQueueClientToolContinuationAsync(run, proposal));
        await harness.Repository.SaveClientToolResultAsync(run, new(working.PendingProposalId!, "completed",
            J("""{"path":"README.md","content":"Projektbeschreibung"}""")));
        Assert.True(await harness.Repository.TryQueueClientToolContinuationAsync(run, working.PendingProposalId!));
        harness.Handler.Responses.Enqueue(Harness.Calls(ReadSource));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));

        var delivered = (await harness.Repository.GetCheckpointAsync(run))!;
        var deferredIndex = delivered.Messages.ToList().FindIndex(message => message.Role == "user"
            && message.Content?.StartsWith(CommandMonitoringPolicy.DeferredResultMarker, StringComparison.Ordinal) == true);
        Assert.True(deferredIndex > delivered.Messages.ToList().FindIndex(message => message.Role == "tool" && message.ToolCallId == ReadReadme.Id));
        var deferred = delivered.Messages[deferredIndex].Content!;
        using (var envelope = JsonDocument.Parse(deferred[(deferred.LastIndexOf('\n') + 1)..]))
        {
            Assert.Equal(Build.Id, envelope.RootElement.GetProperty("callId").GetString());
            Assert.True(envelope.RootElement.GetProperty("authoritativeFinalResult").GetBoolean());
            Assert.Contains(output, J(envelope.RootElement.GetProperty("result").GetString()!).GetProperty("result").GetProperty("stdout").GetString(),
                StringComparison.Ordinal);
        }
        Assert.True(Assert.Single(delivered.BackgroundProcesses!).Delivered);
        var identity = RunProcessor.WithOperationIdentity(run, "main", pending.ActiveCallRound!.Value, 0, Build).Id;
        var evidence = Assert.Single(delivered.WorkingState!.Evidence, item => item.Tool == ClientToolNames.CodingCommand);
        Assert.Equal(identity, evidence.Id);
        Assert.True(evidence.Success);
        Assert.Equal(0, evidence.ExitCode);
        Assert.Contains(harness.Handler.MainBodies[^1].GetProperty("messages").EnumerateArray(), message =>
            message.GetProperty("content").GetString()?.Contains(CommandMonitoringPolicy.DeferredResultMarker, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task SeveralBackgroundProcessesRunInParallelAndTheCompletionBarrierDeliversEachResult()
    {
        using var harness = new Harness();
        var run = await harness.SeedAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // The first Lean call waits once until the text of the Lean skill is there; the model then repeats both calls.
        harness.Handler.Responses.Enqueue(Harness.Calls(Train with { Id = "call-train-first" }, Proof with { Id = "call-proof-first" }));
        harness.Handler.Responses.Enqueue(Harness.Calls(Train, Proof));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));
        Assert.Contains((await harness.Repository.GetCheckpointAsync(run))!.Messages, static message =>
            message.Content?.Contains(Missum.Skills.SkillCatalog.Get("lean-beweis").Marker + "\n", StringComparison.Ordinal) == true);
        var train = (await harness.Repository.GetCheckpointAsync(run))!.PendingProposalId!;

        await harness.ExpireGracePeriodAsync(run);
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));
        var second = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.Equal(Proof.Id, second.PendingToolCallId);
        var proof = second.PendingProposalId!;
        Assert.Equal(train, Assert.Single(second.BackgroundProcesses!).ProposalId);
        // The detached training keeps reporting progress without waking the run.
        Assert.False((await harness.Repository.SaveClientToolProgressAsync(run, new(train, 1, 30_000, "Epoche 1", "", false))).StopRequested);
        Assert.False(await harness.Repository.TryQueueClientToolProgressAsync(run, train));

        await harness.ExpireGracePeriodAsync(run);
        harness.Handler.Responses.Enqueue(Harness.Text("Beide Prozesse laufen; ich werte sie aus, sobald sie fertig sind."));
        harness.Handler.Responses.Enqueue(Harness.Calls(new LmToolCall("call-wait-both", BackgroundProcessPolicy.WaitTool, J("{}"))));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));

        var waiting = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.True(waiting.WaitingForBackground);
        Assert.Null(waiting.PendingProposalId);
        Assert.Equal([train, proof], waiting.BackgroundProcesses!.Select(static item => item.ProposalId));
        Assert.All(waiting.BackgroundProcesses!, static item => Assert.False(item.Delivered));
        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Contains(events, item => item.Type == BackgroundProcessPolicy.WaitingEventType);
        Assert.DoesNotContain(events, item => item.Type is RunEventTypes.RunCompleted or RunEventTypes.RunFailed);
        Assert.Equal(4, harness.Handler.MainBodies.Count);
        Assert.True(HasMessage(harness.Handler.MainBodies[^1], "rufe jetzt process.wait auf"));

        // A spurious resume (restart, sweep) neither calls the model nor completes.
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));
        Assert.Equal(4, harness.Handler.MainBodies.Count);
        Assert.Empty(await harness.Repository.QueueDueBackgroundWorkAsync(DateTimeOffset.UtcNow));
        Assert.False((await harness.Repository.SaveClientToolProgressAsync(run, new(proof, 1, 40_000, "", "lake build", false))).StopRequested);
        Assert.False(await harness.Repository.TryQueueClientToolProgressAsync(run, proof));

        await harness.Repository.SaveClientToolResultAsync(run, new(proof, "failed",
            J("""{"success":false,"exitCode":1,"stderr":"error: unsolved goals"}""")));
        Assert.True(await harness.Repository.TryQueueClientToolContinuationAsync(run, proof));
        // process.wait renewed the decision: finishing now asks again instead of ending the training.
        harness.Handler.Responses.Enqueue(Harness.Text("Lean meldet offene Ziele; das Training läuft noch."));
        harness.Handler.Responses.Enqueue(Harness.Calls(new LmToolCall("call-wait-train", BackgroundProcessPolicy.WaitTool, J("{}"))));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));
        var afterProof = harness.Handler.MainBodies[^1].GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(afterProof, message => message.GetProperty("content").GetString()?.Contains("unsolved goals", StringComparison.Ordinal) == true);
        Assert.Contains(afterProof, message => message.GetProperty("content").GetString()?.Contains(BackgroundProcessPolicy.ContinuationInstruction, StringComparison.Ordinal) == true);
        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);
        Assert.True((await harness.Repository.GetCheckpointAsync(run))!.WaitingForBackground);

        await harness.Repository.SaveClientToolResultAsync(run, new(train, "completed",
            J("""{"success":true,"exitCode":0,"stdout":"Genauigkeit 0.97"}""")));
        // The sweep is the client-independent safety net for the same wake-up.
        Assert.Equal(run, Assert.Single(await harness.Repository.QueueDueBackgroundWorkAsync(DateTimeOffset.UtcNow)));
        harness.Handler.Responses.Enqueue(Harness.Text("Das Training erreicht 0.97; der Lean-Beweis braucht noch Arbeit."));
        await harness.Processor.ProcessAsync(run, timeout.Token);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Contains(harness.Handler.MainBodies[^1].GetProperty("messages").EnumerateArray(), message =>
            message.GetProperty("content").GetString()?.Contains("Genauigkeit 0.97", StringComparison.Ordinal) == true);
        Assert.Equal(7, harness.Handler.MainBodies.Count);
    }

    [Fact]
    public async Task AForgottenServerNoLongerHoldsTheFinishedRun()
    {
        using var harness = new Harness();
        var (run, server) = await StartServerAsync(harness);
        harness.Handler.Responses.Enqueue(Harness.Text("Alle Seiten sind geprüft."));
        harness.Handler.Responses.Enqueue(Harness.Text("Fertig."));

        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(3, harness.Handler.MainBodies.Count);
        Assert.True(HasMessage(harness.Handler.MainBodies[^1], server));
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == BackgroundProcessPolicy.WaitingEventType);
        // The client learns with its next report that the server has to end.
        Assert.True((await harness.Repository.SaveClientToolProgressAsync(run, new(server, 1, 30_000, "", "", false))).StopRequested);
    }

    [Fact]
    public async Task AStoppedServerLetsTheRunFinishWithoutANotice()
    {
        using var harness = new Harness();
        var (run, server) = await StartServerAsync(harness);
        harness.Handler.Responses.Enqueue(Harness.Calls(new LmToolCall("call-stop", BackgroundProcessPolicy.StopTool,
            JsonSerializer.SerializeToElement(new { processId = server, reason = "Nicht mehr benötigt" }))));
        harness.Handler.Responses.Enqueue(Harness.Text("Alle Seiten sind geprüft."));

        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(3, harness.Handler.MainBodies.Count);
    }

    [Fact]
    public async Task AResultThatArrivesAfterTheNoticeIsStillProcessedBeforeTheRunEnds()
    {
        using var harness = new Harness();
        var (run, server) = await StartServerAsync(harness);
        var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
        await harness.Repository.SaveCheckpointAsync(run, checkpoint with { BackgroundFinishNoticeIds = [server] });
        harness.Handler.BeforeResponse = () => harness.Repository.SaveClientToolResultAsync(run, new(server, "failed",
            J("""{"success":false,"exitCode":1,"stderr":"Port belegt"}""")));
        harness.Handler.Responses.Enqueue(Harness.Text("Fertig."));
        harness.Handler.Responses.Enqueue(Harness.Text("Der Port war belegt."));

        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.True(HasMessage(harness.Handler.MainBodies[^1], "Port belegt"));
    }

    /// <summary>A server that outlived its grace period; the next resume moves it to the background.</summary>
    private static async Task<(string Run, string Server)> StartServerAsync(Harness harness)
    {
        var run = await harness.SeedAsync();
        harness.Handler.Responses.Enqueue(Harness.Calls(new LmToolCall("call-server", ClientToolNames.CodingCommand,
            J("""{"executable":"node","arguments":["tools/dev-server.mjs"],"timeoutSeconds":7200}"""))));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, CancellationToken.None));
        var server = (await harness.Repository.GetCheckpointAsync(run))!.PendingProposalId!;
        await harness.ExpireGracePeriodAsync(run);
        return (run, server);
    }

    private static bool HasMessage(JsonElement body, string text) => body.GetProperty("messages").EnumerateArray().Any(message =>
        message.GetProperty("content").GetString()?.Contains(text, StringComparison.Ordinal) == true);

    [Fact]
    public async Task WaitToolSuspendsUntilTheNextResultAndIdleCommandsGetItsHintInstead()
    {
        using var harness = new Harness();
        var run = await harness.SeedAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        harness.Handler.Responses.Enqueue(Harness.Calls(Train));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));
        var train = (await harness.Repository.GetCheckpointAsync(run))!.PendingProposalId!;
        await harness.ExpireGracePeriodAsync(run);

        var idle = new LmToolCall("call-idle", ClientToolNames.CodingCommand,
            J("""{"executable":"powershell.exe","arguments":["-NoProfile","-Command","Write-Host 'waiting'"],"timeoutSeconds":10}"""));
        var wait = new LmToolCall("call-wait", BackgroundProcessPolicy.WaitTool, J("""{"reason":"Training"}"""));
        harness.Handler.Responses.Enqueue(Harness.Calls(idle));
        harness.Handler.Responses.Enqueue(Harness.Calls(wait));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));

        var waiting = (await harness.Repository.GetCheckpointAsync(run))!;
        Assert.True(waiting.WaitingForBackground);
        Assert.Null(waiting.PendingProposalId);
        Assert.Equal(RunState.WaitingForClient, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(3, harness.Handler.MainBodies.Count);
        // The echo command never became a client proposal; its receipt points to process.wait.
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Single(events, item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.Contains(harness.Handler.MainBodies[^1].GetProperty("messages").EnumerateArray(), message =>
            message.GetProperty("content").GetString()?.Contains("rufe process.wait auf", StringComparison.Ordinal) == true);
        Assert.Contains(events, item => item.Type == BackgroundProcessPolicy.WaitingEventType);

        await harness.Repository.SaveClientToolResultAsync(run, new(train, "completed",
            J("""{"success":true,"exitCode":0,"stdout":"Genauigkeit 0.97"}""")));
        Assert.True(await harness.Repository.TryQueueClientToolContinuationAsync(run, train));
        harness.Handler.Responses.Enqueue(Harness.Text("Das Training erreicht 0.97."));
        await harness.Processor.ProcessAsync(run, timeout.Token);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        var last = harness.Handler.MainBodies[^1].GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(last, message => message.GetProperty("content").GetString()?.Contains("Genauigkeit 0.97", StringComparison.Ordinal) == true);
        Assert.Contains(last, message => message.GetProperty("content").GetString()?.Contains(BackgroundProcessPolicy.ContinuationInstruction, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task SubagentRunnerSleepsAtItsBarrierAndResumesForADetachDeadlineOrABackgroundResult()
    {
        using var harness = new Harness();
        var run = await harness.SeedAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var now = DateTimeOffset.UtcNow;
        await harness.Repository.SaveToolProposalAsync(new("background", run, Train.Name, Train.Arguments, ToolRiskClass.Process, "Training", DateTimeOffset.MaxValue));
        await harness.Repository.SaveToolProposalAsync(new("pending", run, Build.Name, Build.Arguments, ToolRiskClass.Process, "Build", DateTimeOffset.MaxValue));

        var pending = new AgentRunCheckpoint([], 0, 0, 0, 0, PendingProposalId: "pending", PendingToolCallId: Build.Id,
            PendingDetachAt: now.AddSeconds(5));
        Assert.NotNull(await harness.Processor.GetSubagentResumeDelayAsync(run, pending, now, timeout.Token));
        Assert.Null(await harness.Processor.GetSubagentResumeDelayAsync(run, pending with { PendingDetachAt = now.AddSeconds(-1) }, now, timeout.Token));
        Assert.NotNull(await harness.Processor.GetSubagentResumeDelayAsync(run, pending with { PendingDetachAt = null }, now, timeout.Token));

        var barrier = new AgentRunCheckpoint([], 0, 0, 0, 0, WaitingForBackground: true,
            BackgroundProcesses: [new("background", Train, 1, 0, now, "python train.py")]);
        await harness.Repository.SaveCheckpointAsync(run, barrier);
        Assert.False(await harness.Repository.HasDeliverableBackgroundResultAsync(run));
        Assert.NotNull(await harness.Processor.GetSubagentResumeDelayAsync(run, barrier, now, timeout.Token));
        await harness.Repository.SaveClientToolResultAsync(run, new("background", "completed", J("""{"success":true,"exitCode":0}""")));
        Assert.True(await harness.Repository.HasDeliverableBackgroundResultAsync(run));
        Assert.Null(await harness.Processor.GetSubagentResumeDelayAsync(run, barrier, now, timeout.Token));
        var delivered = barrier with { BackgroundProcesses = [barrier.BackgroundProcesses![0] with { Delivered = true }] };
        await harness.Repository.SaveCheckpointAsync(run, delivered);
        Assert.False(await harness.Repository.HasDeliverableBackgroundResultAsync(run));
    }

    [Fact]
    public async Task ProcessToolsReportStatusAndOutputAndStopOnlyOwnBackgroundProcesses()
    {
        using var harness = new Harness();
        var run = await harness.SeedAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        harness.Handler.Responses.Enqueue(Harness.Calls(Train));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));
        var proposal = (await harness.Repository.GetCheckpointAsync(run))!.PendingProposalId!;
        await harness.Repository.SaveClientToolProgressAsync(run, new(proposal, 1, 20_000, "Epoche 1\nEpoche 2\nEpoche 3\n", "Warnung", false,
            ProcessId: 42, CpuMilliseconds: 18_000, WorkingSetBytes: 2_000_000, LastOutputElapsedMilliseconds: 19_000, OutputCharacters: 33));
        await harness.ExpireGracePeriodAsync(run);
        var status = new LmToolCall("call-status", BackgroundProcessPolicy.StatusTool, J("{}"));
        harness.Handler.Responses.Enqueue(Harness.Calls(status));
        harness.Handler.Responses.Enqueue(Harness.Calls(ReadReadme));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));

        var checkpoint = (await harness.Repository.GetCheckpointAsync(run))!;
        var statusReceipt = J(Assert.Single(checkpoint.Messages, message => message.Role == "tool" && message.ToolCallId == status.Id).Content!);
        var listed = Assert.Single(statusReceipt.GetProperty("processes").EnumerateArray());
        Assert.Equal(proposal, listed.GetProperty("processId").GetString());
        Assert.Equal("running", listed.GetProperty("state").GetString());
        Assert.Equal("python train.py --epochs 40", listed.GetProperty("command").GetString());
        Assert.Contains("Epoche 3", listed.GetProperty("outputTail").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, statusReceipt.GetProperty("runningCount").GetInt32());
        // Observing a process is not work evidence and never a failure signature.
        Assert.DoesNotContain(checkpoint.WorkingState!.Evidence, item => item.Tool.StartsWith("process.", StringComparison.Ordinal));
        Assert.Empty(checkpoint.WorkingState.Failures);

        var processes = checkpoint.BackgroundProcesses!;
        var detail = await harness.Processor.ExecuteProcessToolAsync(BackgroundProcessPolicy.StatusTool,
            J($$"""{"processId":"{{proposal}}"}"""), run, processes, timeout.Token);
        Assert.True(detail.Succeeded);
        Assert.Equal(18.0, detail.Result.GetProperty("process").GetProperty("cpuSeconds").GetDouble());
        Assert.Equal("Warnung", detail.Result.GetProperty("process").GetProperty("stderrTail").GetString());
        var running = await harness.Processor.ExecuteProcessToolAsync(BackgroundProcessPolicy.OutputTool,
            J($$"""{"processId":"{{proposal}}","stream":"stdout"}"""), run, processes, timeout.Token);
        Assert.Equal("progress", running.Result.GetProperty("source").GetString());
        Assert.Equal("Epoche 1\nEpoche 2\nEpoche 3\n", running.Result.GetProperty("stdout").GetString());
        Assert.False(running.Result.GetProperty("complete").GetBoolean());
        Assert.False(running.Result.TryGetProperty("stderr", out _));
        var unknown = await harness.Processor.ExecuteProcessToolAsync(BackgroundProcessPolicy.OutputTool,
            J("""{"processId":"proposal-of-another-run"}"""), run, processes, timeout.Token);
        Assert.False(unknown.Succeeded);
        Assert.Equal("process.unknown", unknown.ErrorCode);

        var stop = await harness.Processor.ExecuteProcessToolAsync(BackgroundProcessPolicy.StopTool,
            J($$"""{"processId":"{{proposal}}","reason":"Die Lernrate ist falsch gesetzt."}"""), run, processes, timeout.Token);
        Assert.True(stop.Result.GetProperty("stopRequested").GetBoolean());
        var heartbeat = await harness.Repository.SaveClientToolProgressAsync(run, new(proposal, 2, 25_000, "Epoche 4", "", false, ProcessId: 42));
        Assert.True(heartbeat.StopRequested);
        Assert.Equal("Die Lernrate ist falsch gesetzt.", heartbeat.Reason);

        var completeOutput = string.Concat(Enumerable.Range(1, 5_000).Select(index => $"Epoche {index}\n"));
        await harness.Repository.SaveClientToolResultAsync(run, new(proposal, "failed",
            JsonSerializer.SerializeToElement(new { success = false, cancelled = true, exitCode = -1, stdout = completeOutput, stderr = "gestoppt" })));
        var final = await harness.Processor.ExecuteProcessToolAsync(BackgroundProcessPolicy.OutputTool,
            J($$"""{"processId":"{{proposal}}"}"""), run, processes, timeout.Token);
        Assert.Equal("finalResult", final.Result.GetProperty("source").GetString());
        Assert.Equal("failed", final.Result.GetProperty("state").GetString());
        Assert.True(final.Result.GetProperty("complete").GetBoolean());
        Assert.Equal(completeOutput, final.Result.GetProperty("stdout").GetString());
        var tail = await harness.Processor.ExecuteProcessToolAsync(BackgroundProcessPolicy.OutputTool,
            J($$"""{"processId":"{{proposal}}","stream":"stdout","maximumCharacters":12}"""), run, processes, timeout.Token);
        Assert.Equal("Epoche 5000\n", tail.Result.GetProperty("stdout").GetString());
        Assert.True(tail.Result.GetProperty("limitedToTail").GetBoolean());
        var finishedStatus = await harness.Processor.ExecuteProcessToolAsync(BackgroundProcessPolicy.StatusTool, J("{}"), run, processes, timeout.Token);
        var finished = Assert.Single(finishedStatus.Result.GetProperty("processes").EnumerateArray());
        Assert.Equal("failed", finished.GetProperty("state").GetString());
        Assert.Equal(-1, finished.GetProperty("exitCode").GetInt32());
        // A failed observed process is data inside the report, not a failed status call.
        Assert.False(CodingWorkingStateReducer.IsFailedResult(finishedStatus.Result));
        var late = await harness.Processor.ExecuteProcessToolAsync(BackgroundProcessPolicy.StopTool,
            J($$"""{"processId":"{{proposal}}","reason":"Erneut"}"""), run, processes, timeout.Token);
        Assert.False(late.Result.GetProperty("stopRequested").GetBoolean());
    }

    [Fact]
    public async Task DetachedMathProofReportsProgressAndReceivesAStopOnItsFirstHeartbeat()
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(RepositoryRequest(), null)).Snapshot.RunId;
        var proof = Proposal(run, "proof", ClientToolNames.MathFormalProof);
        await repository.SaveToolProposalAsync(proof);
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0,
            BackgroundProcesses: [new("proof", Proof, 1, 0, DateTimeOffset.UtcNow, "math.formalProof Proof.lean")]));
        await repository.UpdateStateAsync(run, RunState.Running);

        Assert.True(await repository.RequestClientToolStopAsync(run, "proof", "Beweisansatz verworfen."));
        Assert.False(await repository.RequestClientToolStopAsync(run, "proof", "Zweiter Stopp"));
        var stdout = new string('l', RunRepository.MaximumCommandProgressCharacters);
        var response = await repository.SaveClientToolProgressAsync(run, new("proof", 1, 15_000, stdout, "", true));
        Assert.True(response.StopRequested);
        Assert.Equal("Beweisansatz verworfen.", response.Reason);
        Assert.Equal(stdout, (await repository.GetClientToolProgressAsync(run, "proof"))!.Stdout);
        Assert.False(await repository.TryQueueClientToolProgressAsync(run, "proof"));
        Assert.Equal(65_536, RunRepository.MaximumCommandProgressCharacters);
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveClientToolProgressAsync(run,
            new("proof", 2, 16_000, stdout + "l", "", true)));
    }

    [Theory]
    [InlineData(RunState.Cancelled)]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Completed)]
    public async Task TerminalRunsStopTheirStillRunningBackgroundProcesses(RunState terminal)
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(RepositoryRequest(), null)).Snapshot.RunId;
        await repository.SaveToolProposalAsync(Proposal(run, "background", ClientToolNames.CodingCommand));
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0,
            BackgroundProcesses: [new("background", Train, 1, 0, DateTimeOffset.UtcNow, "python train.py")]));
        await repository.UpdateStateAsync(run, RunState.Running);
        Assert.False((await repository.SaveClientToolProgressAsync(run, new("background", 1, 20_000, "", "", false))).StopRequested);

        if (terminal == RunState.Cancelled) Assert.True(await repository.CancelAsync(run)); // also expires its proposals
        else await repository.UpdateStateAsync(run, terminal);

        var response = await repository.SaveClientToolProgressAsync(run, new("background", 2, 25_000, "", "", false));
        Assert.True(response.StopRequested);
        Assert.False(string.IsNullOrWhiteSpace(response.Reason));
    }

    [Fact]
    public async Task HumanSteeringStopsOnlyThePendingDispatchAndNeverABackgroundProcess()
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(RepositoryRequest() with { SessionId = "steering-background" }, null)).Snapshot.RunId;
        await repository.SaveToolProposalAsync(Proposal(run, "background", ClientToolNames.CodingCommand));
        await repository.SaveToolProposalAsync(Proposal(run, "pending", ClientToolNames.CodingCommand));
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: "pending", PendingToolCallId: "call-pending",
            BackgroundProcesses: [new("background", Train, 1, 0, DateTimeOffset.UtcNow, "python train.py")]));
        await repository.UpdateStateAsync(run, RunState.WaitingForClient);
        await repository.SaveClientToolProgressAsync(run, new("background", 1, 60_000, "", "", false));
        await repository.SaveClientToolProgressAsync(run, new("pending", 1, 5_000, "", "", false));

        await repository.AcceptSteeringAsync(run, new("steering-background", "human-input", "Prüfe zusätzlich die Konfiguration."));
        Assert.True(await repository.RequestPendingCommandStopForSteeringAsync(run));

        Assert.False((await repository.SaveClientToolProgressAsync(run, new("background", 2, 65_000, "", "", false))).StopRequested);
        Assert.False((await repository.SaveClientToolProgressAsync(run, new("background", 2, 65_000, "", "", false))).StopRequested);
        var pending = await repository.SaveClientToolProgressAsync(run, new("pending", 2, 6_000, "", "", false));
        Assert.True(pending.StopRequested);
        Assert.Contains("umgelenkt", pending.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProcessToolsAreOfferedWithLocalProcessesAndStopIsRefusedInPlanMode()
    {
        var catalog = new AgentToolCatalog();
        var request = RepositoryRequest();
        var names = catalog.GetAvailableTools(request).Select(static tool => tool.Name).ToArray();
        Assert.Contains(BackgroundProcessPolicy.StatusTool, names);
        Assert.Contains(BackgroundProcessPolicy.OutputTool, names);
        Assert.Contains(BackgroundProcessPolicy.StopTool, names);
        Assert.DoesNotContain(catalog.GetAvailableTools(request with { ClientCapabilities = ["coding"] }),
            tool => BackgroundProcessPolicy.IsProcessTool(tool.Name));
        var tools = catalog.GetAvailableTools(request);
        var stop = catalog.Resolve(BackgroundProcessPolicy.StopTool, tools);
        var status = catalog.Resolve(BackgroundProcessPolicy.StatusTool, tools);
        Assert.True(stop.ServerSide);
        Assert.Equal(ToolRiskClass.Process, stop.RiskClass);
        var plan = request with { ConversationProfile = ConversationProfile.PlanMode };
        Assert.False(AgentToolCatalog.PlanModeAllowsTool(plan, stop));
        Assert.True(AgentToolCatalog.PlanModeAllowsTool(plan, status));
        catalog.Validate(status, J("{}"));
        catalog.Validate(stop, J("""{"processId":"proposal-1","reason":"Hängt."}"""));
        Assert.Throws<ArgumentException>(() => catalog.Validate(stop, J("""{"processId":"proposal-1"}""")));
        Assert.Throws<ArgumentException>(() => catalog.Validate(catalog.Resolve(BackgroundProcessPolicy.OutputTool, tools),
            J("""{"processId":"proposal-1","stream":"all"}""")));
        Assert.True(AgentToolCatalog.IsReservedToolName(BackgroundProcessPolicy.OutputTool));
    }

    // ---- Task 3: no truncation of process output ----------------------------------------------

    [Fact]
    public void ProcessResultsReachTheModelCompleteWhileOtherReceiptsStayBounded()
    {
        var receipt = JsonSerializer.Serialize(new { status = "completed", result = new { exitCode = 0, stdout = new string('x', 200_000) } });
        foreach (var tool in BackgroundProcessPolicy.DetachableTools.Append(BackgroundProcessPolicy.OutputTool))
            Assert.Equal(receipt, CodingLoopGuard.BoundToolResult(receipt, tool));
        Assert.True(CodingLoopGuard.BoundToolResult(receipt, ClientToolNames.CodingGitDiff).Length <= CodingLoopGuard.MaximumToolResultCharacters);
    }

    [Fact]
    public async Task ResultEndpointAcceptsCompleteProcessOutputBeyondTheProtocolLimit()
    {
        await using var gateway = new ResultEndpointFixture();
        var run = (await gateway.Repository.CreateAsync(RepositoryRequest(), null)).Snapshot.RunId;
        await gateway.Repository.SaveToolProposalAsync(Proposal(run, "command", ClientToolNames.CodingCommand));
        await gateway.Repository.SaveToolProposalAsync(Proposal(run, "diff", ClientToolNames.CodingGitDiff));
        var stdout = new string('o', (int)MissumAiProtocol.MaximumToolResultTextBytes + 512 * 1024);

        Assert.Equal(StatusCodes.Status204NoContent, await gateway.SubmitAsync(run, new ClientToolResult("command", "completed",
            JsonSerializer.SerializeToElement(new { success = true, exitCode = 0, stdout }))));
        Assert.Equal(stdout, (await gateway.Repository.GetClientToolResultAsync("command"))!.Result.GetProperty("stdout").GetString());
        Assert.Equal(StatusCodes.Status400BadRequest, await gateway.SubmitAsync(run, new ClientToolResult("diff", "completed",
            JsonSerializer.SerializeToElement(new { diff = stdout }))));
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static RunRequest RepositoryRequest() => new(MissumAiProtocol.Version, RunMode.Coding,
        [new("user", [new("text", Text: "Baue und prüfe das Projekt.")])], ClientCapabilities: ["coding", "coding.process"],
        AllowedServerTools: [], CodingOptions: new());

    private static ToolProposal Proposal(string run, string id, string tool) => new(id, run, tool,
        J("""{"executable":"python","arguments":["check.py"]}"""), ToolRiskClass.Process, "Prüfung", DateTimeOffset.MaxValue);

    private static async Task SetUpdatedAtAsync(TestServerContext environment, string run, DateTimeOffset updatedAt)
    {
        await using var connection = await environment.Database.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE runs SET updated_at=$at WHERE run_id=$run;";
        command.Parameters.AddWithValue("$at", Missum.Ai.Server.Core.Data.MissumAiDatabase.FormatTimestamp(updatedAt));
        command.Parameters.AddWithValue("$run", run);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ReadQueuedAsync(RunWorkChannel queue)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var queued in queue.ReadAllAsync(timeout.Token)) return queued;
        throw new InvalidOperationException("Run was not queued.");
    }

    private sealed class Harness : IDisposable
    {
        private readonly TestServerContext _context = new();
        private readonly ServiceProvider _services;
        private readonly HttpClient _http;
        internal Handler Handler { get; } = new();
        internal RunRepository Repository { get; }
        internal RunProcessor Processor { get; }
        private RunRequest Request { get; }

        internal Harness()
        {
            _context.Options.ModelRuntimeUri = new("http://native.test:8081");
            _http = new(Handler);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMissumAiServerServices(_context.Options, includeHostedServices: false);
            services.AddSingleton(_context.Database);
            services.AddSingleton(new ModelRuntimeClient(_http, _context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance));
            _services = services.BuildServiceProvider();
            Repository = _services.GetRequiredService<RunRepository>();
            Processor = _services.GetRequiredService<RunProcessor>();
            Request = new(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", Text: "Baue, trainiere und prüfe das Projekt.")])],
                ClientCapabilities: ["coding", "coding.process"], AllowedServerTools: [], SessionId: "background-processes",
                PreferredGeneralModelId: Handler.Model, PreferredCodingModelId: Handler.Model,
                CodingOptions: new(WorkspacePath: _context.Root), Limits: new(TimeoutSeconds: 0),
                ContextProfileVersion: "compact-v1", ReasoningEffort: "high");
        }

        internal async Task<string> SeedAsync()
        {
            var run = (await Repository.CreateAsync(Request, null)).Snapshot.RunId;
            var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Baue, trainiere und prüfe das Projekt."),
                J("""{"steps":[{"id":"s1","title":"Phase 1: Bauen und prüfen","status":"in_progress"}]}"""));
            var messages = RunProcessor.CreateInitialMessages(Request, "coding", [], "compact-v1").ToList();
            await Repository.SaveCheckpointAsync(run, new(messages, 0, 0, 0, 0, WorkingState: state,
                SelectedModelId: Handler.Model, SelectedReasoningEffort: "high", ContextProfileVersion: "compact-v1", SciencePlanInitialized: true));
            return run;
        }

        internal async Task<string> SeedPendingAsync(string run, LmToolCall call)
        {
            const string proposal = "pending-build";
            var checkpoint = (await Repository.GetCheckpointAsync(run))!;
            await Repository.SaveCheckpointAsync(run, checkpoint with
            {
                Messages = [.. checkpoint.Messages, new("assistant", ToolCalls: [call])],
                RoundCount = 1, ActiveToolCalls = [call], ActiveCallRound = 1,
                PendingProposalId = proposal, PendingToolCallId = call.Id,
            });
            await Repository.SaveToolProposalAsync(new(proposal, run, call.Name, call.Arguments, ToolRiskClass.Process,
                "Build", DateTimeOffset.MaxValue));
            return proposal;
        }

        internal async Task ExpireGracePeriodAsync(string run)
        {
            var checkpoint = (await Repository.GetCheckpointAsync(run))!;
            Assert.NotNull(checkpoint.PendingDetachAt);
            await Repository.SaveCheckpointAsync(run, checkpoint with { PendingDetachAt = DateTimeOffset.UtcNow.AddSeconds(-1) });
        }

        /// <summary>Emulates a client whose result commits inside the suspension transaction.</summary>
        internal async Task AnswerEverySuspensionAsync()
        {
            await using var connection = await _context.Database.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER answer_during_suspension AFTER UPDATE OF state ON runs
                WHEN NEW.state = 'WaitingForClient'
                BEGIN
                    INSERT OR IGNORE INTO client_tool_results(proposal_id, run_id, result_json, created_at)
                    SELECT json_extract(c.checkpoint_json, '$.pendingProposalId'), NEW.run_id,
                        json_object('proposalId', json_extract(c.checkpoint_json, '$.pendingProposalId'), 'status', 'completed',
                            'result', json_object('success', json('true'), 'exitCode', 0, 'stdout', 'fertig')),
                        '2026-12-01T00:00:00.0000000Z'
                    FROM run_checkpoints c
                    WHERE c.run_id = NEW.run_id AND json_extract(c.checkpoint_json, '$.pendingProposalId') IS NOT NULL;
                END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        internal static object Text(string content) => new
        {
            choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } },
            usage = new { prompt_tokens = 128, completion_tokens = 8 },
        };

        internal static object Calls(params LmToolCall[] calls) => new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        role = "assistant", content = (string?)null,
                        tool_calls = calls.Select(static call => new
                        {
                            id = call.Id, type = "function",
                            function = new { name = ModelRuntimeClient.ToTransportToolName(call.Name), arguments = call.Arguments.GetRawText() },
                        }).ToArray(),
                    },
                    finish_reason = "tool_calls",
                },
            },
            usage = new { prompt_tokens = 128, completion_tokens = 8 },
        };

        public void Dispose() { _services.Dispose(); _http.Dispose(); _context.Dispose(); }
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal const string Model = "coding/qwen3.8-27b~background-processes";
        private static readonly string[] Tags = ["missum-context-train:32768", "missum-reasoning-mode:llama-native",
            "missum-reasoning-levels:none|low|high", "missum-reasoning-default:high"];
        internal List<JsonElement> MainBodies { get; } = [];
        internal Queue<object> Responses { get; } = new();
        internal Func<Task>? BeforeResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models") return Response(new { data = new[]
                { new { id = Model, tags = Tags, status = new { value = "loaded" } } } });
            if (path == "/props") return Response(new { default_generation_settings = new { n_ctx = 32768 } });
            if (path == "/models/load") return Response(new { success = true });
            if (path.StartsWith("/sessions/", StringComparison.Ordinal)) return Response(new { status = "resident" });
            if (path == "/v1/chat/completions/input_tokens") return Response(new { input_tokens = 128 });
            if (path != "/v1/chat/completions") throw new InvalidOperationException("Unexpected native endpoint: " + path);
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
            MainBodies.Add(body);
            if (BeforeResponse is { } before) { BeforeResponse = null; await before(); }
            if (Responses.Count == 0) throw new InvalidOperationException("No scripted model response left.");
            return Response(Responses.Dequeue());
        }

        private static HttpResponseMessage Response(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private sealed class ResultEndpointFixture : IAsyncDisposable
    {
        private readonly TestServerContext _context = new();
        private readonly ServiceProvider _services;
        private readonly RequestDelegate _route;
        public RunRepository Repository { get; }
        public RunWorkChannel Queue { get; } = new();

        public ResultEndpointFixture()
        {
            Repository = new RunRepository(_context.Database, new RunEventNotifier());
            _services = new ServiceCollection().AddLogging().AddRouting()
                .AddSingleton(Repository).AddSingleton(Queue)
                .AddSingleton(new ServerRuntimeState(_context.WrappedOptions)).BuildServiceProvider();
            var routes = new RouteBuilder(_services);
            GatewayEndpoints.Map(routes);
            _route = Assert.Single(routes.DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(),
                endpoint => endpoint.RoutePattern.RawText == "/v1/runs/{runId}/client-tool-results").RequestDelegate!;
        }

        public async Task<int> SubmitAsync(string run, ClientToolResult result)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(result, MissumAiProtocol.CreateJsonOptions());
            var http = new DefaultHttpContext { RequestServices = _services };
            http.Request.Method = "POST";
            http.Request.Path = $"/v1/runs/{run}/client-tool-results";
            http.Request.RouteValues["runId"] = run;
            http.Request.ContentType = "application/json";
            http.Request.ContentLength = body.Length;
            await using var request = new MemoryStream(body);
            await using var response = new MemoryStream();
            http.Request.Body = request;
            http.Response.Body = response;
            await new ProblemDetailsMiddleware(_route).InvokeAsync(http, _services.GetRequiredService<ServerRuntimeState>());
            return http.Response.StatusCode;
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            _context.Dispose();
        }
    }

    private sealed class RouteBuilder(IServiceProvider services) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider { get; } = services;
        public ICollection<EndpointDataSource> DataSources { get; } = new List<EndpointDataSource>();
        public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(ServiceProvider);
    }
}
