using System.Text.Json;
using Missum.App.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// MISSUM_SMOKE_UI_RESPONSIVENESS=reasoning-toggle: "Denkprozess anzeigen" is switched on, off and on again
    /// while a run with a long hidden reasoning is in progress. The reasoning written so far must appear as it is,
    /// without a fade per piece and without stalling the window, and what the model writes afterwards must still
    /// fade in. MISSUM_SMOKE_REASONING_BASELINE=1 additionally measures the former behavior (the whole reasoning
    /// replayed from its start) for comparison. Writes native-reasoning-toggle-validation.json.
    /// </summary>
    private async Task VerifyReasoningToggleSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Isoliertes Testprofil erforderlich.");
        var reasoningBefore = _settings.Current.IsReasoningVisible;
        var failures = new List<string>();
        var runs = new List<object>();
        try
        {
            var joined = await RunReasoningToggleAsync(original, replay: false);
            runs.Add(joined.Report);
            failures.AddRange(joined.Failures);
            var subagent = await RunSubagentReasoningToggleAsync(original);
            runs.Add(subagent.Report);
            failures.AddRange(subagent.Failures);
            if (Environment.GetEnvironmentVariable("MISSUM_SMOKE_REASONING_BASELINE") == "1")
                runs.Add((await RunReasoningToggleAsync(original, replay: true)).Report);
        }
        finally
        {
            await _settings.UpdateAsync(current => current with { IsReasoningVisible = reasoningBefore });
            ApplyEvent("state.snapshot", original);
            RenderMessagesNow();
        }
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-reasoning-toggle-validation.json"),
            JsonSerializer.Serialize(new { passed = failures.Count == 0, failures, runs, modelRequests = 0, userDataModified = false }), _lifetime.Token);
        if (failures.Count > 0) throw new InvalidOperationException("Denkprozess umschalten: " + string.Join(" | ", failures));
    }

    /// <summary>The same switch while the tab of a running subagent is open.</summary>
    private async Task<(object Report, List<string> Failures)> RunSubagentReasoningToggleAsync(JsonElement original)
    {
        await _settings.UpdateAsync(current => current with { IsReasoningVisible = true });
        Guid session = Guid.NewGuid(), run = Guid.NewGuid(), childRun = Guid.NewGuid();
        string parent = Guid.NewGuid().ToString(), id = Guid.NewGuid().ToString(), agentId = "reasoning-toggle:" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        snapshot["activeSessionId"] = snapshot["activeRunSessionId"] = JsonSerializer.SerializeToElement(session);
        snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
        snapshot["runId"] = JsonSerializer.SerializeToElement(run);
        snapshot["runMessageId"] = JsonSerializer.SerializeToElement(parent);
        snapshot["subagents"] = JsonSerializer.SerializeToElement(Array.Empty<object>());
        snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id = parent, sessionId = session, role = "assistant",
            content = "Ich delegiere die Prüfung.", status = "streaming", createdAt = now, updatedAt = now } });
        ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
        var revision = 0;
        void Child(string status, string detail) => ApplyEvent("subagent.snapshot", JsonSerializer.SerializeToElement(new
        {
            sessionId = session, agentId, runId = childRun, parentRunId = run, title = "Annahme prüfen", status = "running", isRunning = true,
            parentMessageId = parent, runMessageId = id, projectionRevision = ++revision, transcriptRevision = revision,
            generationState = "generating", generationUpdatedAt = DateTimeOffset.UtcNow,
            messages = new object[]
            {
                new { id = "ffffffff-ffff-ffff-ffff-ffffffffffff", sessionId = session, role = "user", status = "completed",
                    content = "Prüfe die Annahme.", createdAt = now, updatedAt = now },
                new { id, sessionId = session, role = "assistant", status = "streaming", content = "", createdAt = now,
                    updatedAt = DateTimeOffset.UtcNow, toolSteps = new[] { new { id = "child-reasoning", tool = "assistant.reasoning", agentId,
                        status, contentOffset = 0, detail } } },
            },
        }, JsonOptions));
        const string first = "Ich vergleiche die Annahme mit der Messreihe.";
        Child("running", first);
        await ActivateSubagentTabAsync(_subagents[agentId]);
        int Blocks() => _messageViews.TryGetValue(id, out var entry) ? Descendants(entry.View).OfType<NativeStreamingMarkdown>().Count() : 0;
        async Task<int> SettleAsync(bool visible)
        {
            for (var wait = 0; wait < 60 && Blocks() > 0 != visible; wait++) await Task.Delay(50, _lifetime.Token);
            await Task.Delay(200, _lifetime.Token);
            return Blocks();
        }
        var on = await SettleAsync(true);
        await _settings.UpdateAsync(current => current with { IsReasoningVisible = false });
        var off = await SettleAsync(false);
        // The model reasons on while the text is hidden.
        Child("running", first + " Danach rechne ich die Steigung nach.");
        var stillOff = await SettleAsync(false);
        await _settings.UpdateAsync(current => current with { IsReasoningVisible = true });
        var again = await SettleAsync(true);
        var failures = new List<string>();
        if (ActiveSubagent?.AgentId != agentId) failures.Add("Subagent: Tab ist nicht geöffnet");
        if (on == 0) failures.Add("Subagent an: kein Denkprozess sichtbar");
        if (off != 0 || stillOff != 0) failures.Add("Subagent aus: Denkprozess ist noch sichtbar");
        if (again == 0) failures.Add("Subagent wieder an: kein Denkprozess sichtbar");
        ShowParentConversation();
        return (new { subagent = true, on, off, stillOff, again }, failures);
    }

    private async Task<(object Report, List<string> Failures)> RunReasoningToggleAsync(JsonElement original, bool replay)
    {
        await _settings.UpdateAsync(current => current with { IsReasoningVisible = false });
        var session = Guid.NewGuid();
        var id = Guid.NewGuid().ToString();
        var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(session);
        snapshot["activeRunSessionId"] = JsonSerializer.SerializeToElement(session);
        snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
        snapshot["runMessageId"] = JsonSerializer.SerializeToElement(id);
        snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id, sessionId = session, role = "assistant",
            content = "", status = "streaming", createdAt = DateTimeOffset.UtcNow, updatedAt = DateTimeOffset.UtcNow } });
        ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
        RenderMessagesNow();
        var revision = 1L;
        var steps = 0;
        void Step(string stepId, string status, string detail) => ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new
        {
            sessionId = session, messageId = id, revision = ++revision,
            toolStep = new { id = stepId, tool = "assistant.reasoning", status, contentOffset = 0, detail },
            toolStepCount = steps, updatedAt = DateTimeOffset.UtcNow,
        }));
        // A long run so far: twelve finished thoughts of many paragraphs and the one the model is writing.
        var sentence = "Ich vergleiche die Annahme mit der Messreihe und prüfe, ob **der Fehler** unter der Schranke bleibt. ";
        string Thought(int index) => string.Join("\n\n", Enumerable.Range(0, 14).Select(paragraph =>
            $"Gedanke {index}.{paragraph}: " + string.Concat(Enumerable.Repeat(sentence, 4))));
        var hidden = 0;
        for (var index = 0; index < 12; index++)
        {
            steps++;
            var thought = Thought(index);
            hidden += thought.Length;
            Step("toggle-reasoning-" + index, "completed", thought);
        }
        steps++;
        var running = Thought(12);
        hidden += running.Length;
        Step("toggle-reasoning-12", "running", running);
        RenderMessagesNow();
        await Task.Delay(1_200, _lifetime.Token);

        IEnumerable<NativeStreamingMarkdown> Blocks() => _messageViews.TryGetValue(id, out var entry)
            ? Descendants(entry.View).OfType<NativeStreamingMarkdown>() : [];
        async Task<(long Highlighters, int Phrases, double Stall, long Faded, bool Revealing, int Blocks)> SwitchAsync(bool visible, bool asBefore)
        {
            NativeStreamingMarkdown.ResetFadeDiagnostics();
            var before = NativeTextFade.CreatedHighlighters;
            _replayReasoningOnSwitch = asBefore;
            await _settings.UpdateAsync(current => current with { IsReasoningVisible = visible });
            var phrases = 0;
            var stall = 0d;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var last = 0d;
            while (clock.Elapsed.TotalMilliseconds < 2_500)
            {
                await Task.Delay(16, _lifetime.Token);
                var at = clock.Elapsed.TotalMilliseconds;
                stall = Math.Max(stall, at - last);
                last = at;
                phrases = Math.Max(phrases, NativeTextFade.ActiveCount);
            }
            return (NativeTextFade.CreatedHighlighters - before, phrases, Math.Round(stall), NativeStreamingMarkdown.FadedCharacters,
                Blocks().Any(block => block.IsRevealing), Blocks().Count());
        }

        var on = await SwitchAsync(true, replay);
        var off = await SwitchAsync(false, replay);
        var again = await SwitchAsync(true, replay);
        // The model continues: this text was not there at the switch and reveals as always.
        NativeStreamingMarkdown.ResetFadeDiagnostics();
        var continued = running + "\n\nDanach rechne ich die Steigung nach und fasse das Ergebnis zusammen.";
        Step("toggle-reasoning-12", "running", continued);
        for (var wait = 0; wait < 160 && (NativeStreamingMarkdown.FadedCharacters < 60 || Blocks().Any(block => block.IsRevealing)); wait++)
            await Task.Delay(50, _lifetime.Token);
        var fadedAfterwards = NativeStreamingMarkdown.FadedCharacters;
        _replayReasoningOnSwitch = false;
        await Task.Delay((int)NativeTextFade.DurationMs + 200, _lifetime.Token);

        object Row((long Highlighters, int Phrases, double Stall, long Faded, bool Revealing, int Blocks) run) => new
        {
            highlighters = run.Highlighters, activeFades = run.Phrases, longestStallMs = run.Stall, fadedCharacters = run.Faded,
            stillRevealing = run.Revealing, textBlocks = run.Blocks,
        };
        var report = new { replay, hiddenCharacters = hidden, on = Row(on), off = Row(off), again = Row(again), fadedAfterwards,
            fadesLeft = NativeTextFade.ActiveCount };
        var failures = new List<string>();
        foreach (var (name, run) in new[] { ("an", on), ("wieder an", again) })
        {
            if (run.Blocks == 0) failures.Add($"{name}: kein Denkprozess sichtbar");
            if (run.Faded > 400) failures.Add($"{name}: {run.Faded} vorhandene Zeichen wurden neu eingeblendet");
            if (run.Revealing) failures.Add($"{name}: vorhandener Denkprozess wird noch nachgespielt");
            if (run.Stall > 1_000) failures.Add($"{name}: Fenster stand {run.Stall} ms");
        }
        if (off.Stall > 1_000) failures.Add($"aus: Fenster stand {off.Stall} ms");
        if (fadedAfterwards < 40) failures.Add("neuer Denkprozess nach dem Umschalten wurde nicht eingeblendet");
        return (report, failures);
    }
}
