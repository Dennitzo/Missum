using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Controls;
using Missum.App.Pages;
using Missum.App.Services;
using Missum.App.ViewModels;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Missum.Tests;

public sealed class SubagentChatStateTests
{
    // Larger than any inline receipt (and than the former 2 MiB step limit), without allocating 64 MiB per test.
    private const int LargeTranscriptCharacters = 2_097_152 + 4096;
    [Theory]
    [InlineData(RunState.Completed, "completed")]
    [InlineData(RunState.Cancelled, "cancelled")]
    [InlineData(RunState.Failed, "failed")]
    public void ParentTerminationWinsOverLaterChildClockAndFinalizesVisibleToolSteps(RunState state, string status)
    {
        var child = Child();
        child = child with
        {
            AssistantMessage = child.AssistantMessage with
            {
                Revision = 8, UpdatedAt = Start.AddSeconds(10), Content = "Vollständiger Zwischenstand.",
                ToolSteps = [new("reasoning", "assistant.reasoning", "running", "Geprüfter Gedankengang.",
                    UpdatedAt: Start.AddSeconds(10))],
            },
        };
        static JsonElement Dto(ChatMessage message) => JsonSerializer.SerializeToElement(new
        {
            id = message.Id, status = message.Status.ToString().ToLowerInvariant(), message.Revision,
            message.UpdatedAt, message.Content, message.ToolSteps,
        }, JsonSerializerOptions.Web);
        var projection = new NativeAssistantPage.NativeMessageProjection(Dto(child.AssistantMessage), 0);
        var oldVersion = projection.Version;
        var finished = child.ObserveLifecycle(Info() with { State = state }, 1, Start.AddSeconds(9), started: false);
        Assert.Equal(child.AssistantMessage.Revision + 1, finished.AssistantMessage.Revision);
        Assert.True(finished.AssistantMessage.UpdatedAt < child.AssistantMessage.UpdatedAt);
        projection.Adopt(Dto(finished.AssistantMessage));
        Assert.Equal(status, projection.Source.GetProperty("status").GetString());
        Assert.Equal(status, Assert.Single(projection.Steps).GetProperty("status").GetString());
        Assert.Equal("Geprüfter Gedankengang.", Assert.Single(projection.Steps).GetProperty("detail").GetString());
        Assert.Equal(child.AssistantMessage.Content, projection.Content);
        Assert.True(projection.Version > oldVersion);
        var childEvent = state switch
        {
            RunState.Completed => RunEventTypes.RunCompleted,
            RunState.Cancelled => RunEventTypes.RunCancelled,
            _ => RunEventTypes.RunFailed,
        };
        var directlyFinished = child.Apply(Event(child, 1, childEvent,
            new RunFailedEvent("test.failure", "Fehler", Retryable: false)));
        Assert.Equal(child.AssistantMessage.Revision + 1, directlyFinished.AssistantMessage.Revision);
    }

