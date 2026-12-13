using System.Globalization;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Tests;

public sealed class ReasoningLoopGuardTests
{
    // Original repeated passage from the overnight Coding incident, round 133.
    internal const string NightPassage = "Eigentlich: Ich sollte den Bericht erstellen. Die Kernarbeit ist abgeschlossen. "
        + "Ich erstelle den Abschlussbericht. Die Kernarbeit ist abgeschlossen. Die verbleibenden Subagent-Erwähnungen "
        + "werden im Bericht angeben. Aber zuerst: Ich sollte die verbleibenden Subagent-Erwähnungen prüfen. ";

    [Fact]
    public void SustainedRepetitionStopsWithBoundedDiagnosticContext()
    {
        var guard = new ReasoningLoopGuard();
        var failure = Assert.Throws<ReasoningLoopDetectedException>(() =>
        {
            for (var index = 0; index < 300; index++) guard.ObserveReasoning(NightPassage);
        });
        Assert.Equal("reasoning_repetition", failure.FailureKind);
        Assert.InRange(failure.ReasoningWords, 1280, 1800);
        Assert.InRange(failure.ReasoningTail.Length, 1, 16_384);
        Assert.Contains("Bericht erstellen", failure.ReasoningTail);
        Assert.False(ModelRuntimeClient.IsTransientInferenceFailure(failure));
    }

    [Fact]
    public void FragmentBoundariesDoNotHideRepeatedSequences()
    {
        var guard = new ReasoningLoopGuard();
        var text = string.Concat(Enumerable.Repeat(NightPassage, 100));
        var failure = Assert.Throws<ReasoningLoopDetectedException>(() =>
        {
            foreach (var character in text) guard.ObserveReasoning(character.ToString());
        });
        Assert.Equal("reasoning_repetition", failure.FailureKind);
    }

    [Fact]
    public void ShortReconsiderationAndLongNovelReasoningAreAllowed()
    {
        var guard = new ReasoningLoopGuard();
        for (var index = 0; index < 10; index++) guard.ObserveReasoning(NightPassage);
        for (var index = 0; index < 20_000; index++)
            guard.ObserveReasoning("Schritt" + index.ToString(CultureInfo.InvariantCulture) + " ");
        Assert.True(guard.ReasoningWords > 20_000);
        Assert.InRange(guard.StoredSequenceCount, 1, 8192);
    }

    [Fact]
    public void OnlyNovelVisibleContentRestartsReasoningPhase()
    {
        var guard = new ReasoningLoopGuard();
        for (var index = 0; index < 4; index++) guard.ObserveReasoning(NightPassage);
        var words = guard.ReasoningWords;
        Assert.True(words > 0);
        // Whitespace and an answer the model merely repeats are no progress: the reasoning phase continues.
        Assert.False(guard.ObserveResponseProgress(" \n"));
        Assert.True(guard.ObserveResponseProgress("Ein konkretes neues Zwischenergebnis."));
        Assert.Equal(0, guard.ReasoningWords);
        // The sequence that spans the seam of the first repetition is new once; after that the answer is familiar.
        guard.ObserveResponseProgress("Ein konkretes neues Zwischenergebnis.");
        guard.ObserveReasoning(NightPassage);
        words = guard.ReasoningWords;
        for (var index = 0; index < 100; index++)
            Assert.False(guard.ObserveResponseProgress("Ein konkretes neues Zwischenergebnis."));
        Assert.Equal(words, guard.ReasoningWords);
    }

    [Fact]
    public void ReasoningThatKeepsAdvancingIsNeverStoppedHoweverLongItTakes()
    {
        // No time limit: only the text and its course count. A very long chain of new thoughts passes.
        var guard = new ReasoningLoopGuard();
        for (var index = 0; index < 60_000; index++)
            guard.ObserveReasoning($"Schritt {index.ToString(CultureInfo.InvariantCulture)} prüft Fall {(index * 7919L % 100_003).ToString(CultureInfo.InvariantCulture)} neu. ");
        Assert.True(guard.ReasoningWords > 300_000);
        // The guard has no notion of time at all.
        Assert.DoesNotContain(typeof(ReasoningLoopGuard).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public),
            field => field.FieldType == typeof(TimeSpan) || field.FieldType == typeof(TimeSpan?) || field.FieldType == typeof(DateTimeOffset));
    }

    [Fact]
    public void RepetitionIsReportedWithTheReasoningTextThatShowsIt()
    {
        var guard = new ReasoningLoopGuard();
        var failure = Assert.Throws<ReasoningLoopDetectedException>(() =>
        {
            for (var index = 0; index < 300; index++) guard.ObserveReasoning(NightPassage);
        });
        Assert.Equal("reasoning_repetition", failure.FailureKind);
        Assert.DoesNotContain("Zeitlimit", failure.Message);
        Assert.Contains(NightPassage.Trim()[..20], failure.ReasoningTail);
    }

    [Fact]
    public void UnspacedCjkReasoningCanAlsoBeDetected()
    {
        var guard = new ReasoningLoopGuard();
        Assert.Throws<ReasoningLoopDetectedException>(() => guard.ObserveReasoning(
            string.Concat(Enumerable.Repeat("我应该完成报告然后再次检查所有内容", 200))));
    }
}
