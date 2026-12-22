using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App;
using Missum.App.Pages;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class SubagentPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("subagent", "read", "Subagent", "Lesen")]
    [InlineData("subagent", "read+run", "Subagent", "Lesen + Ausführen")]
    [InlineData("subagent", "edit", "Subagent", "Bearbeiten")]
    [InlineData("subagent", null, "Subagent", "Bearbeiten")]
    [InlineData("subagent", "unknown", "Subagent", "Lesen")]
    [InlineData("computer-use", null, "Computer-Use")]
    [InlineData("deepResearch", null, "Deep Research")]
    public void BadgesNameTheKindAndTheAccessThatApplies(string kind, string? access, params string[] expected) =>
        Assert.Equal(expected, SubagentPresentation.Badges(kind, access, SubagentActivity.None));

    [Theory]
    [InlineData("subagent", true, "parallel", true, false, false, "Parallel · GPU 1")]
    [InlineData("subagent", true, "sequential", true, true, false, "Hauptagent pausiert")]
    [InlineData("computer-use", true, "sequential", true, true, false, "Hauptagent pausiert")]
    // The main agent went on without the child, which now has no turn.
    [InlineData("subagent", true, "sequential", true, false, false, "Wartet")]
    [InlineData("subagent", true, "parallel", true, false, true, "Wartet")]
    [InlineData("subagent", true, null, false, true, false, "Wartet")]
    // It lost its place after it had already worked.
    [InlineData("subagent", true, "waiting", true, true, false, "Wartet")]
    // A gateway that does not report the place, although the child already works.
    [InlineData("subagent", true, null, true, true, false, null)]
    [InlineData("subagent", false, "sequential", true, true, false, null)]
    [InlineData("deepResearch", true, null, false, false, false, null)]
    public void ActivityTellsWhereARunningSubagentWorks(string kind, bool running, string? mode, bool hasGenerated,
        bool mainAgentWaits, bool sessionPaused, string? expected) =>
        Assert.Equal(expected, SubagentPresentation.ActivityLabel(
            SubagentPresentation.Activity(kind, running, mode, hasGenerated, mainAgentWaits, sessionPaused)));

    [Theory]
    [InlineData(true, "subagent.spawn", 0, true)]
    [InlineData(true, "subagent.wait", 0, true)]
    [InlineData(true, "agent.run", 0, true)]
    [InlineData(true, "coding.command", 0, false)]
    // Collecting open results at the end of the run needs no call: the child's model works later than the main agent's.
    [InlineData(true, "coding.command", 20, true)]
    [InlineData(false, "subagent.wait", 20, false)]
    public void MainAgentWaitsInItsCallOrWhileOnlyTheChildWorks(bool running, string tool, int childSeconds, bool expected) =>
        Assert.Equal(expected, SubagentPresentation.MainAgentWaits(running, [tool], Now.AddSeconds(10), Now.AddSeconds(childSeconds)));

    [Fact]
    public void EveryTextHasAnEnglishVersion()
    {
        foreach (var text in new[] { "Lesen", "Lesen + Ausführen", "Bearbeiten", "Hauptagent pausiert", "Wartet", "Auftrag", "Zugriff",
            "Ausführung", "Subagent öffnen", "Hauptagent pausiert – Subagent arbeitet", "fertig", "arbeitet", "Nicht verfügbar" })
            Assert.NotEqual(text, NativeText.GetEnglish(text));
    }

    [Fact]
    public void SpawnHeaderKeepsTaskAccessAndModeAndAgentRunOnlyItsAgent()
    {
        var step = new AssistantToolStep("spawn", "subagent.spawn", "completed",
            InputJson: "{\"task\":\"Prüfe die Tests\\nund alles andere\",\"access\":\"edit\"}",
            OutputJson: "{\"agentId\":\"a\",\"agent\":\"general\",\"access\":\"read\",\"mode\":\"parallel\"}");
        var header = AssistantToolStepHeaders.Create(step);
        Assert.Equal(("Prüfe die Tests", "general", "read", "parallel"), (header.Summary, header.Agent, header.Access, header.Mode));
        Assert.Equal("Subagent", SubagentPresentation.StepLabel(step.Tool, header.Agent));
        Assert.Equal("Lesen · Parallel · GPU 1", SubagentPresentation.StepFacts(step.Tool, header.Agent, header.Access, header.Mode));

        var computer = AssistantToolStepHeaders.Create(step with { InputJson = "{\"agent\":\"computer-use\",\"task\":\"Öffne Paint\"}", OutputJson = null });
        Assert.Equal("Computer-Use", SubagentPresentation.StepLabel(step.Tool, computer.Agent));
        Assert.Equal("", SubagentPresentation.StepFacts(step.Tool, computer.Agent, computer.Access, computer.Mode));
        // Old chats: agent.run keeps its name; calls from before the access levels add nothing.
        Assert.Equal("Computer-Use", SubagentPresentation.StepLabel("agent.run", "computer-use"));
        Assert.Equal("", SubagentPresentation.StepFacts("agent.run", "computer-use", null, "sequential"));
        Assert.Equal("", SubagentPresentation.StepFacts("subagent.spawn", null, null, null));
        Assert.Null(AssistantToolStepHeaders.Create(new("read", "coding.read", "completed", InputJson: "{\"access\":\"read\"}")).Access);
    }

    [Fact]
    public void SpawnResultShowsTheOrderBeforeTheAnswer()
    {
        var blocks = NativeToolResultFormatter.Receipt("subagent.spawn",
            JsonSerializer.SerializeToElement(new { task = "Prüfe die Tests", access = "read+run" }),
            JsonSerializer.SerializeToElement(new { status = "completed", agentId = "a", runId = "r", agent = "general", access = "read+run",
                mode = "sequential", result = "Alle Tests sind grün." }), "completed").ToArray();
        Assert.Equal(("Auftrag", "Prüfe die Tests"), (blocks[0].Title, blocks[0].Text));
        Assert.Equal(("Subagent", "Zugriff: Lesen + Ausführen\nAusführung: Hauptagent pausiert"), (blocks[1].Title, blocks[1].Text));
        Assert.Contains(blocks[2..], block => block.Text.Contains("Alle Tests sind grün.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("subagent", "read", "coding.read", ToolRiskClass.ReadOnly, true)]
    [InlineData("subagent", "read", "coding.write", ToolRiskClass.LocalMutation, false)]
    [InlineData("subagent", "read", "coding.command", ToolRiskClass.Process, false)]
    [InlineData("subagent", "read+run", "coding.command", ToolRiskClass.Process, true)]
    [InlineData("subagent", "read+run", "coding.edit", ToolRiskClass.LocalMutation, false)]
    [InlineData("subagent", "edit", "coding.edit", ToolRiskClass.LocalMutation, true)]
    [InlineData("subagent", "edit", "blender.edit", ToolRiskClass.LocalMutation, true)]
    [InlineData("subagent", null, "coding.write", ToolRiskClass.LocalMutation, true)]
    [InlineData("subagent", "edit", "computer.act", ToolRiskClass.LocalMutation, false)]
    [InlineData("subagent", "edit", "selfImprovement.build", ToolRiskClass.Process, true)]
    [InlineData("subagent", "read", "selfImprovement.build", ToolRiskClass.Process, false)]
    [InlineData("subagent", "read", "selfImprovement.status", ToolRiskClass.ReadOnly, true)]
    // Only the main run replaces the running app.
    [InlineData("subagent", "edit", "selfImprovement.apply", ToolRiskClass.Process, false)]
    [InlineData("subagent", "edit", "selfimprovement.apply", ToolRiskClass.Process, false)]
    [InlineData("computer-use", null, "computer.act", ToolRiskClass.LocalMutation, true)]
    [InlineData("computer-use", null, "coding.write", ToolRiskClass.LocalMutation, false)]
    public void LocalToolsOfASubagentAreCheckedBeforeTheyRun(string kind, string? access, string tool, ToolRiskClass risk, bool allowed)
    {
        var refusal = MissumAiAssistantService.SubagentToolRefusal(kind, access, new ToolProposal("p", "run", tool,
            JsonSerializer.SerializeToElement(new { }), risk, "Test", DateTimeOffset.UtcNow.AddMinutes(1)));
        if (allowed) { Assert.Null(refusal); return; }
        Assert.Equal(("rejected", "subagent.access_denied"), (refusal!.Status, refusal.ErrorCode));
        Assert.Contains(tool, refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(" ", true)]
    [InlineData(".", true)]
    [InlineData("./", true)]
    [InlineData("src/..", true)]
    [InlineData("SRC\\..\\. ", true)]
    [InlineData("src", true)]
    [InlineData("SRC/nested/..", true)]
    [InlineData("src/app.cs", false)]
    [InlineData("src/deleted.cs", false)]
    public void ASubagentNeverResetsAFolder(string? path, bool refused)
    {
        var proposal = new ToolProposal("p", "run", "coding.undo", path is null ? JsonSerializer.SerializeToElement(new { })
            : JsonSerializer.SerializeToElement(new { path }), ToolRiskClass.LocalMutation, "Test", DateTimeOffset.UtcNow.AddMinutes(1));
        var workspace = Directory.CreateTempSubdirectory("missum-undo-");
        try
        {
            File.WriteAllText(Path.Combine(workspace.CreateSubdirectory("src").FullName, "app.cs"), "");
            var refusal = MissumAiAssistantService.SubagentToolRefusal("subagent", "edit", proposal, workspace.FullName);
            Assert.Equal(refused ? "subagent.write_leased" : null, refusal?.ErrorCode);
        }
        finally { workspace.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("subagent.spawn", "{\"task\":\"Prüfe\"}", "failed", true)]
    [InlineData("subagent.spawn", "{\"task\":\"Prüfe\"}", "completed", false)]
    [InlineData("subagent.spawn", "{\"task\":\"Prüfe\"}", "running", false)]
    [InlineData("subagent.spawn", "{\"task\":\"Klicke\",\"agent\":\"computer-use\"}", "failed", false)]
    [InlineData("agent.run", "{\"task\":\"Klicke\",\"agent\":\"computer-use\"}", "failed", false)]
    public void OnlyTheFailedCallOfAnOrdinarySubagentStaysNextToItsRow(string tool, string inputJson, string status, bool visible)
    {
        var message = JsonSerializer.SerializeToElement(new { role = "assistant", status = "completed" });
        JsonElement[] steps =
        [
            JsonSerializer.SerializeToElement(new { id = "call", tool, status, inputJson, contentOffset = 0 }),
            JsonSerializer.SerializeToElement(new { id = "child", tool = "subagent", status, contentOffset = 0,
                outputJson = JsonSerializer.Serialize(new { agentId = "a", runId = "r", status, originToolStepId = "call" }) }),
        ];
        var keys = NativeAssistantPage.BuildLogicalBlocks(message, "", steps, [], false, []).Select(block => block.Key).ToArray();
        Assert.Contains("tool:child", keys);
        Assert.Equal(visible, keys.Contains("tool:call"));
    }
}
