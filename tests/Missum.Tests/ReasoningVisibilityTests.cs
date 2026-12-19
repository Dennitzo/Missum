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
        // Sealed reasoning at the tail (the model now writes a tool call): "Denke nach" follows the reasoning text.
        var sealedTail = NativeActivityProjection.Build([Step("r", "assistant.reasoning", "completed", 0, "Gedanke.")], true, 0,
            showReasoning: true);
        Assert.Equal(["reasoning:r", "activity:after:r"], sealedTail.Select(static entry => entry.Key));
        Assert.Equal("assistant.activity", Tool(sealedTail[^1]));
        // Not after the run ended.
        Assert.Equal("reasoning:r", Assert.Single(NativeActivityProjection.Build(
            [Step("r", "assistant.reasoning", "completed", 0, "Gedanke.")], false, 0, showReasoning: true)).Key);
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
    public async Task ReadAloudSpeaksOnlyTheAnswerNeverTheReasoning()
    {
        var initial = new ChatMessage(Guid.NewGuid(), Guid.NewGuid(), ChatRole.Assistant, "", MessageStatus.Streaming,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        // Streaming reasoning, then the answer: only the answer is spoken, whatever "Denkprozess anzeigen" says.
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


    [Fact]
    public void ReasoningThatASwitchBringsInIsShownAtOnceAndOnlyLaterTextReveals()
    {
        const double now = 5_000;
        // Opening a conversation: everything was written before.
        Assert.True(double.IsNegativeInfinity(Missum.App.Pages.NativeAssistantPage.KnownSinceStamp(true, false, now)));
        // "Denkprozess anzeigen" switched on during a run: the whole reasoning so far arrives in one publication.
        // It must not be revealed from its start (one fade per piece, all at once).
        Assert.True(double.IsNegativeInfinity(Missum.App.Pages.NativeAssistantPage.KnownSinceStamp(false, true, now)));
        // A section the model writes while the reader watches reveals at reading pace.
        Assert.Equal(now, Missum.App.Pages.NativeAssistantPage.KnownSinceStamp(false, false, now));
    }

    [Fact]
    public void HiddenReasoningReachesTheWindowOnlyAtItsStartAndEnd()
    {
        var filter = new HiddenReasoningUpdates();
        var message = Guid.NewGuid();
        AssistantToolStep Reasoning(string status, string text) => new("r", MissumAiAssistantService.ReasoningStepTool, status, text);
        // Off: the first piece announces the step, the following pieces stay away from the window.
        Assert.False(filter.Skips(message, Reasoning("running", "A"), reasoningVisible: false));
        Assert.True(filter.Skips(message, Reasoning("running", "AB"), reasoningVisible: false));
        // Switched on during the step: every piece passes with the whole text so far.
        Assert.False(filter.Skips(message, Reasoning("running", "ABC"), reasoningVisible: true));
        Assert.True(filter.Skips(message, Reasoning("running", "ABCD"), reasoningVisible: false));
        // The end always passes; other tools and subagent reasoning are never held back.
        Assert.False(filter.Skips(message, Reasoning("completed", "ABCDE"), reasoningVisible: false));
        Assert.False(filter.Skips(message, new("t", "coding.read", "running", null), reasoningVisible: false));
        Assert.False(filter.Skips(message, new("t", "coding.read", "running", null), reasoningVisible: false));
        var subagent = Reasoning("running", "S") with { AgentId = "agent-1" };
        Assert.False(filter.Skips(message, subagent, reasoningVisible: false));
        Assert.False(filter.Skips(message, subagent, reasoningVisible: false));
    }
}
