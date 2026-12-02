using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class ClientToolProgressTests
{
    private static JsonElement J(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    [Fact]
    public async Task ProgressIsRevisionedIdempotentAndBoundToItsOwnedPendingCommand()
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;
        var other = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;
        var proposal = Proposal(run);
        await repository.SaveToolProposalAsync(proposal);
        var first = new ClientToolProgress(proposal.ProposalId, 1, 5000, "Schritt eins", "", false, 123, 4000, 1024, 1000, 12);

        Assert.False((await repository.SaveClientToolProgressAsync(run, first)).StopRequested);
        Assert.False((await repository.SaveClientToolProgressAsync(run, first)).StopRequested);
        var latest = first with { Revision = 2, ElapsedMilliseconds = 10000, Stdout = "Schritt zwei" };
        await repository.SaveClientToolProgressAsync(run, latest);
        await repository.SaveClientToolProgressAsync(run, first); // delayed heartbeat is ignored
        Assert.Equal(latest, await repository.GetClientToolProgressAsync(run, proposal.ProposalId));
        Assert.Null(await repository.GetClientToolProgressAsync(other, proposal.ProposalId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveClientToolProgressAsync(other, latest));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.RequestClientToolStopAsync(other, proposal.ProposalId, "Fremder Prozess"));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveClientToolProgressAsync(run, latest with { Stdout = "anderer Inhalt" }));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveClientToolProgressAsync(run, latest with { Revision = 3, ElapsedMilliseconds = 9000 }));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveClientToolProgressAsync(run, latest with { Revision = 3, ProcessId = 456 }));
    }

    [Fact]
    public async Task StopIsDurableAndAppliesOnlyToTheCommandWithoutCancellingItsRun()
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;
        var proposal = Proposal(run);
        await repository.SaveToolProposalAsync(proposal);
        var first = new ClientToolProgress(proposal.ProposalId, 1, 5000, "", "", false);
        await repository.SaveClientToolProgressAsync(run, first);
        Assert.True(await repository.RequestClientToolStopAsync(run, proposal.ProposalId, "Der Prozess meldet einen Fehler."));
        var reopened = new RunRepository(environment.Database, new RunEventNotifier());
        var response = await reopened.SaveClientToolProgressAsync(run, first with { Revision = 2, ElapsedMilliseconds = 10000 });
        Assert.True(response.StopRequested);
        Assert.Equal("Der Prozess meldet einen Fehler.", response.Reason);
        Assert.Equal(RunState.Queued, (await reopened.GetAsync(run))!.State);
        await reopened.SaveClientToolResultAsync(run, new(proposal.ProposalId, "failed", J("""{"success":false,"cancelled":true}""")));
        Assert.False(await reopened.RequestClientToolStopAsync(run, proposal.ProposalId, "Abschlussrennen"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SaveClientToolProgressAsync(run, first with { Revision = 3 }));
    }

    [Theory]
    [InlineData(null, 3_600)]
    [InlineData(0, 3_600)]
    [InlineData(600, 600)]
    [InlineData(100_000, 7_200)]
    public async Task ProcessesBeyondTheirRuntimeLimitAreStoppedWithAReason(int? timeoutSeconds, int limitSeconds)
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;
        var arguments = timeoutSeconds is { } seconds
            ? $$"""{"executable":"python","arguments":["check.py"],"timeoutSeconds":{{seconds}}}"""
            : """{"executable":"python","arguments":["check.py"]}""";
        var proposal = Proposal(run) with { Arguments = J(arguments) };
        await repository.SaveToolProposalAsync(proposal);
        var graceEnd = (limitSeconds + 60) * 1000L;

        var inLimit = new ClientToolProgress(proposal.ProposalId, 1, graceEnd, "", "", false);
        Assert.False((await repository.SaveClientToolProgressAsync(run, inLimit)).StopRequested);
        var response = await repository.SaveClientToolProgressAsync(run, inLimit with { Revision = 2, ElapsedMilliseconds = graceEnd + 1 });

        Assert.True(response.StopRequested);
        Assert.Contains($"länger als {limitSeconds / 60} Minuten", response.Reason, StringComparison.Ordinal);
        Assert.Equal(RunState.Queued, (await repository.GetAsync(run))!.State);
    }

    [Theory]
    [InlineData(0L, 3_600)]
    [InlineData(-5L, 3_600)]
    [InlineData(30L, 30)]
    [InlineData(7_200L, 7_200)]
    [InlineData(long.MaxValue, 7_200)]
    public void EffectiveProcessLimitUsesTheDefaultAndNeverExceedsTwoHours(long requested, int expected) =>
        Assert.Equal(expected, ClientProcessLimits.EffectiveSeconds(requested));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HumanSteeringStopsOnlyThePendingCommandBeforeApplyingTheNewPrompt(bool progressBeforeSteering)
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var request = Request() with { SessionId = "steering-command" };
        var run = (await repository.CreateAsync(request, null)).Snapshot.RunId;
        var proposal = Proposal(run);
        await repository.SaveToolProposalAsync(proposal);
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0,
            PendingProposalId: proposal.ProposalId, PendingToolCallId: "command-call"));
        await repository.UpdateStateAsync(run, RunState.WaitingForClient);
        var first = new ClientToolProgress(proposal.ProposalId, 1, 5000, "", "", false, ProcessId: 123);
        if (progressBeforeSteering)
            Assert.False((await repository.SaveClientToolProgressAsync(run, first)).StopRequested);

        await repository.AcceptSteeringAsync(run,
            new("steering-command", "human-input", "Schreibe das Python-Skript effizienter und starte es anschließend neu."));
        if (progressBeforeSteering)
            Assert.True(await repository.RequestPendingCommandStopForSteeringAsync(run));

        var response = await repository.SaveClientToolProgressAsync(run,
            progressBeforeSteering ? first : first with { Revision = 1 });
        Assert.True(response.StopRequested);
        Assert.Contains("umgelenkt", response.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RunState.WaitingForClient, (await repository.GetAsync(run))!.State);
        Assert.Single(await repository.GetPendingSteeringAsync(run));
    }

    [Fact]
    public async Task ProgressCannotControlOtherToolsOrTerminalRunsAndRejectsInvalidMetrics()
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;
        await repository.SaveToolProposalAsync(Proposal(run) with { Name = ClientToolNames.CodingRead });
        var observation = new ClientToolProgress("command", 1, 5000, "", "", false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveClientToolProgressAsync(run, observation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.RequestClientToolStopAsync(run, observation.ProposalId, "Falsches Werkzeug"));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveClientToolProgressAsync(run, observation with { Stdout = new string('x', RunRepository.MaximumCommandProgressCharacters + 1) }));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveClientToolProgressAsync(run, observation with { CpuMilliseconds = double.NaN }));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveClientToolProgressAsync(run, observation with { LastOutputElapsedMilliseconds = 6000 }));
    }

    [Fact]
    public async Task HeartbeatsWakeTheWaitingRunOnlyForItsBackgroundGraceOrADueMonitoringCheck()
    {
        using var environment = new TestServerContext();
        var repository = new RunRepository(environment.Database, new RunEventNotifier());
        var run = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;
        var proposal = Proposal(run);
        await repository.SaveToolProposalAsync(proposal);
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: proposal.ProposalId));
        await repository.UpdateStateAsync(run, RunState.WaitingForClient);
        await repository.SaveClientToolProgressAsync(run, new(proposal.ProposalId, 1, 5000, "", "", false));
        Assert.False(await repository.TryQueueClientToolProgressAsync(run, "unrelated"));
        Assert.False(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));
        // Every few seconds a heartbeat arrives. A resume that can only re-suspend is
        // pointless and widened the result race that stranded runs in Queued.
        await repository.SaveClientToolProgressAsync(run, new(proposal.ProposalId, 2, 30000, "", "", false));
        Assert.False(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));
        await repository.SaveClientToolProgressAsync(run, new(proposal.ProposalId, 3, CommandMonitoringPolicy.FirstCheckMilliseconds, "", "", false));
        Assert.True(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));
        Assert.False(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));
        Assert.Equal(RunState.Queued, (await repository.GetAsync(run))!.State);
        await repository.UpdateStateAsync(run, RunState.WaitingForClient);
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: proposal.ProposalId,
            CommandMonitoring: new(proposal.ProposalId, 3, DateTimeOffset.UtcNow, [])));
        await repository.SaveClientToolProgressAsync(run, new(proposal.ProposalId, 4, CommandMonitoringPolicy.FirstCheckMilliseconds + 60_000, "", "", false));
        Assert.False(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: proposal.ProposalId,
            CommandMonitoring: new(proposal.ProposalId, 3, DateTimeOffset.UtcNow - CommandMonitoringPolicy.CheckInterval - TimeSpan.FromSeconds(1), [])));
        Assert.True(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));

        // A detachable pending process wakes its run once its background grace period has passed.
        await repository.UpdateStateAsync(run, RunState.WaitingForClient);
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: proposal.ProposalId,
            PendingDetachAt: DateTimeOffset.UtcNow.AddSeconds(8)));
        await repository.SaveClientToolProgressAsync(run, new(proposal.ProposalId, 5, CommandMonitoringPolicy.FirstCheckMilliseconds + 400_000, "", "", false));
        Assert.False(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, PendingProposalId: proposal.ProposalId,
            PendingDetachAt: DateTimeOffset.UtcNow.AddSeconds(-1)));
        Assert.True(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));

        // Once detached it is no longer the pending dispatch and never wakes the run.
        await repository.UpdateStateAsync(run, RunState.WaitingForClient);
        await repository.SaveCheckpointAsync(run, new([], 0, 0, 0, 0, WaitingForBackground: true,
            BackgroundProcesses: [Background(proposal)]));
        await repository.SaveClientToolProgressAsync(run, new(proposal.ProposalId, 6, CommandMonitoringPolicy.FirstCheckMilliseconds + 800_000, "", "", false));
        Assert.False(await repository.TryQueueClientToolProgressAsync(run, proposal.ProposalId));

        // A terminal run answers its still running own processes with a stop.
        await repository.UpdateStateAsync(run, RunState.Cancelled);
        Assert.False(await repository.RequestClientToolStopAsync(run, proposal.ProposalId, "Lauf bereits beendet"));
        var stop = await repository.SaveClientToolProgressAsync(run, new(proposal.ProposalId, 7, 2_000_000, "", "", false));
        Assert.True(stop.StopRequested);
        Assert.Contains("beendet", stop.Reason, StringComparison.Ordinal);
        var foreignRun = (await repository.CreateAsync(Request(), null)).Snapshot.RunId;
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveClientToolProgressAsync(
            foreignRun, new(proposal.ProposalId, 8, 2_000_000, "", "", false)));
    }

    private static BackgroundProcessCheckpoint Background(ToolProposal proposal) => new(proposal.ProposalId,
        new("command-call", proposal.Name, proposal.Arguments), 0, 0, DateTimeOffset.UtcNow, "python check.py");

    private static RunRequest Request() => new(MissumAiProtocol.Version, RunMode.Coding,
        [new("user", [new("text", Text: "Prüfe den Prozess.")])], ClientCapabilities: ["coding", "coding.process"], CodingOptions: new());
    private static ToolProposal Proposal(string run) => new("command", run, ClientToolNames.CodingCommand,
        J("""{"executable":"python","arguments":["check.py"]}"""), ToolRiskClass.Process, "Prüfung", DateTimeOffset.UtcNow.AddDays(1));
}
