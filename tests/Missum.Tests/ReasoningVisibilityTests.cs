using System.Collections.Concurrent;
using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>"Denkprozess anzeigen": reasoning text streams as muted answer text and is read aloud.</summary>
public sealed class ReasoningVisibilityTests
{
    private static JsonElement Step(string id, string tool, string status, int offset, string detail) =>
        JsonSerializer.SerializeToElement(new { id, tool, status, contentOffset = offset, detail });

    private static string Tool(NativeActivityProjection.Entry item) => item.Step.GetProperty("tool").GetString()!;

    [Fact]
    public void VisibleReasoningIsOutputInsteadOfTheThinkingRow()
    {
        JsonElement[] steps = [Step("r", "assistant.reasoning", "running", 0, "Ich prüfe zuerst die Annahmen.")];
        // Off (the default): the reasoning stays private and the tail shows "Denke nach".
        Assert.Equal("assistant.activity", Tool(Assert.Single(NativeActivityProjection.Build(steps, true, 0, waitingForModel: true))));
        // On: the reasoning is its own entry and no "Denke nach" row stands beside it, even while the model works.
        var reasoning = Assert.Single(NativeActivityProjection.Build(steps, true, 0, waitingForModel: true, showReasoning: true));
        Assert.Equal("reasoning:r", reasoning.Key);
        Assert.Equal("activity:start", reasoning.ReplacesKey);
        // The answer that follows comes after it, in order.
        var withAnswer = NativeActivityProjection.Build([Step("r", "assistant.reasoning", "completed", 0, "Gedanke.")], true, 12,
            showReasoning: true);
        Assert.Equal(["reasoning:r", "source:0"], withAnswer.Select(static entry => entry.Key));
        // Reasoning without text (before its first fragment) still shows the thinking row.
        Assert.Equal("assistant.activity", Tool(Assert.Single(NativeActivityProjection.Build(
            [Step("r", "assistant.reasoning", "running", 0, "")], true, 0, waitingForModel: true, showReasoning: true))));
    }

    [Fact]
    public void GrowingReasoningRepublishesOnlyWhileVisible()
    {
        NativeChatRenderInput Input(string reasoning, bool show) => new("", [Step("r", "assistant.reasoning", "running", 0, reasoning)], [],
            "streaming", false, true, showReasoning: show);
        Assert.True(Input("Erster", false).Equivalent(Input("Erster Gedanke", false)));
        Assert.False(Input("Erster", true).Equivalent(Input("Erster Gedanke", true)));
        Assert.True(Input("Erster", true).CanPublishBefore(Input("Erster Gedanke", true)));
        Assert.False(Input("Erster", true).CanPublishBefore(Input("Anderer Gedanke", true)));
        Assert.False(Input("Erster", false).Equivalent(Input("Erster", true)));
    }

    [Fact]
    public async Task VisibleReasoningIsReadAloudBeforeTheAnswer()
    {
        var initial = new ChatMessage(Guid.NewGuid(), Guid.NewGuid(), ChatRole.Assistant, "", MessageStatus.Streaming,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var spoken = new ConcurrentQueue<SpeechStreamingChunk>();
        using (var session = new SpeechStreamingSession(initial, (chunk, _) => { spoken.Enqueue(chunk); return Task.CompletedTask; })
               { ReadsReasoning = true })
        {
            var running = new AssistantToolStep("reasoning-1", MissumAiAssistantService.ReasoningStepTool, "running",
                "Ich prüfe zuerst die Annahmen. Dann rechne ich");
            session.Observe(new(MissumAiAssistantUpdateKind.Status, initial with { ToolSteps = [running] }, ToolStep: running));
            var done = running with { Status = "completed", Detail = running.Detail + " nach." };
            var answered = initial with { Content = "Das Ergebnis ist 4.", ToolSteps = [done] };
            session.Observe(new(MissumAiAssistantUpdateKind.Status, answered with { Content = "" }, ToolStep: done));
            session.Observe(new(MissumAiAssistantUpdateKind.Completed, answered));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        var chunks = spoken.ToArray();
        Assert.Equal("Ich prüfe zuerst die Annahmen.", chunks[0].Text.Trim());
        Assert.Equal("reasoning-1", chunks[0].SourceStepId);
        Assert.Contains(chunks, chunk => chunk.SourceStepId == "reasoning-1" && chunk.Text.Contains("Dann rechne ich nach.", StringComparison.Ordinal));
        Assert.StartsWith("Das Ergebnis ist", chunks[^1].Text.Trim(), StringComparison.Ordinal);
        Assert.Null(chunks[^1].SourceStepId);

        // Off: the same updates read only the answer.
        var quiet = new ConcurrentQueue<SpeechStreamingChunk>();
        using (var session = new SpeechStreamingSession(initial, (chunk, _) => { quiet.Enqueue(chunk); return Task.CompletedTask; }))
        {
            var step = new AssistantToolStep("reasoning-1", MissumAiAssistantService.ReasoningStepTool, "completed", "Privater Gedanke.");
            session.Observe(new(MissumAiAssistantUpdateKind.Status, initial with { ToolSteps = [step] }, ToolStep: step));
            session.Observe(new(MissumAiAssistantUpdateKind.Completed, initial with { Content = "Antwort.", ToolSteps = [step] }));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal("Antwort.", Assert.Single(quiet).Text.Trim());
    }
}
