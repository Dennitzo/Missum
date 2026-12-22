using Missum.App.Services;
using Missum.Core.Extensions;

namespace Missum.Tests;

public sealed class ComputerActionApprovalServiceTests
{
    [Theory]
    [InlineData("run.completed", true)]
    [InlineData("run.failed", true)]
    [InlineData("run.cancelled", true)]
    [InlineData("client.tool.proposed", false)]
    public async Task TheStatusBarEndsWithTheSubagentHoweverItEnds(string lastEvent, bool ends)
    {
        // The desktop is active for the run of the subagent, not for the one of the main agent.
        var approvals = new ComputerActionApprovalService();
        using var desktop = new ComputerDesktopBroker(approvals, null!, null, null);
        var session = Guid.NewGuid();
        desktop.Begin(session, "run-child");
        await approvals.ActivateAsync(session, "run-child", CancellationToken.None);
        MissumAiAssistantService.EndComputerUseWith(lastEvent, "computer-use", () => { desktop.End(session, "run-child"); approvals.EndRun("run-child"); });
        Assert.Equal(ends ? null : "run-child", approvals.ActiveRunFor(session));
        MissumAiAssistantService.EndComputerUseWith(lastEvent, "general", () => Assert.Fail("Ein anderer Subagent beendet Computer-Use nicht."));
    }

    private static readonly string[] ComputerToolNames = ["computer.act", "computer.observe"];
    [Fact]
    public void ComputerActionIsAvailableInEveryModeAndDeclaresBothTools()
    {
        var catalog = ExtensionActionCatalog.CreateWithBuiltIns();
        // ChatGPT, Codex and Claude Science all offer Computer-Use in the "+" menu.
        foreach (var mode in new[] { ExtensionChatMode.General, ExtensionChatMode.Coding, ExtensionChatMode.ClaudeScience })
            Assert.Contains(catalog.GetActions(mode), action => action.ActionId == BuiltInActionIds.ComputerUse);
        Assert.True(catalog.TryGetTools(BuiltInActionIds.ComputerUse, out var tools));
        Assert.Equal(ComputerToolNames, tools!.Select(tool => tool.ModelToolName).Order().ToArray());
    }

    [Fact]
    public async Task RunsOfDifferentSessionsKeepTheirOwnStopControl()
    {
        var approvals = new ComputerActionApprovalService();
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        Assert.True(await approvals.ActivateAsync(first, "run-a", CancellationToken.None));
        Assert.True(await approvals.ActivateAsync(second, "run-b", CancellationToken.None));
        // The older run still controls the desktop: its session keeps the bar and the stop button.
        Assert.Equal("run-a", approvals.ActiveRunFor(first));
        Assert.Equal("run-b", approvals.ActiveRunFor(second));
        approvals.EndRun("run-b");
        Assert.Equal("run-a", approvals.ActiveRunFor(first));
        Assert.Null(approvals.ActiveRunFor(second));
        approvals.EndRun("run-a");
        Assert.Null(approvals.ActiveRunFor(first));
    }

    [Fact]
    public async Task ActivationAndDecisionAreBoundToTheSessionRunAndRequest()
    {
        var approvals = new ComputerActionApprovalService();
        var session = Guid.NewGuid();
        Assert.True(await approvals.ActivateAsync(session, "run-a", CancellationToken.None));
        Assert.Equal("run-a", approvals.Snapshot().ActiveRun);
        Assert.Null(approvals.Snapshot().Pending);
        // Another run (also of another session) is never refused: the newest run takes over the desktop.
        Assert.True(await approvals.ActivateAsync(Guid.NewGuid(), "run-c", CancellationToken.None));
        Assert.Equal("run-c", approvals.Snapshot().ActiveRun);
        Assert.True(await approvals.ActivateAsync(session, "run-a", CancellationToken.None));

        var request = new ComputerApprovalRequest(session, "run-a", "frame-1", "click", "Editor", 20, 30, null);
        var decision = approvals.RequestAsync(request, CancellationToken.None);
        var pending = Assert.IsType<PendingComputerApproval>(approvals.Snapshot().Pending);
        Assert.False(pending.IsActivation);
        Assert.False(approvals.Decide(pending.Id, Guid.NewGuid(), "run-a", ComputerActionDecision.Execute));
        Assert.False(approvals.Decide(pending.Id, session, "run-b", ComputerActionDecision.Execute));
        Assert.False(approvals.Decide(Guid.NewGuid(), session, "run-a", ComputerActionDecision.Execute));
        Assert.True(approvals.Decide(pending.Id, session, "run-a", ComputerActionDecision.ManualDone));
        Assert.Equal(ComputerActionDecision.ManualDone, await decision);
        approvals.EndRun("run-a");
        Assert.Null(approvals.Snapshot().ActiveRun);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await approvals.RequestAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task CancellationOrRunEndCompletesPendingRequestWithoutAuthorizingInput()
    {
        var approvals = new ComputerActionApprovalService();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => approvals.ActivateAsync(Guid.NewGuid(), "run-a", cancel.Token));
        Assert.Null(approvals.Snapshot().Pending);

        var session = Guid.NewGuid();
        Assert.True(await approvals.ActivateAsync(session, "run-b", CancellationToken.None));
        var request = new ComputerApprovalRequest(session, "run-b", "frame-1", "click", "Editor", 20, 30, null);
        var decision = approvals.RequestAsync(request, CancellationToken.None);
        var pending = approvals.Snapshot().Pending!;
        approvals.EndRun("run-b");
        Assert.Equal(ComputerActionDecision.Cancel, await decision);
        Assert.False(approvals.Decide(pending.Id, session, "run-b", ComputerActionDecision.Execute));
        Assert.Null(approvals.Snapshot().ActiveRun);
        Assert.False(await approvals.ActivateAsync(session, "run-b", CancellationToken.None));
    }
}
