using System.Collections.Concurrent;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class SpeechStreamingTests
{
    [Fact]
    public async Task ScienceNarrationPlaysBeforeCompletionAndReplayDoesNotRepeatIt()
    {
        var initial = Message();
        var spoken = new ConcurrentQueue<string>();
        using var signal = new SemaphoreSlim(0);
        var chunks = new ConcurrentQueue<SpeechStreamingChunk>();
        using var session = new SpeechStreamingSession(initial, (chunk, _) =>
        {
            spoken.Enqueue(chunk.Text);
            chunks.Enqueue(chunk);
            signal.Release();
            return Task.CompletedTask;
        });
        var narration = new AssistantToolStep("science-introduction", "assistant.narration", "running", "Ich untersuche die Frage.");
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { ToolSteps = [narration] }));
        Assert.Empty(spoken);
        var current = initial with { ToolSteps = [narration with { Status = "completed" }] };
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, current));
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(session.Completion.IsCompleted);
        session.Observe(new(MissumAiAssistantUpdateKind.Started, current));
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, current));
        session.Observe(new(MissumAiAssistantUpdateKind.Completed, current));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Ich untersuche die Frage.", Assert.Single(spoken));
        var narratedChunk = Assert.Single(chunks);
        Assert.Equal(narration.Id, narratedChunk.SourceStepId);
        Assert.Equal(0, narratedChunk.SourceOffset);
        Assert.Equal(narration.Detail, narratedChunk.SourceMarkdown);
        using var resumed = new SpeechStreamingSession(current, (text, _) => { spoken.Enqueue(text.Text); return Task.CompletedTask; });
        resumed.Observe(new(MissumAiAssistantUpdateKind.Completed, current));
        await resumed.Completion;
        Assert.Single(spoken);
    }

    [Fact]
    public async Task AutomaticNarrationWaitsForCompleteBlockAndSpeaksBothSentencesTogether()
    {
        const string first = "Die neuen Tests bestehen.";
        const string second = "Ich prüfe jetzt zusätzlich die vorhandenen Modellrouting-Tests, um die Regression zu bestätigen.";
        var initial = Message();
        var spoken = new ConcurrentQueue<string>();
        using var session = new SpeechStreamingSession(initial, (text, _) =>
        {
            spoken.Enqueue(text.Text);
            return Task.CompletedTask;
        }) { WaitForActionBoundary = true };
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = first + " " }));
        Assert.Empty(spoken);
        var full = initial with { Content = first + " " + second };
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, full));
        Assert.Empty(spoken);
        var tool = new AssistantToolStep("test", "coding.command", "running", "Tests");
        session.Observe(new(MissumAiAssistantUpdateKind.Status, full, ToolStep: tool));
        session.Observe(new(MissumAiAssistantUpdateKind.Status, full, ToolStep: tool));
        session.Observe(new(MissumAiAssistantUpdateKind.Completed, full));
        await session.Completion;
        Assert.Equal(first + " " + second, Assert.Single(spoken));
    }

    [Theory]
    [InlineData("Ich prüfe jetzt die Datei.", "Ich prüfe jetzt die Datei.")]
    [InlineData("**Zuerst** prüfe ich die Datei.", "Zuerst prüfe ich die Datei.")]
    [InlineData("\n### Zunächst prüfe ich die Datei.", "Zunächst prüfe ich die Datei.")]
    public async Task CodingTokenStreamPreservesTheFirstWordThroughTheActualSpeechPlan(string narration, string expected)
    {
        var initial = Message();
        var synthesisText = new ConcurrentQueue<string>();
        using var spoken = new SemaphoreSlim(0);
        using var session = new SpeechStreamingSession(initial, (text, _) =>
        {
            // Follow the same normalization and segmentation as SpeakCoreAsync.
            var units = SpeechSourceSegmentation.CreateUnits(text.Text);
            var segments = SpeechSourceSegmentation.CreateDirectSegments(units,
                MicrophoneTranscriptionService.PrepareSpeechText(text.Text));
            foreach (var segment in segments) synthesisText.Enqueue(segment.Text);
            spoken.Release();
            return Task.CompletedTask;
        });
        var reasoning = new AssistantToolStep("thinking", "assistant.reasoning", "running", "INTERNAL_REASONING");
        session.Observe(new(MissumAiAssistantUpdateKind.Status, initial, ToolStep: reasoning));
        for (var length = 1; length <= narration.Length; length++)
        {
            var partial = initial with { Content = narration[..length] };
            session.Observe(new(MissumAiAssistantUpdateKind.Delta, partial));
            session.Observe(new(MissumAiAssistantUpdateKind.Status, partial, ToolStep: reasoning));
        }
        Assert.Empty(synthesisText);
        var final = initial with { Content = narration };
        var tool = new AssistantToolStep("read", "coding.read", "running", "TOOL_DETAIL");
        session.Observe(new(MissumAiAssistantUpdateKind.Status, final, ToolStep: tool));
        Assert.True(await spoken.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(expected, Assert.Single(synthesisText));
        session.Observe(new(MissumAiAssistantUpdateKind.Completed, final));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, Assert.Single(synthesisText));
        Assert.Null(session.Failure);
    }

    [Fact]
    public async Task AssistantTextPlaysDuringTwoDeltasWithoutAMicrophoneSessionAndFinishesOnlyTheRemainingText()
    {
        var initial = Message();
        var spoken = new ConcurrentQueue<string>();
        using var signal = new SemaphoreSlim(0);
        using var session = new SpeechStreamingSession(initial, (text, _) =>
        {
            spoken.Enqueue(text.Text);
            signal.Release();
            return Task.CompletedTask;
        });
        const string first = "Der erste Satz wird bereits vorgelesen. ";
        const string second = "Der zweite Satz folgt während des Laufs. ";
        const string remainder = "Der letzte Abschnitt ohne Satzzeichen";
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = first }));
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(session.Completion.IsCompleted);
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = first + second + remainder }));
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, spoken.Count);
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = first }));
        var final = new MissumAiAssistantUpdate(MissumAiAssistantUpdateKind.Completed,
            initial with { Content = first + second + remainder, Status = MessageStatus.Completed });
        session.Observe(final);
        session.Observe(final);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([first.Trim(), second.Trim(), remainder], spoken.ToArray());
        Assert.Null(session.Failure);
    }

    [Fact]
    public async Task StoppingCancelsCurrentAudioAndDiscardsQueuedAndFutureTextUntilANewSession()
    {
        var initial = Message();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var session = new SpeechStreamingSession(initial, async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        const string text = "Erster Satz. Zweiter Satz. Dritter Satz. ";
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = text }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Cancel();
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = text + "Vierter Satz. " }));
        session.Observe(new(MissumAiAssistantUpdateKind.Completed, initial with { Content = text + "Vierter Satz. Rest" }));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, calls);
        Assert.True(session.WasCancelled);
        Assert.Null(session.Failure);
    }

    [Theory]
    [InlineData(MissumAiAssistantUpdateKind.Cancelled)]
    [InlineData(MissumAiAssistantUpdateKind.Failed)]
    public async Task AStoppedOrFailedRunNeverReadsItsFallbackError(MissumAiAssistantUpdateKind kind)
    {
        var initial = Message();
        var spoken = new ConcurrentQueue<string>();
        using var session = new SpeechStreamingSession(initial, (text, _) => { spoken.Enqueue(text.Text); return Task.CompletedTask; });
        session.Observe(new(kind, initial with { Content = "Keine Antwort erzeugt", Error = "Keine Antwort erzeugt" }));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(spoken);
    }

    [Fact]
    public async Task ARealToolBoundaryFlushesFinishedNarrationButNeverSpeaksToolDetailsOrInputs()
    {
        var initial = Message();
        var spoken = new ConcurrentQueue<string>();
        using var signal = new SemaphoreSlim(0);
        using var session = new SpeechStreamingSession(initial, (text, _) => { spoken.Enqueue(text.Text); signal.Release(); return Task.CompletedTask; });
        var current = initial with { Content = "Ich prüfe jetzt die Datei." };
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, current));
        Assert.Empty(spoken);
        var tool = new AssistantToolStep("read", "coding.read", "running", "DO_NOT_SPEAK_TOOL_DETAIL",
            InputJson: "{\"path\":\"DO_NOT_SPEAK_INPUT\"}", OutputJson: "{\"stdout\":\"DO_NOT_SPEAK_STDOUT\"}");
        session.Observe(new(MissumAiAssistantUpdateKind.Status, current, ToolStep: tool));
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Ich prüfe jetzt die Datei.", Assert.Single(spoken));
        session.Observe(new(MissumAiAssistantUpdateKind.Completed, current));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(spoken);
    }

    [Fact]
    public async Task TheLastSentenceIsReadWhenTheToolCallBeginsAndNotOnlyWhenTheToolStarts()
    {
        const string first = "Die Zahlen sind geprüft.";
        const string second = "Ich trage jetzt den Phase-Eintrag in Changes.md ein; die Felder zur Abschlussprüfung und zum Bau bleiben zunächst als Platzhalter.";
        foreach (var state in new[] { "toolCallGeneration", "toolSelected" })
        {
            var (initial, session, spoken, signal) = Listen();
            using (session)
            {
                var full = initial with { Content = first + " " + second };
                session.Observe(new(MissumAiAssistantUpdateKind.Delta, full));
                Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
                session.Observe(new(MissumAiAssistantUpdateKind.Status, full, GenerationState: "tokenProgress"));
                session.Observe(new(MissumAiAssistantUpdateKind.Status, full, GenerationState: state));
                Assert.True(await signal.WaitAsync(SpeechStreamingSession.SentenceIdle / 2), "The signal itself must release the sentence.");
                Assert.Equal(2, spoken.Count);
                session.Observe(new(MissumAiAssistantUpdateKind.Status, full, ToolStep: new("write", "coding.write", "running", "Eintrag")));
                session.Observe(new(MissumAiAssistantUpdateKind.Completed, full));
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(2, spoken.Count);
            }
        }
    }

    [Fact]
    public async Task ThinkingBehindTheTextReleasesItButThinkingBeforeItDoesNot()
    {
        var (initial, session, spoken, signal) = Listen();
        using var owned = session;
        const string text = "Ich prüfe folgende Datei:";
        var current = initial with { Content = text };
        var thinking = new AssistantToolStep("thinking", "assistant.reasoning", "running", "INTERNAL", ContentOffset: 0);
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, current));
        session.Observe(new(MissumAiAssistantUpdateKind.Status, current, ToolStep: thinking));
        Assert.False(await signal.WaitAsync(100));
        session.Observe(new(MissumAiAssistantUpdateKind.Status, current, ToolStep: thinking with { Id = "next", ContentOffset = text.Length }));
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(text, Assert.Single(spoken));
    }

    [Fact]
    public async Task ADisplayedSentenceIsReadWithoutAnyFurtherEvent()
    {
        var (initial, session, spoken, signal) = Listen();
        using var owned = session;
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = "Version 3." }));
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = "Version 3.14 ist fertig." }));
        Assert.False(await signal.WaitAsync(SpeechStreamingSession.SentenceIdle / 2));
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Version drei Komma eins vier ist fertig.", Assert.Single(spoken));
        var next = initial with { Content = "Version 3.14 ist fertig. Danach folgt der Rest." };
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, next));
        session.Observe(new(MissumAiAssistantUpdateKind.Completed, next));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Danach folgt der Rest.", spoken.Last());
        Assert.Equal(2, spoken.Count);
    }

    [Fact]
    public void WaitingTextIsReleasedCompletelyButAnOpenCodeBlockStaysSilent()
    {
        var buffer = new SpeechStreamingTextBuffer();
        Assert.Empty(buffer.Take("Ohne Satzzeichen am Ende"));
        Assert.Empty(buffer.TakeWaiting(flushBlock: false));
        Assert.Equal("Ohne Satzzeichen am Ende", Assert.Single(buffer.TakeWaiting(flushBlock: true)).Text);
        Assert.False(buffer.HasWaitingText);
        const string code = "Ohne Satzzeichen am Ende\n\n```python\nprint('DO_NOT_READ.')";
        Assert.Empty(buffer.Take(code));
        Assert.Empty(buffer.TakeWaiting(flushBlock: true));
        Assert.Equal("Weiter.", Assert.Single(buffer.Take(code + "\nx = 1.\n```\nWeiter. ")).Text);
    }

    private static (ChatMessage Initial, SpeechStreamingSession Session, ConcurrentQueue<string> Spoken, SemaphoreSlim Signal) Listen()
    {
        var initial = Message();
        var spoken = new ConcurrentQueue<string>();
        var signal = new SemaphoreSlim(0);
        return (initial, new(initial, (chunk, _) => { spoken.Enqueue(chunk.Text); signal.Release(); return Task.CompletedTask; }), spoken, signal);
    }

    [Fact]
    public async Task ResumeSkipsStoredTextAndPreservesAnOpenLongFenceUntilItsActualClosingMarker()
    {
        const string baseline = "Bereits gespeicherte Erklärung.\n````python\nprint('bereits";
        var initial = Message(baseline);
        var spoken = new ConcurrentQueue<string>();
        using var session = new SpeechStreamingSession(initial, (text, _) => { spoken.Enqueue(text.Text); return Task.CompletedTask; });
        var content = baseline + " gespeichert')\n```\nDO_NOT_READ_THIS_CODE. \n";
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = content }));
        Assert.Empty(spoken);
        content += "````\nNeue Erklärung wird vorgelesen. ";
        session.Observe(new(MissumAiAssistantUpdateKind.Delta, initial with { Content = content }));
        session.Observe(new(MissumAiAssistantUpdateKind.Completed, initial with { Content = content }));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Neue Erklärung wird vorgelesen.", Assert.Single(spoken));
    }

    [Fact]
    public void StreamingBoundariesPreserveDecimalAndInlineCodeAndLeaveUnfinishedTextForCompletion()
    {
        var buffer = new SpeechStreamingTextBuffer();
        Assert.Empty(buffer.Take("Version 3."));
        var content = "Version 3.14 nutzt `a.b()` zuverlässig. Noch offen";
        Assert.Equal("Version drei Komma eins vier nutzt a.b() zuverlässig.", Assert.Single(buffer.Take(content)).Text);
        Assert.Empty(buffer.Take(content));
        Assert.Equal("Noch offen", Assert.Single(buffer.Take(content, complete: true)).Text);
        Assert.Empty(buffer.Take(content, complete: true));
    }

    [Fact]
    public void RevisedTextIsReadFromTheRevisedSentenceAndReadingGoesOn()
    {
        // A retried model turn (model switched, run continued) rewrites text that was already read.
        var buffer = new SpeechStreamingTextBuffer("Schon vorhanden.\n\n");
        Assert.Equal("Ich prüfe zuerst die Datei.", Assert.Single(buffer.Take("Schon vorhanden.\n\nIch prüfe zuerst die Datei. Dann")).Text);
        // The turn is retracted behind the read sentence and written anew.
        Assert.Empty(buffer.Take("Schon vorhanden.\n\nIch prüfe"));
        var revised = Assert.Single(buffer.Take("Schon vorhanden.\n\nIch prüfe zuerst das Skript. Danach"));
        Assert.Equal("Ich prüfe zuerst das Skript.", revised.Text);
        Assert.Equal("Schon vorhanden.\n\n".Length, revised.SourceOffset);
        Assert.Equal("Danach folgt der Rest.", Assert.Single(buffer.Take("Schon vorhanden.\n\nIch prüfe zuerst das Skript. Danach folgt der Rest.", complete: true)).Text);
    }

    [Fact]
    public void ARevisionFarBackInALongAnswerIsNotRepeatedButLaterTextIsStillRead()
    {
        var tail = string.Concat(Enumerable.Repeat("Dieser Satz wurde bereits vorgelesen. ", 40));
        var buffer = new SpeechStreamingTextBuffer();
        Assert.NotEmpty(buffer.Take("Erste Fassung. " + tail));
        Assert.True(tail.Length > SpeechStreamingTextBuffer.MaximumRevisedReplay);
        Assert.Empty(buffer.Take("Andere Fassung. " + tail));
        Assert.Equal("Neuer Satz.", Assert.Single(buffer.Take("Andere Fassung. " + tail + "Neuer Satz. ")).Text);
    }

    [Fact]
    public void LiveChunkRangesStayAbsoluteAcrossSoftLineBreaksAndSkippedCode()
    {
        const string prefix = "Bereits gelesen.\r\n\r\n```cs\r\nvar a = 1;\r\n```\r\n";
        const string wrapped = "Dieser Satz läuft\r\nüber zwei Zeilen.";
        const string tail = "Dieser Satz ist erst nach Abschluss vollständig";
        var buffer = new SpeechStreamingTextBuffer("Bereits gelesen.");
        Assert.Empty(buffer.Take(prefix + "Dieser Satz läuft\r\n"));
        var sentence = Assert.Single(buffer.Take(prefix + wrapped + " " + tail));
        Assert.Equal(prefix.Length, sentence.SourceOffset);
        Assert.Equal(wrapped + " ", sentence.SourceMarkdown);
        Assert.Equal("Dieser Satz läuft über zwei Zeilen.", sentence.Text);
        var remainder = Assert.Single(buffer.Take(prefix + wrapped + " " + tail, complete: true));
        Assert.Equal(prefix.Length + wrapped.Length + 1, remainder.SourceOffset);
        Assert.Equal(tail, remainder.SourceMarkdown);
    }

    private static ChatMessage Message(string content = "") => new(Guid.NewGuid(), Guid.NewGuid(), ChatRole.Assistant,
        content, MessageStatus.Streaming, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
}
