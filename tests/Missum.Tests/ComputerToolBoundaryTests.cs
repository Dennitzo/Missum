using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class ComputerToolBoundaryTests
{
    private static ToolProposal Proposal(string name, object args, ToolRiskClass risk) => new(
        "proposal-1", "run-1", name, JsonSerializer.SerializeToElement(args), risk,
        "Test", DateTimeOffset.UtcNow.AddMinutes(1));

    [Fact]
    public async Task DesktopStepsNeedTheComputerUseSelection()
    {
        // Web pages belong to every run; programs on the desktop only to runs that selected Computer-Use.
        using var desktop = new ComputerDesktopBroker(new ComputerDesktopBrokerTests.FakeApproval(), new ComputerDesktopBrokerTests.FakePlatform());
        var broker = new LocalToolBroker(null!, null!, null!, EmptyChatRepository.Create(), computerDesktop: desktop);
        foreach (var proposal in new[]
        {
            Proposal("computer.observe", new { scope = "desktop" }, ToolRiskClass.ReadOnly),
            Proposal("computer.act", new { kind = "launch", target = "notepad" }, ToolRiskClass.LocalMutation),
            Proposal("computer.act", new { kind = "window", windowAction = "focus", windowId = "1" }, ToolRiskClass.LocalMutation),
        })
        {
            var result = await broker.ExecuteForAgentAsync(proposal, Guid.NewGuid(), null, runAction: PromptTriggerAction.Coding);
            Assert.NotEqual("completed", result.Status);
            Assert.Contains("nicht freigegeben", result.Message ?? JsonSerializer.Serialize(result.Result));
        }
        // The same for a subagent: what counts is the selection of its chat, not which agent calls.
        var child = await broker.ExecuteForAgentAsync(Proposal("computer.act", new { kind = "launch", target = "notepad" }, ToolRiskClass.LocalMutation),
            Guid.NewGuid(), null, runAction: PromptTriggerAction.Coding, researchActorAgentId: "agent-1");
        Assert.Contains("nicht freigegeben", child.Message ?? JsonSerializer.Serialize(child.Result));
    }

    [Fact]
    public void EveryRunWithComputerUseSelectedMayUseComputerToolsNextToOtherTools()
    {
        Assert.True(MissumAiAssistantService.AllowsComputerTools("builtin.computer/use"));
        Assert.False(MissumAiAssistantService.AllowsComputerTools("builtin.coding/run"));
        Assert.False(MissumAiAssistantService.AllowsComputerTools((string?)null));
        // An Unreal run with desktop control selected next to it carries both tool sets.
        var run = new MissumAiRunRecord(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), PromptTriggerAction.Coding, "key", null, 0,
            "running", null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, ExtensionActionId: MissumAiAssistantService.UnrealActionId,
            AdditionalActionIds: "builtin.computer/use");
        Assert.True(MissumAiAssistantService.AllowsComputerTools(run));
        Assert.False(MissumAiAssistantService.AllowsComputerTools(run with { AdditionalActionIds = null }));
    }

    [Fact]
    public async Task ComputerRunDoesNotLockOtherLocalTools()
    {
        // Computer-Use is not an isolated area: other local tools are not refused because desktop
        // control is active (this proposal fails later only for its own missing test services).
        var broker = new LocalToolBroker(null!, null!, null!, EmptyChatRepository.Create());
        var result = await broker.ExecuteForAgentAsync(Proposal("coding.command", new { command = "ignored" }, ToolRiskClass.Process),
            Guid.NewGuid(), null, runAction: PromptTriggerAction.Coding, computerUseEnabled: true);
        Assert.DoesNotContain("gesperrt", result.Message ?? "");
    }

    [Fact]
    public async Task ComputerToolsWorkOutsideCodexRunsWhenTheRunSelectedThem()
    {
        var broker = new LocalToolBroker(null!, null!, null!, EmptyChatRepository.Create());
        var result = await broker.ExecuteForAgentAsync(Proposal("computer.observe", new { }, ToolRiskClass.ReadOnly),
            Guid.NewGuid(), null, runAction: PromptTriggerAction.Extension, computerUseEnabled: true);
        // No mode refusal; it only fails here because the test broker has no desktop service.
        Assert.DoesNotContain("nicht freigegeben", result.Message ?? "");
    }

    [Fact]
    public void ValidatesRiskClassAndUnexpectedComputerArguments()
    {
        LocalToolBroker.ValidateProposal(Proposal("computer.observe", new { }, ToolRiskClass.ReadOnly));
        LocalToolBroker.ValidateProposal(Proposal("computer.observe", new { scope = "window" }, ToolRiskClass.ReadOnly));
        Assert.Throws<InvalidDataException>(() => LocalToolBroker.ValidateProposal(
            Proposal("computer.observe", new { scope = "screen" }, ToolRiskClass.ReadOnly)));
        Assert.Throws<InvalidDataException>(() => LocalToolBroker.ValidateProposal(
            Proposal("computer.observe", new { unrelated = true }, ToolRiskClass.ReadOnly)));
        Assert.Throws<InvalidDataException>(() => LocalToolBroker.ValidateProposal(
            Proposal("computer.act", new { observationId = "frame", kind = "click" }, ToolRiskClass.ReadOnly)));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080", true)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("https://example.com", false)]
    [InlineData("http://192.0.2.1:8080", false)]
    public void DesktopImagesRequireGatewayOnThisHost(string uri, bool expected) =>
        Assert.Equal(expected, ComputerLocalEndpoint.IsLocal(new Uri(uri)));
}