    [Fact]
    public async Task OversizedActiveTranscriptJournalsUntilItsLastWriterLeaseEndsWithoutRetainingAnInactiveCopy()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = Child();
        child = child with { AssistantMessage = child.AssistantMessage with { Content = new string('x', 16 * 1024 * 1024 + 1) } };
        using var firstWriter = child.AcquireTranscriptWriter(environment.Directory);
        using var secondWriter = child.AcquireTranscriptWriter(environment.Directory);
        var receipt = await child.PersistAsync(environment.Directory);
        using var descriptor = JsonDocument.Parse(receipt);
        var snapshot = Path.Combine(environment.Directory, "Subagents", descriptor.RootElement.GetProperty("subagentStorageKey").GetString() + ".json");
        var originalBytes = new FileInfo(snapshot).Length;
        for (var index = 1; index <= 2; index++)
        {
            child = child with { LastEventId = index, ProjectionRevision = index,
                AssistantMessage = child.AssistantMessage with { Content = child.AssistantMessage.Content + " Nachtrag " + index } };
            receipt = await child.PersistAsync(environment.Directory);
            if (index == 1) firstWriter.Dispose();
        }
        Assert.Equal(originalBytes, new FileInfo(snapshot).Length);
        Assert.InRange(new FileInfo(snapshot + ".journal.jsonl").Length, 1, 64_000);
        var parent = child.AssistantMessage with { ToolSteps = [Receipt(child, child.ReceiptId, receipt)] };
        await using (var locked = new FileStream(snapshot, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(child.AssistantMessage.Content,
                (await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory))!.AssistantMessage.Content);
        secondWriter.Dispose();
        await using (var locked = new FileStream(snapshot, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory));
        var restored = await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory);
        Assert.Equal(child.AssistantMessage.Content, restored!.AssistantMessage.Content);
        Assert.Equal(2, restored.LastEventId);
    }

    [Fact]
    public async Task LongTranscriptAppendsOnlyChangedTextAndReasoningAndReplaysLosslessly()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = Child();
        var reasoning = new AssistantToolStep("thinking", "assistant.reasoning", "running", new string('r', 80_000), UpdatedAt: Start);
        child = child with { AssistantMessage = child.AssistantMessage with { Content = new string('x', 80_000), ToolSteps = [reasoning] } };
        var receipt = await child.PersistAsync(environment.Directory);
        using var descriptor = JsonDocument.Parse(receipt);
        var key = descriptor.RootElement.GetProperty("subagentStorageKey").GetString();
        var snapshot = Path.Combine(environment.Directory, "Subagents", key + ".json");
        var original = await File.ReadAllBytesAsync(snapshot);
        for (var index = 1; index <= 12; index++)
        {
            reasoning = reasoning with { Detail = reasoning.Detail + " nächster Schritt", UpdatedAt = Start.AddSeconds(index) };
            child = child with
            {
                ProjectionRevision = index, LastEventId = index,
                AssistantMessage = child.AssistantMessage with
                {
                    Content = child.AssistantMessage.Content + " weiterer Satz.", ToolSteps = [reasoning], UpdatedAt = Start.AddSeconds(index),
                },
            };
            receipt = await child.PersistAsync(environment.Directory);
        }
        Assert.Equal(original, await File.ReadAllBytesAsync(snapshot));
        Assert.InRange(new FileInfo(snapshot + ".journal.jsonl").Length, 1, 80_000);
        var parent = child.AssistantMessage with { ToolSteps = [Receipt(child, child.ReceiptId, receipt)] };
        var restored = await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory);
        Assert.NotNull(restored);
        Assert.Equal(child.AssistantMessage.Content, restored.AssistantMessage.Content);
        Assert.Equal(reasoning, Assert.Single(restored.AssistantMessage.ToolSteps!));
        Assert.Equal(12, restored.LastEventId);
        await File.AppendAllTextAsync(snapshot + ".journal.jsonl", "{incomplete");
        var recovered = await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory);
        Assert.Equal(child.AssistantMessage.Content, recovered!.AssistantMessage.Content);
        child = recovered with { AssistantMessage = recovered.AssistantMessage with { Content = recovered.AssistantMessage.Content + " Nach Wiederaufnahme." } };
        receipt = await child.PersistAsync(environment.Directory);
        Assert.False(File.Exists(snapshot + ".journal.jsonl"));
        parent = parent with { ToolSteps = [Receipt(child, child.ReceiptId, receipt)] };
        Assert.Equal(child.AssistantMessage.Content, (await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory))!.AssistantMessage.Content);
    }

    [Fact]
    public async Task SelectedTranscriptUsesDecodedCacheAndInvalidatesItWhenTheSnapshotChanges()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = Child();
        child = child with { AssistantMessage = child.AssistantMessage with { Content = new string('x', 80_000) } };
        var receipt = await child.PersistAsync(environment.Directory);
        using var descriptor = JsonDocument.Parse(receipt);
        var key = descriptor.RootElement.GetProperty("subagentStorageKey").GetString();
        var snapshot = Path.Combine(environment.Directory, "Subagents", key + ".json");
        var parent = child.AssistantMessage with { ToolSteps = [Receipt(child, child.ReceiptId, receipt)] };
        await using (var locked = new FileStream(snapshot, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var first = await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory);
            var second = await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory);
            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.Same(first.AssistantMessage, second.AssistantMessage);
            Assert.Equal(child.AssistantMessage.Content, second.AssistantMessage.Content);
        }
        var changed = child with { AssistantMessage = child.AssistantMessage with { Content = "Extern erneuerter Forschungsstand." } };
        await File.WriteAllTextAsync(snapshot, JsonSerializer.Serialize(changed, ProtocolJson));
        var refreshed = await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory);
        Assert.Equal(changed.AssistantMessage.Content, refreshed!.AssistantMessage.Content);
        await using (var locked = new FileStream(snapshot, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(changed.AssistantMessage.Content,
                (await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory))!.AssistantMessage.Content);
    }

    private static readonly DateTimeOffset Start = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions ProtocolJson = MissumAiProtocol.CreateJsonOptions();

    [Theory]
    [InlineData("completed")]
    [InlineData("Completed")]
    [InlineData("failed")]
    [InlineData("denied")]
    [InlineData("cancelled")]
    [InlineData("interrupted")]
    [InlineData("disabled")]
    [InlineData("unavailable")]
    [InlineData("rejected")]
    public void TerminalSubagentsDoNotCountAsRunningEvenWithAStaleRunningFlag(string status)
    {
        Assert.False(SubagentChatState.HasActiveRun(status, declaredRunning: true));
    }

    [Theory]
    [InlineData("running")]
    [InlineData("pending")]
    [InlineData("queued")]
    [InlineData("waiting")]
    [InlineData("waitingForClient")]
    public void ActiveStatesCountAsRunningWithoutTheFlag(string status)
    {
        Assert.True(SubagentChatState.HasActiveRun(status, declaredRunning: false));
    }

    [Fact]
    public void UnknownSubagentStatusesNeedExplicitRunEvidence()
    {
        Assert.False(SubagentChatState.HasActiveRun("unknown", declaredRunning: false));
        Assert.True(SubagentChatState.HasActiveRun("unknown", declaredRunning: true));
    }

    [Fact]
    public void AssignedTaskCreatesStableDistinctMessagesWithTheirParentSession()
    {
        var session = Guid.NewGuid();
        var info = Info("Analyse\nLies die Datei systemweit und schreibe das Ergebnis im Workspace.");
        var child = SubagentChatState.Create(info, session, Start);
        var replay = SubagentChatState.Create(info, session, Start.AddMinutes(1));

        Assert.Equal("Analyse", child.Title);
        Assert.Equal(info.Task, child.UserMessage.Content);
        Assert.Equal(session, child.UserMessage.SessionId);
        Assert.Equal(session, child.AssistantMessage.SessionId);
        Assert.Equal(ChatRole.User, child.UserMessage.Role);
        Assert.Equal(ChatRole.Assistant, child.AssistantMessage.Role);
        Assert.Equal(MessageStatus.Completed, child.UserMessage.Status);
        Assert.Equal(MessageStatus.Streaming, child.AssistantMessage.Status);
        Assert.Equal(child.UserMessage.Id, replay.UserMessage.Id);
        Assert.Equal(child.AssistantMessage.Id, replay.AssistantMessage.Id);
        Assert.NotEqual(child.UserMessage.Id, child.AssistantMessage.Id);
        Assert.True(child.IsRunning);
    }

    [Fact]
    public void HistoricalLoopRoundsRemainReadableInTheStoredSubagentOverview()
    {
        var session = Guid.NewGuid();
        var first = SubagentChatState.Create(new("parent", "loop-round-1", "loop-agent-1",
            "Loop-Agent · Grundgleichung prüfen", "model", RunState.Completed, Specialization: "loopAgent"), session, Start);
        var second = SubagentChatState.Create(new("parent", "loop-round-2", "loop-agent-2",
            "Loop-Agent · Offenen Grenzfall untersuchen", "model", RunState.Completed, Specialization: "loopAgent"), session, Start.AddMinutes(1));
        var parent = new ChatMessage(Guid.NewGuid(), session, ChatRole.Assistant, "", MessageStatus.Completed,
            Start, Start.AddMinutes(2), ToolSteps:
            [
                Receipt(first, first.ReceiptId, JsonSerializer.Serialize(first, ProtocolJson)),
                Receipt(second, second.ReceiptId, JsonSerializer.Serialize(second, ProtocolJson)),
            ]);

        var restored = SubagentChatState.ReadSummaries([parent]).OrderBy(child => child.RunId).ToArray();

        Assert.Equal(2, restored.Length);
        Assert.Equal(["loop-agent-1", "loop-agent-2"], restored.Select(child => child.AgentId));
        Assert.Equal(["Loop-Agent · Grundgleichung prüfen", "Loop-Agent · Offenen Grenzfall untersuchen"],
            restored.Select(child => child.Title));
        Assert.All(restored, child => Assert.Equal("loopAgent", child.Kind));
    }

    [Theory]
    [InlineData("cancelled", MessageStatus.Cancelled)]
    [InlineData("interrupted", MessageStatus.Interrupted)]
    public void ResumedAttemptKeepsItsHistoryButUsesANewStreamCursorAndLifecycleReceipts(string status, MessageStatus messageStatus)
    {
        var child = Child();
        child = child.Apply(Event(child, 100, RunEventTypes.TextDelta, new TextDeltaEvent("Vorherige Herleitung.")));
        child = child with
        {
            Status = status, AssistantMessage = child.AssistantMessage with { Status = messageStatus },
            LifecycleEventId = 500, GeneratedTokens = 250, GenerationState = "generating", ContextUsed = 1200,
            ResultDelivered = true,
        };
        var at = Start.AddMinutes(5);
        var info = Info() with { RunId = "resumed-child-run", ParentRunId = "resumed-parent-run" };
        var resumed = child.ObserveLifecycle(info, 1, at, started: true);

        Assert.Equal(child.AgentId, resumed.AgentId);
        Assert.Equal(info.RunId, resumed.RunId);
        Assert.Equal(info.ParentRunId, resumed.ParentRunId);
        Assert.Equal(child.Title, resumed.Title);
        Assert.Equal(child.SessionId, resumed.SessionId);
        Assert.Equal(0, resumed.LastEventId);
        Assert.Equal(1, resumed.LifecycleEventId);
        Assert.True(resumed.IsRunning);
        Assert.False(resumed.ResultDelivered);
        Assert.Null(resumed.GeneratedTokens);
        Assert.Null(resumed.GenerationState);
        Assert.Null(resumed.ContextUsed);
        Assert.Empty(resumed.AssistantMessage.Content);
        Assert.Equal(MessageStatus.Streaming, resumed.AssistantMessage.Status);
        Assert.NotEqual(child.AssistantMessage.Id, resumed.AssistantMessage.Id);
        Assert.NotEqual(child.ReceiptId, resumed.ReceiptId);
        Assert.NotEqual(child.CompletionReceiptId, resumed.CompletionReceiptId);
        Assert.Equal(new[] { child.RunId }, resumed.PreviousRunIds);
        Assert.Equal(new[] { child.UserMessage, child.AssistantMessage }, resumed.PreviousMessages);

        var streamed = resumed.Apply(new RunEvent(1, resumed.RunId, RunEventTypes.TextDelta, at.AddSeconds(1),
            JsonSerializer.SerializeToElement(new TextDeltaEvent("Neue Prüfung."), ProtocolJson)));
        Assert.Equal("Neue Prüfung.", streamed.AssistantMessage.Content);
        Assert.Equal(1, streamed.LastEventId);
        Assert.Same(streamed, streamed.Apply(Event(child, 1000, RunEventTypes.RunCancelled, new { })));
    }

    [Fact]
    public void LateLifecycleEventsFromAPreviousAttemptCannotRollBackTheResumedAgent()
    {
        var child = Child() with { Status = "cancelled" };
        var info = Info() with { RunId = "resumed-child-run", ParentRunId = "resumed-parent-run" };
        var resumed = child.ObserveLifecycle(info, 1, Start.AddMinutes(1), started: true);
        Assert.Same(resumed, resumed.ObserveLifecycle(Info() with { State = RunState.Cancelled }, 2000,
            Start.AddMinutes(2), started: false));
        Assert.Same(resumed, resumed.ObserveLifecycle(Info(), 2001, Start.AddMinutes(2), started: true));
        Assert.Same(resumed, resumed.ObserveLifecycle(info with { State = RunState.Cancelled }, 1,
            Start.AddMinutes(2), started: false));
        Assert.Same(resumed, resumed.ObserveLifecycle(info with { ParentRunId = "foreign-parent", State = RunState.Cancelled },
            2, Start.AddMinutes(2), started: false));

        var completed = resumed.ObserveLifecycle(info with { State = RunState.Completed }, 2, Start.AddMinutes(2), started: false);
        Assert.Equal(MessageStatus.Completed, completed.AssistantMessage.Status);
        Assert.Equal("completed", completed.Status);
        Assert.False(completed.IsRunning);
    }

    [Fact]
    public void SnapshotGenerationAcceptsResumedRunsButRejectsOldRunsAndEarlierRevisions()
    {
        Assert.True(SubagentChatState.AcceptSnapshot("old-run", Start, 10, [], "new-run", Start.AddMinutes(1), 0));
        Assert.False(SubagentChatState.AcceptSnapshot("new-run", Start.AddMinutes(1), 20, ["old-run"],
            "old-run", Start.AddMinutes(2), 999));
        Assert.False(SubagentChatState.AcceptSnapshot("new-run", Start.AddMinutes(1), 20, [], "old-run", Start, 999));
        Assert.False(SubagentChatState.AcceptSnapshot("new-run", Start, 20, [], "new-run", Start, 19));
        Assert.True(SubagentChatState.AcceptSnapshot("new-run", Start, 20, [], "new-run", Start, 20));
        Assert.True(SubagentChatState.AcceptSnapshot("new-run", Start, 20, [], "new-run", Start, 21));
        Assert.False(SubagentChatState.AcceptSnapshot("new-run", Start, 20, [], "", Start, 21));
        Assert.True(SubagentChatState.AcceptSnapshot("", null, 0, [], "", null, 0));
    }

    [Fact]
    public async Task AttemptHistoryRemainsLosslessInExternalStorageAndLegacyReceiptsKeepTheirIdentity()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var original = Child();
        var content = new string('x', LargeTranscriptCharacters) + "\nVollständiges Ende.";
        original = original with { Status = "cancelled", AssistantMessage = original.AssistantMessage with
            { Content = content, Status = MessageStatus.Cancelled } };
        var legacyId = "subagent:" + original.AgentId;
        var legacy = Assert.Single(SubagentChatState.Read([original.AssistantMessage with
            { ToolSteps = [Receipt(original, legacyId, JsonSerializer.Serialize(original, ProtocolJson))] }]));
        Assert.Equal(legacyId, legacy.ReceiptId);
        var resumed = legacy.ObserveLifecycle(Info() with { RunId = "new-run", ParentRunId = "new-parent" },
            1, Start.AddMinutes(1), started: true);
        Assert.NotEqual(legacyId, resumed.ReceiptId);
        var json = await resumed.PersistAsync(environment.Directory);
        var restored = Assert.Single(SubagentChatState.Read([resumed.AssistantMessage with
            { ToolSteps = [Receipt(resumed, resumed.ReceiptId, json)] }], environment.Directory));
        Assert.Equal(resumed.RunId, restored.RunId);
        Assert.Equal(resumed.PreviousRunIds, restored.PreviousRunIds);
        Assert.Equal(content, restored.PreviousMessages![1].Content);
        Assert.Equal(original.AssistantMessage.Id, restored.PreviousMessages[1].Id);
    }

    [Theory]
    [InlineData(null, "Subagent")]
    [InlineData(" \r\n\t", "Subagent")]
    [InlineData("...", "Subagent")]
    [InlineData("\n Numerische   Validierung\tdes Oszillators.\nWeitere Details.", "Numerische Validierung des Oszillators")]
    [InlineData("Analysiere die numerische Lösung. Speichere anschließend die Grafik.", "Analysiere die numerische Lösung")]
    [InlineData("Prüfe qwen3.8-27b und den Cache", "Prüfe qwen3.8-27b und den Cache")]
    public void LifecycleTaskTitleUsesTheAssignedTaskWithoutIncludingItsFullInstructions(string? task, string expected)
    {
        Assert.Equal(expected, SubagentChatState.TaskTitle(task));
    }

    [Fact]
    public void LongLifecycleTaskTitleTrimsAtAWordBoundaryAndPreservesTheFullAssignedTask()
    {
        var task = string.Join(' ', Enumerable.Repeat("Oszillator", 20)) + "\nFühre die Simulation vollständig aus.";
        var child = SubagentChatState.Create(Info(task), Guid.NewGuid(), Start);
        Assert.Equal(task, child.UserMessage.Content);
        Assert.True(child.Title.Length <= 101);
        Assert.EndsWith("Oszillator…", child.Title, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', child.Title);
        var persisted = Assert.Single(SubagentChatState.Read([child.AssistantMessage with
        {
            ToolSteps = [Receipt(child, child.ReceiptId, JsonSerializer.Serialize(child, ProtocolJson))],
        }]));
        Assert.Equal(child.Title, persisted.Title);
        Assert.Equal(task, persisted.UserMessage.Content);
    }

    [Theory]
    [InlineData("completed", "hat die Arbeit beendet", "has finished")]
    [InlineData("Completed", "hat die Arbeit beendet", "has finished")]
    [InlineData("failed", "konnte die Arbeit nicht beenden", "could not finish")]
    [InlineData("cancelled", "wurde abgebrochen", "was cancelled")]
    [InlineData("interrupted", "wurde unterbrochen", "was interrupted")]
    public void TheEndRowSaysHowTheWorkEnded(string status, string german, string english)
    {
        Assert.Equal((german, english), SubagentPresentation.EndText(status));
        var receipt = (Child() with { Status = status.ToLowerInvariant() }).CompletionReceipt(12, Start)!;
        Assert.Equal((status.ToLowerInvariant(), "Analysiere die Datei " + german, 12), (receipt.Status, receipt.Detail, receipt.ContentOffset));
        // The compact form the chat page gets names the outcome as well.
        using var compact = JsonDocument.Parse(Missum.Infrastructure.Repositories.ConversationToolStepStorage.CompactReceipt(receipt)!);
        Assert.Equal(receipt.Status, compact.RootElement.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    [InlineData("waitingForClient")]
    public void AWorkingSubagentAndDeepResearchHaveNoEndRow(string status)
    {
        Assert.Null((Child() with { Status = status }).CompletionReceipt(0, Start));
        Assert.Null((Child() with { Status = "completed", Kind = SubagentChatState.DeepResearchKind }).CompletionReceipt(0, Start));
    }

    [Fact]
    public void TheLifecycleEndsWithTheWorkAndTheDeliveryOfTheResultKeepsItsRow()
    {
        var child = Child();
        Assert.False(child.ResultDelivered);
        Assert.Equal(child.Title + " hat die Arbeit begonnen", child.LifecycleText);
        var completed = child.Apply(Event(child, 1, RunEventTypes.RunCompleted, new { }));
        Assert.Equal(MessageStatus.Completed, completed.AssistantMessage.Status);
        Assert.False(completed.ResultDelivered);
        Assert.Equal(child.LifecycleText, completed.LifecycleText);
        var receipt = new RunEvent(100, child.ParentRunId, "subagent.resultConsumed", Start.AddSeconds(2),
            JsonSerializer.SerializeToElement(new { agentId = child.AgentId, runId = child.RunId, state = "completed" }, ProtocolJson));
        Assert.Same(child, child.MarkResultDelivered(receipt));
        var delivered = completed.MarkResultDelivered(receipt);
        Assert.True(delivered.ResultDelivered);
        Assert.Equal(child.LifecycleText, delivered.LifecycleText);
        Assert.Null(child.CompletionReceipt(30, Start));
        var completion = completed.CompletionReceipt(30, receipt.CreatedAt);
        Assert.NotNull(completion);
        Assert.Equal(completion.Id, delivered.CompletionReceipt(30, receipt.CreatedAt)!.Id);
        Assert.Equal(SubagentChatState.CompletionTool, completion.Tool);
        Assert.Equal(child.Title + " hat die Arbeit beendet", completion.Detail);
        Assert.Equal(30, completion.ContentOffset);
        Assert.Equal(child.AgentId, completion.AgentId);
        var parent = SubagentChatState.AddStep(child.AssistantMessage, Receipt(delivered, delivered.ReceiptId, JsonSerializer.Serialize(delivered, ProtocolJson)));
        parent = SubagentChatState.AddStep(parent, completion);
        parent = SubagentChatState.AddStep(parent, delivered.CompletionReceipt(30, receipt.CreatedAt)!);
        Assert.Equal(2, parent.ToolSteps!.Count);
        Assert.Single(parent.ToolSteps, step => step.Tool == SubagentChatState.CompletionTool);
        Assert.Same(completed.AssistantMessage, delivered.AssistantMessage);
        Assert.Equal(completed.LastEventId, delivered.LastEventId);
        Assert.Same(delivered, delivered.MarkResultDelivered(receipt));
        foreach (var state in new[] { completed, delivered })
        {
            var restored = Assert.Single(SubagentChatState.Read([state.AssistantMessage with
            { ToolSteps = [Receipt(state, state.ReceiptId, JsonSerializer.Serialize(state, ProtocolJson))] }]));
            Assert.Equal(state.ResultDelivered, restored.ResultDelivered);
            Assert.Equal(state.LifecycleText, restored.LifecycleText);
        }
        var legacy = completed with { ResultDelivered = null };
        var legacyData = JsonSerializer.SerializeToElement(legacy, ProtocolJson).Deserialize<Dictionary<string, JsonElement>>()!;
        legacyData.Remove("resultDelivered");
        var restoredLegacy = Assert.Single(SubagentChatState.Read([legacy.AssistantMessage with
        { ToolSteps = [Receipt(legacy, legacy.ReceiptId, JsonSerializer.Serialize(legacyData, ProtocolJson))] }]));
        Assert.Null(restoredLegacy.ResultDelivered);
        Assert.Equal(child.Title + " hat die Arbeit begonnen", restoredLegacy.LifecycleText);
    }

    [Theory]
    [InlineData("agentId", "another-agent")]
    [InlineData("runId", "another-child")]
    [InlineData("parentRunId", "another-parent")]
    [InlineData("state", "failed")]
    public void ForeignOrUnsuccessfulResultDeliveryCannotFinishTheLifecycle(string field, string value)
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.RunCompleted, new { }));
        var metadata = new Dictionary<string, string> { ["agentId"] = child.AgentId, ["runId"] = child.RunId, ["state"] = "completed", [field] = value };
        var receipt = new RunEvent(100, child.ParentRunId, "subagent.resultConsumed", Start.AddSeconds(2), JsonSerializer.SerializeToElement(metadata, ProtocolJson));
        Assert.Same(child, child.MarkResultDelivered(receipt));
        Assert.False(child.ResultDelivered);
        Assert.Same(child, child.MarkResultDelivered(receipt with { RunId = "foreign-parent" }));
    }

    [Fact]
    public void PreviousCompletedResultRequiresConfirmedGatewayAdoptionByTheCurrentMainRun()
    {
        var original = Child();
        original = original.Apply(Event(original, 1, RunEventTypes.RunCompleted, new { }));
        const string newParent = "continued-main-run";
        var consumed = new RunEvent(20, newParent, "subagent.resultConsumed", Start.AddMinutes(1),
            JsonSerializer.SerializeToElement(new { agentId = original.AgentId, runId = original.RunId, state = "completed" }, ProtocolJson));
        Assert.Same(original, original.MarkResultDelivered(consumed));
        Assert.False(original.IsAuthorizedConsumer(newParent));

        var adoption = Adoption(original, newParent);
        var adopted = original.AdoptConsumer(adoption, newParent, original.SessionId);
        Assert.Equal(original.ParentRunId, adopted.ParentRunId);
        Assert.True(adopted.IsAuthorizedConsumer(newParent));
        Assert.Same(adopted, adopted.AdoptConsumer(adoption, newParent, original.SessionId));
        var delivered = adopted.MarkResultDelivered(consumed);
        Assert.True(delivered.ResultDelivered);
        Assert.Equal(original.ParentRunId, delivered.ParentRunId);
        Assert.NotNull(delivered.CompletionReceipt(50, consumed.CreatedAt));
        Assert.Same(adopted, adopted.MarkResultDelivered(consumed with { RunId = "unapproved-main-run" }));
    }

    [Theory]
    [InlineData("sourceParentRunId")]
    [InlineData("runId")]
    [InlineData("agentId")]
    [InlineData("task")]
    [InlineData("eventRunId")]
    [InlineData("sessionId")]
    public void UnmatchedContinuationStateCannotGrantConsumerPermissions(string changedField)
    {
        var child = Child();
        const string consumer = "continued-parent";
        var item = new RunEvent(10, changedField == "eventRunId" ? "foreign-parent" : consumer,
            "subagent.continuationState", Start.AddMinutes(1), JsonSerializer.SerializeToElement(new
            {
                sourceParentRunId = changedField == "sourceParentRunId" ? "foreign-source" : child.ParentRunId,
                adoptedFromParentRunId = "intermediate-parent",
                children = new[] { new
                {
                    runId = changedField == "runId" ? "foreign-child" : child.RunId,
                    agentId = changedField == "agentId" ? "foreign-agent" : child.AgentId,
                    task = changedField == "task" ? "Changed assignment" : child.UserMessage.Content,
                    state = "completed", isRunning = false,
                } },
            }, ProtocolJson));
        Assert.Same(child, child.AdoptConsumer(item, consumer, changedField == "sessionId" ? Guid.NewGuid() : child.SessionId));
        Assert.False(child.IsAuthorizedConsumer(consumer));
    }

    [Fact]
    public async Task AdoptedConsumersPersistAcrossRestartAndAResumedAttemptGetsNoPreviousConsumerRights()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.RunCompleted, new { }));
        const string firstConsumer = "continued-main";
        var adopted = child.AdoptConsumer(Adoption(child, firstConsumer), firstConsumer, child.SessionId);
        var stored = await adopted.PersistAsync(environment.Directory);
        var restored = Assert.Single(SubagentChatState.Read([adopted.AssistantMessage with
            { ToolSteps = [Receipt(adopted, adopted.ReceiptId, stored)] }], environment.Directory));
        Assert.Equal(child.ParentRunId, restored.ParentRunId);
        Assert.True(restored.IsAuthorizedConsumer(firstConsumer));

        const string nextConsumer = "continued-main-after-restart";
        var readopted = restored.AdoptConsumer(Adoption(restored, nextConsumer), nextConsumer, restored.SessionId);
        Assert.True(readopted.IsAuthorizedConsumer(firstConsumer));
        Assert.True(readopted.IsAuthorizedConsumer(nextConsumer));
        var delivered = readopted.MarkResultDelivered(new RunEvent(20, nextConsumer, "subagent.resultConsumed", Start.AddMinutes(2),
            JsonSerializer.SerializeToElement(new { agentId = child.AgentId, runId = child.RunId, state = "completed" }, ProtocolJson)));
        Assert.True(delivered.ResultDelivered);

        var resumed = readopted.ObserveLifecycle(Info() with { RunId = "new-child", ParentRunId = "new-owner" },
            30, Start.AddMinutes(3), started: true);
        Assert.True(resumed.IsAuthorizedConsumer("new-owner"));
        Assert.False(resumed.IsAuthorizedConsumer(child.ParentRunId));
        Assert.False(resumed.IsAuthorizedConsumer(firstConsumer));
        Assert.False(resumed.IsAuthorizedConsumer(nextConsumer));
        Assert.Empty(resumed.AuthorizedConsumerRunIds ?? []);
    }

    [Theory]
    [InlineData("completed", MessageStatus.Completed)]
    [InlineData("cancelled", MessageStatus.Cancelled)]
    [InlineData("interrupted", MessageStatus.Interrupted)]
    [InlineData("failed", MessageStatus.Failed)]
    public void AuthoritativeAdoptionClosesALocallyRunningAgentAfterItsTerminalSseWasLost(string actual, MessageStatus messageStatus)
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.TextDelta, new TextDeltaEvent("Empfangener fachlicher Text $x=2$.")));
        child = child.Apply(Event(child, 2, RunEventTypes.ServerToolStarted,
            new { tool = "coding.read", callId = "pending-read", arguments = new { path = "proof.md" } }));
        child = child with { GenerationState = "tokenProgress", GeneratedTokens = 250, RunStatus = "Modell generiert" };
        const string consumer = "continued-main";
        var confirmation = new RunEvent(10, consumer, "subagent.continuationState", Start.AddMinutes(1),
            JsonSerializer.SerializeToElement(new
            {
                sourceParentRunId = child.ParentRunId, adoptedFromParentRunId = child.ParentRunId,
                children = new[] { new { runId = child.RunId, agentId = child.AgentId, task = child.UserMessage.Content,
                    state = actual, isRunning = false } },
            }, ProtocolJson));
        var adopted = child.AdoptConsumer(confirmation, consumer, child.SessionId);
        Assert.Equal(actual, adopted.Status);
        Assert.False(adopted.IsRunning);
        Assert.Equal(messageStatus, adopted.AssistantMessage.Status);
        Assert.Equal(child.AssistantMessage.Content, adopted.AssistantMessage.Content);
        Assert.Equal(actual, Assert.Single(adopted.AssistantMessage.ToolSteps!).Status);
        Assert.Equal(actual, adopted.GenerationState);
        Assert.Equal(child.GeneratedTokens, adopted.GeneratedTokens);
        Assert.False(adopted.ResultDelivered);
        Assert.Equal(actual, adopted.CompletionReceipt(20, confirmation.CreatedAt)!.Status);
        Assert.Same(adopted, adopted.AdoptConsumer(confirmation, consumer, child.SessionId));
        var delivered = adopted.MarkResultDelivered(new RunEvent(11, consumer, "subagent.resultConsumed", Start.AddMinutes(2),
            JsonSerializer.SerializeToElement(new { agentId = child.AgentId, runId = child.RunId, state = actual }, ProtocolJson)));
        if (actual == "completed") Assert.True(delivered.ResultDelivered);
        else Assert.Same(adopted, delivered);
    }

    [Fact]
    public void TextCorrectionsRetainLiteralSyntaxAndTypesetOnlyActualMath()
    {
        var child = Child();
        const string prefix = "Analyse $x^2=4$.\n\n";
        child = child.Apply(Event(child, 1, RunEventTypes.TextDelta, new TextDeltaEvent(prefix + "vorläufig")));
        const string code = "```python\nsource = '$literal$'\nresult = 2 ** 2\n```\n\nErgebnis: 4";
        child = child.Apply(Event(child, 2, RunEventTypes.TextDelta, new TextDeltaEvent(prefix + code, ReplaceFrom: 0)));

        Assert.Equal(prefix + code, child.AssistantMessage.Content);
        var segments = NativeMathSyntax.Split(child.AssistantMessage.Content);
        Assert.Equal(child.AssistantMessage.Content, string.Concat(segments.Select(segment => segment.Text)));
        Assert.Equal("$x^2=4$", Assert.Single(segments, segment => segment.IsMath).Text);
        Assert.Empty(child.AssistantMessage.ToolSteps ?? []);
    }

    [Fact]
    public void ReplayedOlderAndForeignEventsDoNotAdvanceTheDurableCursorOrDuplicateText()
    {
        var child = Child();
        var applied = child.Apply(Event(child, 10, RunEventTypes.TextDelta, new TextDeltaEvent("Ein Ergebnis")));

        Assert.Same(applied, applied.Apply(Event(child, 10, RunEventTypes.TextDelta, new TextDeltaEvent("Ein Ergebnis"))));
        Assert.Same(applied, applied.Apply(Event(child, 9, RunEventTypes.TextDelta, new TextDeltaEvent("Zu spät"))));
        Assert.Same(applied, applied.Apply(Event(child, 11, RunEventTypes.TextDelta, new TextDeltaEvent("Fremd")) with { RunId = "foreign-run" }));
        Assert.Equal(10, applied.LastEventId);
        Assert.Equal("Ein Ergebnis", applied.AssistantMessage.Content);
        Assert.Equal(child.AssistantMessage.Revision + 1, applied.AssistantMessage.Revision);
    }

    [Fact]
    public void ChildProcessingKeepsMeasuredInputCountersSeparateFromGeneratedTokensAndClearsOnNewRound()
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.ModelGeneration,
            new ModelGenerationEvent("promptProcessing", PromptProgress: .4, PromptTokens: 100, ProcessedPromptTokens: 40)));
        Assert.Equal("Kontext wird verarbeitet", child.RunStatus);
        Assert.Equal(40, child.ProcessedPromptTokens);
        Assert.Equal(100, child.TotalPromptTokens);
        Assert.Equal(.4, child.PromptProgress);
        Assert.Null(child.GeneratedTokens);
        child = child.Apply(Event(child, 2, RunEventTypes.ModelGeneration,
            new ModelGenerationEvent("promptProcessing", ProcessedPromptTokens: 60)));
        Assert.Equal(60, child.ProcessedPromptTokens);
        Assert.Equal(100, child.TotalPromptTokens);
        Assert.Null(child.PromptProgress);
        child = child.Apply(Event(child, 3, RunEventTypes.ModelGeneration,
            new ModelGenerationEvent("promptProcessing", ProcessedPromptTokens: 70, PromptProgress: .68)));
        Assert.Equal(.68, child.PromptProgress);
        child = child.Apply(Event(child, 4, RunEventTypes.ModelGeneration, new ModelGenerationEvent("generationStarted")));
        Assert.Null(child.ProcessedPromptTokens);
        Assert.Null(child.TotalPromptTokens);
        Assert.Null(child.PromptProgress);
    }

    [Fact]
    public void ReasoningRemainsItsOwnDetailedReceiptAndUsesIdempotentRoundCorrections()
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.TextDelta, new TextDeltaEvent("Antwort")));
        child = child.Apply(Event(child, 2, RunEventTypes.ReasoningDelta,
            new ReasoningDeltaEvent("Erste Überlegung", 2, Phase: "main", AgentId: child.AgentId)));
        child = child.Apply(Event(child, 3, RunEventTypes.ReasoningDelta,
            new ReasoningDeltaEvent("Korrigierte Überlegung", 2, Phase: "main", ReplaceFrom: 0, State: "completed", AgentId: child.AgentId)));

        var reasoning = Assert.Single(child.AssistantMessage.ToolSteps!);
        Assert.Equal("assistant.reasoning", reasoning.Tool);
        Assert.Equal("Korrigierte Überlegung", reasoning.Detail);
        Assert.Equal("completed", reasoning.Status);
        Assert.Equal(child.AgentId, reasoning.AgentId);
        Assert.Equal("Antwort".Length, reasoning.ContentOffset);
        Assert.Equal("Antwort", child.AssistantMessage.Content);
        using var metadata = JsonDocument.Parse(reasoning.OutputJson!);
        Assert.Equal(3, metadata.RootElement.GetProperty("lastEventId").GetInt64());
        Assert.Same(child, child.Apply(Event(child, 3, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("Duplikat", 2))));
    }

    [Fact]
    public void ClientToolProjectionPreservesFullArgumentsResultDetailsAndChildOwnership()
    {
        var child = Child();
        var proposal = new ToolProposal("child-proposal", child.RunId, ClientToolNames.CodingRead,
            JsonSerializer.SerializeToElement(new { path = "C:\\Users\\AMD\\outside-workspace.txt", startLine = 7 }),
            ToolRiskClass.ReadOnly, "Systemweite Datei lesen", Start.AddHours(1));
        child = child.Apply(Event(child, 1, RunEventTypes.ClientToolProposed, proposal));
        var pending = Assert.Single(child.AssistantMessage.ToolSteps!);
        var resultJson = JsonSerializer.Serialize(new { path = "C:\\Users\\AMD\\outside-workspace.txt", content = "7: x = 2\n8: result = x ** 2", truncated = false });
        var complete = new AssistantToolStep(proposal.ProposalId, proposal.Name, "completed", "2 Zeilen gelesen\n7: x = 2\n8: result = x ** 2",
            OutputJson: resultJson, ContentOffset: pending.ContentOffset, CompletedAt: Start.AddSeconds(2), UpdatedAt: Start.AddSeconds(2), AgentId: child.AgentId);
        var message = SubagentChatState.AddStep(child.AssistantMessage, complete);
        message = SubagentChatState.AddStep(message, complete);

        var step = Assert.Single(message.ToolSteps!);
        Assert.Equal("completed", step.Status);
        Assert.Equal(proposal.Arguments.GetRawText(), step.InputJson);
        Assert.Equal(resultJson, step.OutputJson);
        Assert.Equal(complete.Detail, step.Detail);
        Assert.Equal(child.AgentId, step.AgentId);
        Assert.Equal(pending.StartedAt, step.StartedAt);
        Assert.Equal(pending.Explanation, step.Explanation);
    }

    [Fact]
    public void ServerToolCompletionKeepsTheOriginalTranscriptOffsetAndInput()
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.TextDelta, new TextDeltaEvent("Vorher.")));
        child = child.Apply(Event(child, 2, RunEventTypes.ServerToolStarted,
            new { tool = "web.search", callId = "child-search", target = "OpenAI Agenten", arguments = new { query = "OpenAI Agenten" } }));
        var started = Assert.Single(child.AssistantMessage.ToolSteps!);
        child = child.Apply(Event(child, 3, RunEventTypes.TextDelta, new TextDeltaEvent("Danach.")));
        child = child.Apply(Event(child, 4, RunEventTypes.ServerToolCompleted,
            new { tool = "web.search", callId = "child-search", success = true, result = new { results = new[] { new { title = "Agents", url = "https://openai.github.io/openai-agents-python/" } } } }));

        var completed = Assert.Single(child.AssistantMessage.ToolSteps!);
        Assert.Equal("completed", completed.Status);
        Assert.Equal(started.ContentOffset, completed.ContentOffset);
        Assert.Equal("Vorher.".Length, completed.ContentOffset);
        Assert.Equal(started.InputJson, completed.InputJson);
        Assert.Equal(started.StartedAt, completed.StartedAt);
        Assert.Contains("openai-agents-python", completed.OutputJson);
        Assert.Equal(child.AgentId, completed.AgentId);
    }

    [Fact]
    public void ReusedPreparedHistoryUpdatesCountersWithoutCreatingAnotherCompactionReceipt()
    {
        var child = Child();
        var context = new ContextChangedEvent(1000, 32768, 0, true, "Gespeicherte Verdichtung geladen.",
            HistoryWasCompacted: true, CompactionPerformed: false);

        child = child.Apply(Event(child, 1, RunEventTypes.ContextChanged, context));
        child = child.Apply(Event(child, 2, RunEventTypes.ContextChanged, context with { EstimatedInputTokens = 1200 }));

        Assert.Empty(child.AssistantMessage.ToolSteps ?? []);
        Assert.Equal(1200, child.ContextUsed);
        Assert.Equal(32768, child.ContextLimit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public void ActualAndLegacyCompactionCompletionsRemainVisibleWithoutAStartHeartbeat(bool? performed)
    {
        var child = Child();
        var completed = child.Apply(Event(child, 1, RunEventTypes.ContextChanged,
            new ContextChangedEvent(1000, 32768, 0, true, "Neu verdichtet.",
                HistoryWasCompacted: true, CompactionPerformed: performed)));

        var receipt = Assert.Single(completed.AssistantMessage.ToolSteps!);
        Assert.Equal("context.compact", receipt.Tool);
        Assert.Equal("completed", receipt.Status);
        Assert.NotNull(receipt.CompletedAt);
        Assert.Equal(receipt, Assert.Single(completed.Apply(Event(completed, 2, RunEventTypes.RunCompleted, new { }))
            .AssistantMessage.ToolSteps!));
    }

    [Fact]
    public void ReusedHistoryCannotCompleteAnActiveCompactionButANewResultCompletesItsSameReceipt()
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.ModelGeneration, new ModelGenerationEvent("codingCompacting")));
        var original = Assert.Single(child.AssistantMessage.ToolSteps!);
        var context = new ContextChangedEvent(1000, 32768, 0, true,
            HistoryWasCompacted: true, CompactionPerformed: false);
        child = child.Apply(Event(child, 2, RunEventTypes.ContextChanged, context));
        Assert.Equal("running", Assert.Single(child.AssistantMessage.ToolSteps!).Status);

        child = child.Apply(Event(child, 3, RunEventTypes.ContextChanged, context with { CompactionPerformed = true }));

        var completed = Assert.Single(child.AssistantMessage.ToolSteps!);
        Assert.Equal(original.Id, completed.Id);
        Assert.Equal(original.StartedAt, completed.StartedAt);
        Assert.Equal("completed", completed.Status);
        Assert.Equal(Start.AddSeconds(3), completed.CompletedAt);
    }

    [Theory]
    [InlineData(RunEventTypes.RunCompleted, "interrupted", MessageStatus.Completed)]
    [InlineData(RunEventTypes.RunFailed, "failed", MessageStatus.Failed)]
    [InlineData(RunEventTypes.RunCancelled, "cancelled", MessageStatus.Cancelled)]
    public async Task MissingSubagentCompactionResultCannotBecomeASuccessAfterPersistingAndReloading(
        string type, string expected, MessageStatus messageStatus)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.ModelGeneration, new ModelGenerationEvent("codingCompacting")));
        child = child.Apply(Event(child, 2, type, type == RunEventTypes.RunFailed
            ? (object)new RunFailedEvent("fixture.failure", "Komprimierung ohne Ergebnis", false) : new { }));

        var serialized = await child.PersistAsync(environment.Directory);
        var parent = child.AssistantMessage with { ToolSteps = [Receipt(child, child.ReceiptId, serialized)] };
        var restored = await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory);

        Assert.NotNull(restored);
        Assert.Equal(messageStatus, restored.AssistantMessage.Status);
        var step = Assert.Single(restored.AssistantMessage.ToolSteps!);
        Assert.Equal("context.compact", step.Tool);
        Assert.Equal(expected, step.Status);
        Assert.Contains("kein neuer komprimierter Kontext", step.Detail);
        Assert.Equal(Start.AddSeconds(2), step.CompletedAt);
    }

    [Theory]
    [InlineData(RunEventTypes.RunCompleted, "completed", MessageStatus.Completed)]
    [InlineData(RunEventTypes.RunFailed, "failed", MessageStatus.Failed)]
    [InlineData(RunEventTypes.RunCancelled, "cancelled", MessageStatus.Cancelled)]
    public void TerminalEventsFinalizeTheChildAndItsOpenToolReceipts(string type, string status, MessageStatus messageStatus)
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.ServerToolStarted, new { tool = "web.search", callId = "pending-tool" }));
        child = child.Apply(Event(child, 2, RunEventTypes.ModelGeneration,
            new ModelGenerationEvent("tokenProgress", GeneratedTokens: 15, CurrentTokens: 2048)));
        var terminal = child.Apply(Event(child, 3, type, type == RunEventTypes.RunFailed
            ? (object)new RunFailedEvent("fixture.failure", "Konkreter Werkzeugfehler", false) : new { }));

        Assert.Equal(status, terminal.Status);
        Assert.False(terminal.IsRunning);
        Assert.Equal(messageStatus, terminal.AssistantMessage.Status);
        Assert.Equal(status, Assert.Single(terminal.AssistantMessage.ToolSteps!).Status);
        Assert.NotNull(Assert.Single(terminal.AssistantMessage.ToolSteps!).CompletedAt);
        if (messageStatus == MessageStatus.Failed) Assert.Equal("Konkreter Werkzeugfehler", terminal.AssistantMessage.Error);
        var thinking = new NativeThinkingIndicatorState();
        thinking.ObserveProgress(child.AssistantMessage.Id.ToString(), child.GenerationState, child.GeneratedTokens, child.GenerationUpdatedAt);
        Assert.False(thinking.ShouldShow(child.AssistantMessage.Id.ToString(), terminal.IsRunning, false, true, Start.AddSeconds(3)));
    }

    [Fact]
    public void ChildTokenProgressKeepsItsThinkingCursorAcrossHiddenTabsAndEndsAtCompletion()
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.ModelGeneration,
            new ModelGenerationEvent("tokenProgress", GeneratedTokens: 10, CurrentTokens: 512)));
        var indicator = new NativeThinkingIndicatorState();
        var messageId = child.AssistantMessage.Id.ToString();
        indicator.ObserveProgress(messageId, child.GenerationState, child.GeneratedTokens, child.GenerationUpdatedAt);

        Assert.True(indicator.ShouldShow(messageId, child.IsRunning, false, true, Start.AddSeconds(1)));
        Assert.False(indicator.ShouldShow(messageId, child.IsRunning, false, false, Start.AddSeconds(30)));
        Assert.True(indicator.ShouldShow(messageId, child.IsRunning, false, true, Start.AddSeconds(31)));
        var terminal = child.Apply(Event(child, 2, RunEventTypes.RunCompleted, new { }));
        Assert.False(indicator.ShouldShow(messageId, terminal.IsRunning, false, true, Start.AddSeconds(32)));
    }

    [Fact]
    public void CorruptAndIncompleteNestedReceiptsCannotBreakOpeningAConversation()
    {
        var child = Child();
        var parent = child.AssistantMessage with { ToolSteps = new[]
        {
            Receipt(child, "invalid-json", "{"), Receipt(child, "missing-fields", "{}"),
            Receipt(child, "array-value", "[]"), Receipt(child, "null-value", "null"), Receipt(child, "scalar-value", "123"),
            Receipt(child, "null-message", "{\"agentId\":\"bad\",\"runId\":\"bad\",\"userMessage\":null,\"assistantMessage\":null}"),
            Receipt(child, child.ReceiptId, JsonSerializer.Serialize(child, ProtocolJson)),
        } };
        Assert.Equal(child.AgentId, Assert.Single(SubagentChatState.Read([parent])).AgentId);
    }

    [Fact]
    public async Task OversizedToolOutputUsesASmallReceiptAndReopensLosslesslyFromDisk()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Großer Subagent-Beleg", ChatMode.Coding);
        var turn = await chats.AddTurnAsync(session.Id, "Analysiere die vollständige Ausgabe.");
        var child = SubagentChatState.Create(Info(), session.Id, Start);
        var fullContent = new string('x', LargeTranscriptCharacters) + "\nEnde: Größe ✓";
        var outputJson = JsonSerializer.Serialize(new { content = fullContent, truncated = false });
        child = child with
        {
            Status = "completed", LastEventId = 42,
            AssistantMessage = child.AssistantMessage with
            {
                Content = "Die komplette Datei wurde gelesen.", Status = MessageStatus.Completed,
                ToolSteps = new[] { new AssistantToolStep("large-read", "coding.read", "completed", "Vollständiger Dateibeleg",
                    InputJson: "{\"path\":\"large.txt\"}", OutputJson: outputJson, AgentId: child.AgentId) },
            },
        };

        var receiptJson = await child.PersistAsync(environment.Directory);
        Assert.True(receiptJson.Length < 512);
        Assert.True(outputJson.Length > LargeTranscriptCharacters);
        using var receiptDocument = JsonDocument.Parse(receiptJson);
        var key = receiptDocument.RootElement.GetProperty("subagentStorageKey").GetString()!;
        Assert.Equal(64, key.Length);
        Assert.All(key, character => Assert.True(char.IsAsciiHexDigit(character)));
        var storedFile = Path.Combine(environment.Directory, "Subagents", key + ".json");
        Assert.True(File.Exists(storedFile));
        Assert.Empty(System.IO.Directory.EnumerateFiles(Path.GetDirectoryName(storedFile)!, "*.tmp"));
        await chats.SaveToolStepAsync(turn.AssistantMessage.Id, Receipt(child, child.ReceiptId, receiptJson));
        await environment.Get<ISettingsStore>().SaveAsync(new AppSettings { SelectedChatMode = ChatMode.Coding, ActiveSessionId = session.Id, ActiveCodingSessionId = session.Id });

        var services = new ServiceCollection(); services.AddLogging();
        services.AddMissumInfrastructure(options => options.DataDirectory = environment.Directory);
        await using var reopened = services.BuildServiceProvider(validateScopes: true);
        await reopened.GetRequiredService<IMissumDatabase>().InitializeAsync();
        var persisted = await reopened.GetRequiredService<IChatRepository>().ListMessagesAsync(session.Id);
        Assert.Empty(SubagentChatState.Read(persisted));
        var restored = Assert.Single(SubagentChatState.Read(persisted, environment.Directory));
        Assert.Equal(child.LastEventId, restored.LastEventId);
        Assert.Equal(child.AssistantMessage.Id, restored.AssistantMessage.Id);
        Assert.Equal(outputJson, Assert.Single(restored.AssistantMessage.ToolSteps!).OutputJson);
        using var restoredOutput = JsonDocument.Parse(restored.AssistantMessage.ToolSteps![0].OutputJson!);
        Assert.Equal(fullContent, restoredOutput.RootElement.GetProperty("content").GetString());
        using var settings = new SettingsCoordinator(reopened.GetRequiredService<ISettingsStore>());
        await settings.InitializeAsync();
        var activity = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance); activity.Restore();
        var coordinator = new AssistantCoordinator(reopened.GetRequiredService<IChatRepository>(), reopened.GetRequiredService<IDocumentIngestor>(),
            reopened.GetRequiredService<IContextAssembler>(), reopened.GetRequiredService<IAssistantAttachmentRepository>(), reopened.GetRequiredService<IChatArtifactRepository>(),
            reopened.GetRequiredService<IConversationSnapshotRepository>(), null, settings, activity);
        var snapshot = JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(), JsonSerializerOptions.Web);
        AssertChildSnapshot(snapshot, child);
        var hydrated = await LoadChildAsync(coordinator, turn.AssistantMessage.Id, child);
        Assert.False(hydrated.GetProperty("transcriptDeferred").GetBoolean());
        var header = Assert.Single(hydrated.GetProperty("messages").EnumerateArray().Last().GetProperty("toolSteps").EnumerateArray());
        Assert.True(header.GetProperty("detailsDeferred").GetBoolean());
        JsonElement expanded = default;
        await coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "tool.details", "expand-child",
            JsonSerializer.SerializeToElement(new { sessionId = session.Id, messageId = child.AssistantMessage.Id,
                parentMessageId = turn.AssistantMessage.Id, agentId = child.AgentId, stepId = "large-read" })), (type, payload, _) =>
            { Assert.Equal("tool.details", type); expanded = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web); return Task.CompletedTask; });
        Assert.Equal(outputJson, expanded.GetProperty("toolStep").GetProperty("outputJson").GetString());
    }

    [Fact]
    public async Task MissingExternalFilesAndTraversalOrMismatchedKeysAreIgnored()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = Child();
        var directory = Path.Combine(environment.Directory, "Subagents");
        System.IO.Directory.CreateDirectory(directory);
        var wrongKey = new string('b', 64);
        await File.WriteAllTextAsync(Path.Combine(directory, wrongKey + ".json"), JsonSerializer.Serialize(child, ProtocolJson));
        var missing = JsonSerializer.Serialize(new { subagentStorageKey = new string('a', 64) });
        var traversal = JsonSerializer.Serialize(new { subagentStorageKey = "../" + new string('c', 61) });
        var wrongIdentity = JsonSerializer.Serialize(new { subagentStorageKey = wrongKey });
        var invalidType = "{\"subagentStorageKey\":123}";
        var parent = child.AssistantMessage with { ToolSteps = new[]
        {
            Receipt(child, "missing-file", missing), Receipt(child, "traversal", traversal),
            Receipt(child, "wrong-identity", wrongIdentity), Receipt(child, "wrong-key-type", invalidType),
        } };

        Assert.Empty(SubagentChatState.Read([parent], environment.Directory));
        Assert.Empty(SubagentChatState.Read([parent]));
    }

    [Fact]
    public async Task OrdinaryTranscriptsRemainInlineWithoutCreatingExternalStorage()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.TextDelta, new TextDeltaEvent("Ein vollständiges Ergebnis: Grüße ✓")));
        var json = await child.PersistAsync(environment.Directory);
        using var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.TryGetProperty("subagentStorageKey", out _));
        Assert.False(System.IO.Directory.Exists(Path.Combine(environment.Directory, "Subagents")));
        var parent = child.AssistantMessage with { ToolSteps = [Receipt(child, child.ReceiptId, json)] };
        var restored = Assert.Single(SubagentChatState.Read([parent]));
        Assert.Equal(child.AssistantMessage.Content, restored.AssistantMessage.Content);
        Assert.Equal(child.UserMessage.Content, restored.UserMessage.Content);
        Assert.Equal(child.LastEventId, restored.LastEventId);
    }

    [Fact]
    public async Task OverviewReadsNoSidecarAndSelectedTranscriptHydratesLosslessly()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = Child() with { ProjectionRevision = 7 };
        child = child with { AssistantMessage = child.AssistantMessage with
            { Content = new string('x', LargeTranscriptCharacters) } };
        var receipt = await child.PersistAsync(environment.Directory);
        var parent = child.AssistantMessage with { Id = Guid.NewGuid(), Content = "Hauptantwort", ToolSteps = [Receipt(child, child.ReceiptId, receipt)] };
        using var json = JsonDocument.Parse(receipt);
        var path = Path.Combine(environment.Directory, "Subagents", json.RootElement.GetProperty("subagentStorageKey").GetString() + ".json");
        await using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var summary = Assert.Single(SubagentChatState.ReadSummaries([parent]));
            Assert.True(summary.TranscriptDeferred);
            Assert.Equal(parent.Id, summary.ParentMessageId);
            Assert.Equal(7, summary.ProjectionRevision);
            Assert.Equal(Start, summary.AssistantMessage.CreatedAt);
            Assert.Empty(summary.AssistantMessage.Content);
            Assert.Empty(summary.PreviousMessages ?? []);
        }
        var hydrated = await SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory);
        Assert.NotNull(hydrated);
        Assert.False(hydrated.TranscriptDeferred);
        Assert.Equal(child.AssistantMessage.Content, hydrated.AssistantMessage.Content);
        Assert.Equal(parent.Id, hydrated.ParentMessageId);
        Assert.Null(await SubagentChatState.ReadAsync(parent, "another-agent", environment.Directory));
        Assert.Null(await SubagentChatState.ReadAsync(parent with { SessionId = Guid.NewGuid() }, child.AgentId, environment.Directory));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SubagentChatState.ReadAsync(parent, child.AgentId, environment.Directory, cancellation.Token));
    }

    [Fact]
    public async Task DisplayToolHeadersLeaveDurableAndModelTranscriptUnchanged()
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.TextDelta, new TextDeltaEvent("Vollständige Antwort")));
        var step = new AssistantToolStep("proof", "math.formalProof", "completed", "Ausgabe",
            InputJson: "{\"source\":\"theorem result : True := by trivial\"}", OutputJson: "{\"stdout\":\"KernelAccepted\"}", ContentOffset: 7);
        child = child with { AssistantMessage = child.AssistantMessage with { ToolSteps = [step] } };
        var parent = child.AssistantMessage with { Id = Guid.NewGuid(), ToolSteps = [Receipt(child, child.ReceiptId, JsonSerializer.Serialize(child, ProtocolJson))] };
        var restored = await SubagentChatState.ReadAsync(parent, child.AgentId);
        Assert.NotNull(restored);
        var projection = restored.ForDisplay();
        var header = Assert.Single(projection.AssistantMessage.ToolSteps!);
        Assert.True(header.DetailsDeferred);
        Assert.Null(header.InputJson); Assert.Null(header.OutputJson);
        Assert.Equal(7, header.ContentOffset);
        Assert.Equal(restored.AssistantMessage.Content, projection.AssistantMessage.Content);
        Assert.Equal(step, restored.FindToolStep(child.AssistantMessage.Id, "proof"));
        Assert.Equal(step, Assert.Single(child.AssistantMessage.ToolSteps));
        Assert.Null(restored.FindToolStep(Guid.NewGuid(), "proof"));
    }

    [Fact]
    public void CollapsedSubagentReadAlreadyCarriesTheCompleteTitleWithoutItsBody()
    {
        var child = Child();
        var step = new AssistantToolStep("read-title", "coding.read", "completed",
            InputJson: "{\"path\":\"work/calculation.py\",\"startLine\":7}",
            OutputJson: "{\"path\":\"work/calculation.py\",\"startLine\":7,\"content\":\"x = 2\\nprint(x)\\n\",\"totalLines\":500,\"truncated\":true}");
        child = child with { AssistantMessage = child.AssistantMessage with { ToolSteps = [step] } };
        var header = Assert.Single(child.ForDisplay().AssistantMessage.ToolSteps!);
        Assert.True(header.DetailsDeferred);
        Assert.Null(header.InputJson);
        Assert.Null(header.OutputJson);
        Assert.Null(header.Detail);
        Assert.Equal("work/calculation.py · 2 Zeilen gelesen (7–8) · Ausgabe gekürzt", header.DisplayHeader!.Summary);
        Assert.Equal(step, Assert.Single(child.AssistantMessage.ToolSteps!));
        var paged = child.GetToolStepPage(child.AssistantMessage.Id)!;
        Assert.Equal(header.DisplayHeader, Assert.Single(paged.Steps).DisplayHeader);
    }

    [Theory]
    [InlineData("subagent")]
    [InlineData("deepResearch")]
    public void LiveDisplayDefersAllReasoningWhileRetainingTheOriginalTranscript(string kind)
    {
        var child = Child() with { Kind = kind };
        var historical = Enumerable.Range(0, 70).Select(index => new AssistantToolStep("old-" + index,
            "assistant.reasoning", "completed", "Historischer Denkprozess " + index, UpdatedAt: Start)).ToArray();
        child = child with { AssistantMessage = child.AssistantMessage with { ToolSteps = historical } };
        child = child.Apply(Event(child, 1, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("Aktuelle Überlegung", 71)));
        var current = child.AssistantMessage.ToolSteps![^1];
        var display = child.ForDisplay();
        Assert.Equal(64, display.AssistantMessage.ToolSteps!.Count);
        Assert.Equal("Aktuelle Überlegung", current.Detail);
        Assert.All(display.AssistantMessage.ToolSteps, step =>
        {
            Assert.True(step.DetailsDeferred);
            Assert.Null(step.Detail);
        });
        Assert.True(display.ToolStepWindows![child.AssistantMessage.Id].HasMore);
        Assert.Equal("Historischer Denkprozess 0", child.AssistantMessage.ToolSteps[0].Detail);

        child = child.Apply(Event(child, 2, RunEventTypes.ReasoningDelta,
            new ReasoningDeltaEvent(" ist abgeschlossen.", 71, State: "completed")));
        Assert.Null(child.ForDisplay().AssistantMessage.ToolSteps![^1].Detail);
        Assert.Equal("Aktuelle Überlegung ist abgeschlossen.", child.AssistantMessage.ToolSteps![^1].Detail);
        var terminal = child.Apply(Event(child, 3, RunEventTypes.RunCompleted, new { }));
        Assert.All(terminal.ForDisplay().AssistantMessage.ToolSteps!, step =>
        {
            Assert.True(step.DetailsDeferred);
            Assert.Null(step.Detail);
        });
    }

    [Fact]
    public void ReasoningTextIsDisplayedOnlyWhileItIsSwitchedOnAndIsSealedBeforeAToolCall()
    {
        var child = Child();
        child = child.Apply(Event(child, 1, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("Ich prüfe ", 1)));
        child = child.Apply(Event(child, 2, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("die Annahme.", 1)));
        // Switched on, off and on again during the run: the same stored text appears, disappears and appears.
        foreach (var visible in new[] { true, false, true })
        {
            var step = Assert.Single(child.ForDisplay(visible).AssistantMessage.ToolSteps!);
            Assert.Equal(visible ? "Ich prüfe die Annahme." : null, step.Detail);
            Assert.Equal(!visible, step.DetailsDeferred);
            Assert.Null(step.OutputJson);
            Assert.Equal(step.Detail, Assert.Single(child.GetToolStepPage(child.AssistantMessage.Id, showReasoning: visible)!.Steps).Detail);
        }
        Assert.Equal("running", child.AssistantMessage.ToolSteps![0].Status);
        child = child.Apply(Event(child, 3, RunEventTypes.ModelGeneration, new ModelGenerationEvent("reasoningCompleted")));
        Assert.Equal(("completed", "Ich prüfe die Annahme."), (child.AssistantMessage.ToolSteps![0].Status, child.AssistantMessage.ToolSteps[0].Detail));
        Assert.NotNull(child.AssistantMessage.ToolSteps[0].CompletedAt);
    }

    [Fact]
    public void HiddenReasoningOfASubagentReachesTheWindowOnlyAtItsStartAndEnd()
    {
        var filter = new SubagentReasoningUpdates();
        var child = Child();
        bool Skips(SubagentChatState state, bool reasoningVisible) => filter.Holds(state, reasoningVisible, out _);
        SubagentChatState Next(long id, string type, object data) => child = child.Apply(Event(child, id, type, data));
        Assert.False(Skips(Next(1, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("A", 1)), reasoningVisible: false));
        Assert.True(Skips(Next(2, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("B", 1)), reasoningVisible: false));
        // Other updates of the subagent pass, also in the middle of its reasoning.
        Assert.False(Skips(Next(3, RunEventTypes.ModelGeneration, new ModelGenerationEvent("tokenProgress", GeneratedTokens: 12)), reasoningVisible: false));
        // A tool that ends while the subagent reasons passes too.
        child = child with { AssistantMessage = child.AssistantMessage with { ToolSteps =
            [new("t", "coding.run", "completed", null), .. child.AssistantMessage.ToolSteps!] } };
        Assert.False(Skips(child, reasoningVisible: false));
        // Visible: the piece waits a moment and is then sent with everything written until then.
        Assert.True(filter.Holds(Next(4, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("C", 1)), true, out var delay));
        Assert.InRange(delay!.Value.TotalMilliseconds, 1, 260);
        Assert.Same(child, filter.Take(child.AgentId));
        Assert.Null(filter.Take(child.AgentId));
        Assert.True(Skips(Next(5, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("D", 1)), reasoningVisible: false));
        Assert.False(Skips(Next(6, RunEventTypes.ModelGeneration, new ModelGenerationEvent("reasoningCompleted")), reasoningVisible: false));
        Assert.False(Skips(Next(7, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("E", 2)), reasoningVisible: false));
        Assert.Equal("ABCD", child.AssistantMessage.ToolSteps![1].Detail);
        // A new attempt of the same round replaces the text of the one that failed.
        Next(8, RunEventTypes.ReasoningDelta, new ReasoningDeltaEvent("Neu", 2, ReplaceFrom: 0));
        Assert.Equal("Neu", child.AssistantMessage.ToolSteps![^1].Detail);
        Assert.Equal(2_000, SubagentReasoningUpdates.PauseFor(Next(9, RunEventTypes.ReasoningDelta,
            new ReasoningDeltaEvent(new string('x', 900_000), 2))));
    }

    [Fact]
    public async Task NestedTranscriptAndNativeSnapshotSurviveDatabaseAndCoordinatorReopen()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Delegierter Auftrag", ChatMode.Coding);
        var turn = await chats.AddTurnAsync(session.Id, "Erstelle die Auswertung.");
        var child = SubagentChatState.Create(Info("Datei analysieren und Ergebnis liefern"), session.Id, Start);
        child = child.Apply(Event(child, 1, RunEventTypes.TextDelta, new TextDeltaEvent("Ergebnis $x=2$.\n\n```python\nx = 2\n```")));
        child = child.Apply(Event(child, 2, RunEventTypes.ServerToolStarted, new { tool = "web.search", callId = "persisted-search", arguments = new { query = "OpenAI Agents SDK" } }));
        child = child.Apply(Event(child, 3, RunEventTypes.ServerToolCompleted, new { tool = "web.search", callId = "persisted-search", success = true, result = new { results = new[] { new { title = "Agents SDK", url = "https://openai.github.io/openai-agents-python/" } } } }));
        child = child.Apply(Event(child, 4, RunEventTypes.RunCompleted, new { }));
        var nativePlanets = new SubagentPlanetIdentityStore(environment.Directory);
        nativePlanets.EnsureAssigned(["already-visible-native-agent", "another-native-agent"]);
        var nativePlanetIndex = nativePlanets.GetOrAssign(child.AgentId);
        await chats.SaveToolStepAsync(turn.AssistantMessage.Id, Receipt(child, child.ReceiptId, JsonSerializer.Serialize(child, ProtocolJson)));
        await environment.Get<ISettingsStore>().SaveAsync(new AppSettings { SelectedChatMode = ChatMode.Coding, ActiveSessionId = session.Id, ActiveCodingSessionId = session.Id });

        var services = new ServiceCollection(); services.AddLogging();
        services.AddMissumInfrastructure(options => options.DataDirectory = environment.Directory);
        await using var reopened = services.BuildServiceProvider(validateScopes: true);
        await reopened.GetRequiredService<IMissumDatabase>().InitializeAsync();
        var persisted = await reopened.GetRequiredService<IChatRepository>().ListMessagesAsync(session.Id);
        var restored = Assert.Single(SubagentChatState.Read(persisted));
        Assert.Equal(child.AgentId, restored.AgentId);
        Assert.Equal(child.AssistantMessage.Content, restored.AssistantMessage.Content);
        Assert.Equal(child.LastEventId, restored.LastEventId);
        Assert.Equal(child.AssistantMessage.ToolSteps!.Single().OutputJson, restored.AssistantMessage.ToolSteps!.Single().OutputJson);
        Assert.Equal(child.AssistantMessage.Id, restored.AssistantMessage.Id);
        Assert.Equal(MessageStatus.Completed, restored.AssistantMessage.Status);
        using var settings = new SettingsCoordinator(reopened.GetRequiredService<ISettingsStore>());
        await settings.InitializeAsync();
        var activity = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance); activity.Restore();
        var coordinator = new AssistantCoordinator(reopened.GetRequiredService<IChatRepository>(), reopened.GetRequiredService<IDocumentIngestor>(),
            reopened.GetRequiredService<IContextAssembler>(), reopened.GetRequiredService<IAssistantAttachmentRepository>(), reopened.GetRequiredService<IChatArtifactRepository>(),
            reopened.GetRequiredService<IConversationSnapshotRepository>(), null, settings, activity);
        var snapshot = JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(), JsonSerializerOptions.Web);
        AssertChildSnapshot(snapshot, child);
        JsonElement conversation = default;
        await coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "conversation.refresh", "subagent-reopen",
            JsonSerializer.SerializeToElement(new { sessionId = session.Id })), (type, payload, _) =>
            { Assert.Equal("conversation.snapshot", type); conversation = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web); return Task.CompletedTask; });
        AssertChildSnapshot(conversation, child);
        Assert.Equal(nativePlanetIndex, Assert.Single(snapshot.GetProperty("subagents").EnumerateArray()).GetProperty("planetIndex").GetInt32());
        Assert.Equal(nativePlanetIndex, Assert.Single(conversation.GetProperty("subagents").EnumerateArray()).GetProperty("planetIndex").GetInt32());
        JsonElement liveChild = default;
        await coordinator.EmitMissumAiUpdateAsync(new(MissumAiAssistantUpdateKind.SubagentChanged,
            turn.AssistantMessage, Subagent: child), (type, payload, _) =>
            {
                if (type == "subagent.snapshot") liveChild = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
                return Task.CompletedTask;
            }, "same-native-planet");
        Assert.Equal(nativePlanetIndex, liveChild.GetProperty("planetIndex").GetInt32());
    }

    [Fact]
    public async Task ResumedAgentAndPreviousAttemptRemainReadableAfterDatabaseAndCoordinatorReopen()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Fortgesetzte Forschung", ChatMode.ClaudeScience);
        var turn = await chats.AddTurnAsync(session.Id, "Führe die Herleitung vollständig aus.");
        var original = SubagentChatState.Create(Info("Alternative Herleitung prüfen"), session.Id, Start);
        original = original.Apply(Event(original, 20, RunEventTypes.TextDelta, new TextDeltaEvent("Bisheriger Ansatz $E=mc^2$.")));
        original = original.Apply(Event(original, 21, RunEventTypes.ServerToolStarted,
            new { tool = "coding.read", callId = "previous-read", arguments = new { path = "theory.md" } }));
        original = original.Apply(Event(original, 22, RunEventTypes.RunCancelled, new { }));
        var artifact = new ChatArtifact(Guid.NewGuid(), turn.AssistantMessage.Id, Guid.NewGuid(), "previous-plot",
            "previous-plot.png", "image/png", new string('a', 64), 12, "local", Start);
        original = original with { Artifacts = [artifact] };
        await chats.SaveToolStepAsync(turn.AssistantMessage.Id,
            Receipt(original, original.ReceiptId, await original.PersistAsync(environment.Directory)));

        var at = Start.AddMinutes(1);
        var resumed = original.ObserveLifecycle(Info("Alternative Herleitung prüfen") with
            { RunId = "resumed-child", ParentRunId = "resumed-parent" }, 1, at, started: true);
        resumed = resumed.Apply(new RunEvent(1, resumed.RunId, RunEventTypes.TextDelta, at.AddSeconds(1),
            JsonSerializer.SerializeToElement(new TextDeltaEvent("Ergänzte Herleitung."), ProtocolJson)));
        resumed = resumed.Apply(new RunEvent(2, resumed.RunId, RunEventTypes.RunCompleted, at.AddSeconds(2),
            JsonSerializer.SerializeToElement(new { }, ProtocolJson))) with { ProjectionRevision = 40 };
        await chats.SaveToolStepAsync(turn.AssistantMessage.Id,
            Receipt(resumed, resumed.ReceiptId, await resumed.PersistAsync(environment.Directory)));
        await environment.Get<ISettingsStore>().SaveAsync(new AppSettings
            { SelectedChatMode = ChatMode.ClaudeScience, ActiveSessionId = session.Id, ActiveClaudeScienceSessionId = session.Id });

        var services = new ServiceCollection(); services.AddLogging();
        services.AddMissumInfrastructure(options => options.DataDirectory = environment.Directory);
        await using var reopened = services.BuildServiceProvider(validateScopes: true);
        await reopened.GetRequiredService<IMissumDatabase>().InitializeAsync();
        var persisted = await reopened.GetRequiredService<IChatRepository>().ListMessagesAsync(session.Id);
        var restored = Assert.Single(SubagentChatState.Read(persisted, environment.Directory));
        Assert.Equal(resumed.RunId, restored.RunId);
        Assert.Equal(2, restored.LastEventId);
        Assert.Equal(original.AssistantMessage.Content, restored.PreviousMessages![1].Content);
        Assert.Equal("cancelled", Assert.Single(restored.PreviousMessages[1].ToolSteps!).Status);
        Assert.Equal(artifact.Id, Assert.Single(restored.PreviousMessageArtifacts![original.AssistantMessage.Id.ToString()]).Id);

        using var settings = new SettingsCoordinator(reopened.GetRequiredService<ISettingsStore>());
        await settings.InitializeAsync();
        var activity = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance); activity.Restore();
        var coordinator = new AssistantCoordinator(reopened.GetRequiredService<IChatRepository>(), reopened.GetRequiredService<IDocumentIngestor>(),
            reopened.GetRequiredService<IContextAssembler>(), reopened.GetRequiredService<IAssistantAttachmentRepository>(), reopened.GetRequiredService<IChatArtifactRepository>(),
            reopened.GetRequiredService<IConversationSnapshotRepository>(), null, settings, activity);
        var snapshot = JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(), JsonSerializerOptions.Web);
        var child = Assert.Single(snapshot.GetProperty("subagents").EnumerateArray());
        Assert.Equal(resumed.RunId, child.GetProperty("runId").GetString());
        Assert.Equal(40, child.GetProperty("projectionRevision").GetInt64());
        Assert.Equal(at, child.GetProperty("attemptStartedAt").GetDateTimeOffset());
        Assert.True(child.GetProperty("transcriptDeferred").GetBoolean());
        child = await LoadChildAsync(coordinator, turn.AssistantMessage.Id, resumed);
        var projected = child.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(4, projected.Length);
        Assert.Equal(original.AssistantMessage.Content, projected[1].GetProperty("content").GetString());
        Assert.Equal("cancelled", projected[1].GetProperty("status").GetString());
        Assert.Equal(artifact.Id, Assert.Single(projected[1].GetProperty("artifacts").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal("Ergänzte Herleitung.", projected[3].GetProperty("content").GetString());
        Assert.Equal(resumed.AssistantMessage.Id, child.GetProperty("runMessageId").GetGuid());
    }

    private static void AssertChildSnapshot(JsonElement snapshot, SubagentChatState expected)
    {
        var child = Assert.Single(snapshot.GetProperty("subagents").EnumerateArray());
        Assert.Equal(expected.AgentId, child.GetProperty("agentId").GetString());
        Assert.False(child.GetProperty("isRunning").GetBoolean());
        var messages = child.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal(child.GetProperty("transcriptDeferred").GetBoolean() ? "" : expected.UserMessage.Content, messages[0].GetProperty("content").GetString());
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        Assert.Equal(child.GetProperty("transcriptDeferred").GetBoolean() ? "" : expected.AssistantMessage.Content, messages[1].GetProperty("content").GetString());
        Assert.Equal("completed", messages[1].GetProperty("status").GetString());
        Assert.Equal(expected.AssistantMessage.Id, child.GetProperty("runMessageId").GetGuid());
        if (child.GetProperty("transcriptDeferred").GetBoolean()) Assert.Empty(messages[1].GetProperty("toolSteps").EnumerateArray());
        else Assert.Equal(expected.AgentId, Assert.Single(messages[1].GetProperty("toolSteps").EnumerateArray()).GetProperty("agentId").GetString());
    }

    private static async Task<JsonElement> LoadChildAsync(AssistantCoordinator coordinator, Guid parentMessageId, SubagentChatState child)
    {
        JsonElement hydrated = default;
        await coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "subagent.load", "hydrate-child",
            JsonSerializer.SerializeToElement(new { sessionId = child.SessionId, parentMessageId, agentId = child.AgentId, runId = child.RunId })), (type, payload, _) =>
            { Assert.Equal("subagent.snapshot", type); hydrated = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web); return Task.CompletedTask; });
        return hydrated;
    }

    private static SubagentRunEvent Info(string task = "Analysiere die Datei") => new("parent-run", "child-run", "child-agent", task, "local-model", RunState.Running);

    [Fact]
    public async Task AccessAndModeSurviveUpdatesPersistenceAndReceipts()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var child = SubagentChatState.Create(Info() with { Access = SubagentAccess.ReadAndRun }, Guid.NewGuid(), Start);
        Assert.Equal(("read+run", null), (child.Access, child.Mode));
        child = child.ObserveLifecycle(Info() with { Mode = SubagentPlacement.Parallel, GpuIndex = 1 }, 1, Start, started: false);
        Assert.Equal(("read+run", "parallel"), (child.Access, child.Mode));
        child = child.ObserveLifecycle(Info() with { Mode = SubagentPlacement.Sequential, GpuIndex = 0 }, 2, Start, started: false);
        Assert.Equal(("read+run", "sequential"), (child.Access, child.Mode));

        // Inline in the parent's step, and as a descriptor of a transcript file.
        foreach (var stored in new[] { child, child with { AssistantMessage = child.AssistantMessage with { Content = new string('x', LargeTranscriptCharacters) } } })
        {
            var receipt = await stored.PersistAsync(environment.Directory);
            Assert.Equal(!ReferenceEquals(stored, child), receipt.Contains("subagentStorageKey", StringComparison.Ordinal));
            var owner = child.AssistantMessage with { ToolSteps = [Receipt(child, child.ReceiptId, receipt)] };
            var restored = (await SubagentChatState.ReadAsync(owner, child.AgentId, environment.Directory))!;
            Assert.Equal(("read+run", "sequential"), (restored.Access, restored.Mode));
            var summary = Assert.Single(SubagentChatState.ReadSummaries([owner]));
            Assert.Equal(("read+run", "sequential"), (summary.Access, summary.Mode));
        }

        // A chat from before the access levels has neither and still opens.
        var older = System.Text.Json.Nodes.JsonNode.Parse(await (child with { AgentId = "older" }).PersistAsync(environment.Directory))!.AsObject();
        older.Remove("access"); older.Remove("mode");
        var parent = child.AssistantMessage with { ToolSteps = [Receipt(child, "older-receipt", older.ToJsonString())] };
        var old = (await SubagentChatState.ReadAsync(parent, "older", environment.Directory))!;
        Assert.Null(old.Access);
        Assert.Null(old.Mode);
    }

    private static RunEvent Adoption(SubagentChatState child, string consumer) => new(10, consumer, "subagent.continuationState",
        Start.AddMinutes(1), JsonSerializer.SerializeToElement(new
        {
            sourceParentRunId = child.ParentRunId, adoptedFromParentRunId = child.ParentRunId,
            children = new[] { new { runId = child.RunId, agentId = child.AgentId, task = child.UserMessage.Content,
                state = child.Status, isRunning = child.IsRunning } },
        }, ProtocolJson));
    private static SubagentChatState Child() => SubagentChatState.Create(Info(), Guid.NewGuid(), Start);
    private static RunEvent Event(SubagentChatState child, long id, string type, object data) => new(id, child.RunId, type, Start.AddSeconds(id), JsonSerializer.SerializeToElement(data, ProtocolJson));
    private static AssistantToolStep Receipt(SubagentChatState child, string id, string json) => new(id, "subagent", child.IsRunning ? "running" : child.Status, child.UserMessage.Content,
        OutputJson: json, StartedAt: Start, UpdatedAt: Start.AddMinutes(1));
}
