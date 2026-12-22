using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.App.Services.Extensions;
using Missum.Core.Extensions;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>Tools that count as reading must not change the project of a subagent that may only look at it.</summary>
public sealed class SubagentLocalToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "missum-subagent-tools-" + Guid.NewGuid().ToString("N"));
    private string Project => Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, true)]
    [InlineData(false, null)]
    [InlineData(false, true)]
    public async Task ReadingSubagentOnlyLooksAtBlenderWindows(bool keepProjectUnchanged, bool? connect)
    {
        var catalog = new ExtensionActionCatalog();
        catalog.Register(BlenderIntegrationTests.ReadBlenderManifest());
        var runtime = new RecordingRuntime();
        var broker = new LocalToolBroker(null!, null!, null!, EmptyChatRepository.Create(), catalog, runtime);
        var arguments = connect is { } value ? JsonSerializer.SerializeToElement(new { connect = value }) : JsonSerializer.SerializeToElement(new { });

        var result = await broker.ExecuteForAgentAsync(Proposal("blender.status", arguments), Guid.NewGuid(), null, Project,
            runAction: PromptTriggerAction.Coding, researchActorAgentId: "child", keepProjectUnchanged: keepProjectUnchanged);

        Assert.Equal("completed", result.Status);
        Assert.Equal(keepProjectUnchanged ? "{\"connect\":false}" : arguments.GetRawText(), runtime.Arguments.GetRawText());
        Assert.Equal(keepProjectUnchanged, result.Result.TryGetProperty("accessNote", out _));
    }

    [Theory]
    [InlineData("selfimprovement.status", ToolRiskClass.ReadOnly, false)]
    [InlineData("selfimprovement.build", ToolRiskClass.Process, true)]
    public async Task PlanModeLooksAtSelfImprovementButDoesNotBuild(string name, ToolRiskClass risk, bool refused)
    {
        var broker = new LocalToolBroker(null!, null!, null!, EmptyChatRepository.Create());
        var arguments = refused ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.SerializeToElement(new { candidateId = Guid.NewGuid().ToString("N") });
        var result = await broker.ExecuteForAgentAsync(new("p", "r", name, arguments, risk, "Test", DateTimeOffset.UtcNow.AddMinutes(1)),
            Guid.NewGuid(), null, Project, runAction: PromptTriggerAction.PlanMode);
        Assert.NotEqual("completed", result.Status);
        // Status is judged by the project alone; building is part of the implementation.
        Assert.Equal(refused, result.Message!.Contains("Planmodus", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlanModeOnlyLooksAtBlenderWindows()
    {
        var catalog = new ExtensionActionCatalog();
        catalog.Register(BlenderIntegrationTests.ReadBlenderManifest());
        var runtime = new RecordingRuntime();
        var broker = new LocalToolBroker(null!, null!, null!, EmptyChatRepository.Create(), catalog, runtime);

        var result = await broker.ExecuteForAgentAsync(Proposal("blender.status", JsonSerializer.SerializeToElement(new { connect = true })),
            Guid.NewGuid(), null, Project, runAction: PromptTriggerAction.PlanMode);

        Assert.Equal("completed", result.Status);
        Assert.Equal("{\"connect\":false}", runtime.Arguments.GetRawText());
        Assert.Contains("Planmodus", result.Result.GetProperty("accessNote").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadingSubagentCopiesNoImageIntoTheProject(bool keepProjectUnchanged)
    {
        var project = Project;
        var outside = Path.Combine(_root, "outside.png");
        await File.WriteAllBytesAsync(outside, [1, 2, 3]);
        // Without a connection the upload fails; what happens in the project comes before it.
        var broker = new LocalToolBroker(null!, null!, null!, EmptyChatRepository.Create());

        await broker.ExecuteForAgentAsync(Proposal(WorkspaceTools.ImageInput, JsonSerializer.SerializeToElement(new { operation = "file", path = outside })),
            Guid.NewGuid(), null, project, runAction: PromptTriggerAction.Coding, researchActorAgentId: "child",
            keepProjectUnchanged: keepProjectUnchanged);

        Assert.Equal(!keepProjectUnchanged, File.Exists(Path.Combine(project, "assets", "images", "outside.png")));
    }

    [Fact]
    public async Task SubagentReachesTheSelfImprovementOfItsProject()
    {
        // An exported source tree without Git belongs to no project.
        if (!SelfImprovementTool.Allows(SelfImprovementTool.Repository)) return;
        var broker = new LocalToolBroker(null!, null!, null!, EmptyChatRepository.Create());
        var result = await broker.ExecuteForAgentAsync(Proposal("selfImprovement.status",
                JsonSerializer.SerializeToElement(new { candidateId = Guid.NewGuid().ToString("N") })),
            Guid.NewGuid(), null, SelfImprovementTool.Repository, runAction: PromptTriggerAction.Coding, researchActorAgentId: "child",
            keepProjectUnchanged: true);
        Assert.Contains("Build-Kandidat wurde nicht gefunden", result.Message, StringComparison.Ordinal);
    }

    private static ToolProposal Proposal(string name, JsonElement arguments) => new("proposal-1", "run-1", name, arguments,
        ToolRiskClass.ReadOnly, "Test", DateTimeOffset.UtcNow.AddMinutes(1));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class RecordingRuntime : IExtensionRuntimeService
    {
        public JsonElement Arguments { get; private set; }

        public string? GetDisabledReason(string actionId, string? workspaceRoot) => null;

        public Task<JsonElement> InvokeAsync(string actionId, JsonElement arguments, string? workspaceRoot, string? modelToolName = null,
            CancellationToken cancellationToken = default)
        {
            Arguments = arguments.Clone();
            return Task.FromResult(JsonSerializer.SerializeToElement(new { tool = modelToolName }));
        }
    }
}
