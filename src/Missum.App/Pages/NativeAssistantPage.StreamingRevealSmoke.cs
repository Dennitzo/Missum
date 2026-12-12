using System.Diagnostics;
using System.Text.Json;
using Missum.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private const string StreamingRevealSmokeSource =
        "## Energie und Bewegung\n"
        + "Die Ruheenergie folgt aus $E = mc^2$, und der Bruch $\\frac{a}{b}$ bleibt **exakt gekürzt und vollständig lesbar** im Fließtext.\n\n"
        + "- Erster Punkt mit `Code` und einer Wurzel $\\sqrt{x^2+y^2}$\n"
        + "- Zweiter Punkt mit [der offiziellen Dokumentation](https://example.com/doku)\n\n"
        + "$$\\int_0^\\infty e^{-x}\\,dx = 1$$\n\n"
        + "| Größe | Wert |\n|---|---|\n| $\\alpha$ | 0,5 |\n| Länge | 3 m |\n\n"
        + "```python\nwert = 2\nprint(wert)\n```\n\n"
        + "Zum Schluss beschreibt die Summe $\\sum_{k=1}^{n} k = \\frac{n(n+1)}{2}$ das Ergebnis vollständig.";

    /// <summary>
    /// Live reveal through the real page pipeline: deltas arrive in uneven bursts, the display trails at one steady
    /// reading pace, never shows half a formula or Markdown construct, shows formulas already typeset and fades
    /// new text in with transient highlighters that are gone once the answer has settled.
    /// </summary>
    private async Task VerifyStreamingRevealSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Isoliertes Testprofil erforderlich.");
        // The smoke measures the fade itself, whatever "Animation effects" says on this machine.
        // MISSUM_SMOKE_SYSTEM_ANIMATION_SETTING=1 keeps the system's answer (e.g. to check a Remote Desktop session).
        NativeTextFade.ForceAnimations = Environment.GetEnvironmentVariable("MISSUM_SMOKE_SYSTEM_ANIMATION_SETTING") != "1";
        // A machine that is busy with something else (a local model answering) stalls the pace; the other checks still hold.
        var lenientPace = Environment.GetEnvironmentVariable("MISSUM_SMOKE_LENIENT_PACE") == "1";
        var fadeRepaint = await VerifyFadeRepaintSmokeAsync();
        var session = Guid.NewGuid();
        var id = Guid.NewGuid().ToString();
        var at = DateTimeOffset.UtcNow;
        object Envelope(string content, string status) => new { id, sessionId = session, role = "assistant", content, status, createdAt = at, updatedAt = DateTimeOffset.UtcNow };
        var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(session);
        snapshot["activeRunSessionId"] = JsonSerializer.SerializeToElement(session);
        snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
        snapshot["runMessageId"] = JsonSerializer.SerializeToElement(id);
        snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { Envelope("", "streaming") });
        const string source = StreamingRevealSmokeSource;
        var highlightersBefore = NativeTextFade.CreatedHighlighters;
        var elementsBefore = NativeTextFade.FadedElements;
        var leaks = new List<string>();
        var revealedLengths = new HashSet<int>();
        var seenFormulas = new HashSet<NativeFormulaView>();
        var formulasShownUntypeset = 0;
        var maximumLag = 0;
        var fadesSeen = false;
        var changes = new List<double>();
        var paces = new List<(double Time, double Rate)>();
        var lastDeltaAt = 0d;
        var framesBefore = NativeFrameClock.Frames;
        var midstreamPreview = false;
        var previousRevealed = 0;
        try
        {
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            RenderMessagesNow();
            var random = new Random(7);
            var clock = Stopwatch.StartNew();
            var received = 0;
            var nextDelta = 0d;
            NativeStreamingMarkdown? markdown = null;
            // The answer is a list of text sections: together they are what the reader sees.
            NativeStreamingMarkdown[] AnswerBlocks() => MessageBlockContents(id).OfType<NativeStreamingMarkdown>()
                .OrderBy(block => block.Tag is NativeSourceAnchor anchor ? anchor.Start : 0).ToArray();
            while (true)
            {
                var now = clock.Elapsed.TotalMilliseconds;
                if (now > 30_000) throw new TimeoutException("Die laufende Textanzeige wurde nicht fertig.");
                if (received < source.Length && now >= nextDelta)
                {
                    // About 110 characters per second in uneven bursts (60–240 ms apart), like a busy local model.
                    received = Math.Min(source.Length, received + random.Next(4, 32));
                    ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = id,
                        content = source[..received], updatedAt = DateTimeOffset.UtcNow }));
                    nextDelta = now + random.Next(60, 240);
                    lastDeltaAt = now;
                }
                await Task.Delay(16, _lifetime.Token);
                var answer = AnswerBlocks();
                markdown = answer.LastOrDefault();
                if (markdown is null) continue;
                var revealed = answer.Sum(block => block.RevealedLength);
                if (revealed < previousRevealed) leaks.Add($"Rückschritt der Anzeige: {previousRevealed} → {revealed}");
                if (revealed > previousRevealed) changes.Add(now);
                if (received < source.Length && markdown.RevealChannel is { } channel && channel.Backlog(NativeTextFade.Now) > 0) paces.Add((now, channel.Rate));
                previousRevealed = revealed;
                revealedLengths.Add(revealed);
                if (received < source.Length) maximumLag = Math.Max(maximumLag, received - revealed);
                fadesSeen |= NativeTextFade.ActiveCount > 0;
                foreach (var visible in answer.SelectMany(StreamingRevealVisibleTexts))
                {
                    if (visible.Contains('$') || visible.Contains("\\frac", StringComparison.Ordinal) || visible.Contains("**", StringComparison.Ordinal))
                        leaks.Add("Halbe Formel oder Markierung sichtbar: " + visible);
                    if (visible.TrimStart().StartsWith('|')) leaks.Add("Tabellenzeile als Fließtext sichtbar: " + visible);
                    if (visible.Trim() is "•" or "-" or "#" or "##") leaks.Add("Nackter Markdown-Marker sichtbar: " + visible);
                }
                foreach (var formula in answer.SelectMany(block => Descendants(block).OfType<NativeFormulaView>()
                    .Concat(block.Children.OfType<NativeMathParagraph>().SelectMany(paragraph => paragraph.FormulaViews))))
                    if (seenFormulas.Add(formula) && !formula.IsTypeset) formulasShownUntypeset++;
                if (!midstreamPreview && revealed > source.Length / 2 && NativeTextFade.ActiveCount > 0)
                {
                    midstreamPreview = true;
                    // Over the dark backdrop, so the half-faded words are visible as such: three moments of one fade.
                    for (var frame = 1; frame <= 3; frame++)
                    {
                        await SaveStreamingRevealFrameAsync(MessageBody(_messageViews[id].View), $"native-streaming-reveal-midstream-{frame}.png");
                        await Task.Delay(160, _lifetime.Token);
                    }
                }
                if (received == source.Length && !answer.Any(block => block.IsRevealing)) break;
            }
            var streamed = AnswerBlocks();
            ApplyEvent("conversation.messageCommitted", JsonSerializer.SerializeToElement(new { sessionId = session, message = Envelope(source, "completed") }));
            RenderMessagesNow();
            await WaitForNativeMathPreparationAsync(MessageBody(_messageViews[id].View));
            await Task.Delay((int)NativeTextFade.DurationMs + 200, _lifetime.Token);
            var bubble = MessageBody(_messageViews[id].View);
            var remainingFades = Descendants(bubble).Sum(element => element switch
            {
                TextBlock text => text.TextHighlighters.Count(NativeTextFade.IsFade),
                RichTextBlock rich => rich.TextHighlighters.Count(NativeTextFade.IsFade),
                _ => 0,
            });
            var finalFormulas = Descendants(bubble).OfType<NativeFormulaView>()
                .Concat(Descendants(bubble).OfType<NativeMathParagraph>().SelectMany(paragraph => paragraph.FormulaViews)).Distinct().ToArray();
            // The steady part: from one second after the first word until the last delta.
            var steady = changes.Where(time => time >= changes[0] + 1_000 && time <= lastDeltaAt).ToList();
            var longestGap = steady.Zip(steady.Skip(1), (first, second) => second - first).DefaultIfEmpty().Max();
            // The pace starts calmly and settles within about a second and a half; judged after that.
            var settled = paces.Where(pace => pace.Time >= changes[0] + 1_500 && pace.Time <= lastDeltaAt).Select(pace => pace.Rate).ToList();
            var paceMean = settled.Count == 0 ? 0 : settled.Average();
            var paceVariation = settled.Count == 0 ? 1 : Math.Sqrt(settled.Average(pace => (pace - paceMean) * (pace - paceMean))) / paceMean;
            var metrics = new
            {
                fadeRepaint,
                revealSteps = revealedLengths.Count,
                maximumLagCharacters = maximumLag,
                longestGapMs = Math.Round(longestGap),
                paceWeightPerSecond = Math.Round(paceMean, 1),
                paceVariation = Math.Round(paceVariation, 3),
                frames = NativeFrameClock.Frames - framesBefore,
                fadeMs = NativeTextFade.DurationMs,
                formulasSeen = seenFormulas.Count,
                formulasShownUntypeset,
                highlighters = NativeTextFade.CreatedHighlighters - highlightersBefore,
                fadedElements = NativeTextFade.FadedElements - elementsBefore,
                fadesSeen,
                remainingFades,
                activePhrases = NativeTextFade.ActiveCount,
                // Every section shows its whole source, and the sections together are the answer (blank lines between
                // them are not sections of their own).
                displayed = streamed.All(block => block.DisplayedSource == block.Source)
                    && string.Concat(streamed.Select(block => block.Source)).Where(character => !char.IsWhiteSpace(character))
                        .SequenceEqual(source.Where(character => !char.IsWhiteSpace(character))),
                tables = streamed.Sum(block => block.RenderedTables.Count),
                finalFormulas = finalFormulas.Length,
                finalFormulasTypeset = finalFormulas.All(formula => formula.IsTypeset),
                leaks,
            };
            if (leaks.Count > 0 || formulasShownUntypeset > 0 || revealedLengths.Count < 40 || maximumLag is < 10 or > 900
                || !lenientPace && (longestGap > 1_200 || paceVariation > 0.2) || metrics.frames < 50
                || metrics.highlighters == 0 || metrics.fadedElements == 0 || !fadesSeen || remainingFades > 0
                || NativeTextFade.ActiveCount > 0 || !metrics.displayed || metrics.tables != 1 || finalFormulas.Length < 6
                || !metrics.finalFormulasTypeset)
                throw new InvalidOperationException("Die sanfte Streaming-Anzeige verhält sich nicht wie erwartet: "
                    + JsonSerializer.Serialize(metrics));
            await SaveMathPreviewAsync(bubble, "native-streaming-reveal-preview.png");

            // A conversation opened while it streams shows the text written so far at once.
            var openedId = Guid.NewGuid().ToString();
            const string written = "Dieser Text wurde geschrieben, bevor die Unterhaltung geöffnet wurde. Er erscheint sofort.";
            snapshot["runMessageId"] = JsonSerializer.SerializeToElement(openedId);
            snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id = openedId, sessionId = session, role = "assistant",
                content = written, status = "streaming", createdAt = at, updatedAt = DateTimeOffset.UtcNow } });
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            RenderMessagesNow();
            var opened = MessageBlockContents(openedId).OfType<NativeStreamingMarkdown>().Single();
            if (opened.DisplayedSource != written || opened.IsRevealing)
                throw new InvalidOperationException("Beim Öffnen einer laufenden Antwort wurde bereits geschriebener Text erneut animiert.");

            // Real runs: an answer the server held back arrives in one burst together with the completion.
            var burstId = Guid.NewGuid().ToString();
            snapshot["runMessageId"] = JsonSerializer.SerializeToElement(burstId);
            snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id = burstId, sessionId = session, role = "assistant",
                content = "", status = "streaming", createdAt = at, updatedAt = DateTimeOffset.UtcNow } });
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            RenderMessagesNow();
            var burst = string.Concat(Enumerable.Repeat("Der Server hielt diese Antwort zurück und schickt sie am Ende auf einmal. ", 8));
            ApplyEvent("conversation.messageCommitted", JsonSerializer.SerializeToElement(new { sessionId = session, message = new { id = burstId,
                sessionId = session, role = "assistant", content = burst, status = "completed", createdAt = at, updatedAt = DateTimeOffset.UtcNow } }));
            RenderMessagesNow();
            var burstBlock = MessageBlockContents(burstId).OfType<NativeStreamingMarkdown>().Single();
            var burstRevealing = burstBlock.IsRevealing;
            var burstFadesBefore = NativeTextFade.CreatedHighlighters;
            for (var wait = 0; wait < 100 && burstBlock.IsRevealing; wait++) await Task.Delay(50, _lifetime.Token);
            if (!burstRevealing || burstBlock.IsRevealing || burstBlock.DisplayedSource != burst || NativeTextFade.CreatedHighlighters == burstFadesBefore)
                throw new InvalidOperationException("Eine Antwort, die zusammen mit dem Abschluss eintraf, erschien ohne Einblendung: "
                    + JsonSerializer.Serialize(new { burstRevealing, stillRevealing = burstBlock.IsRevealing }));

            // Real runs: a watched answer grows past 8,192 characters and switches to the virtual view mid-reveal.
            var longId = Guid.NewGuid().ToString();
            var paragraph = "Ein langer Absatz einer Science-Antwort, der zwischen den Werkzeugschritten weiterwächst und gelesen wird. ";
            var longText = string.Join("\n\n", Enumerable.Range(0, 90).Select(index => paragraph + index));
            snapshot["runMessageId"] = JsonSerializer.SerializeToElement(longId);
            snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id = longId, sessionId = session, role = "assistant",
                content = "", status = "streaming", createdAt = at, updatedAt = DateTimeOffset.UtcNow } });
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            RenderMessagesNow();
            ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = longId,
                content = longText[..2_000], updatedAt = DateTimeOffset.UtcNow }));
            RenderMessagesNow();
            await Task.Delay(300, _lifetime.Token);
            ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = longId,
                content = longText, updatedAt = DateTimeOffset.UtcNow }));
            RenderMessagesNow();
            var virtualRevealing = false;
            for (var wait = 0; wait < 60 && !virtualRevealing; wait++)
            {
                await Task.Delay(50, _lifetime.Token);
                RenderMessagesNow();
                virtualRevealing = _virtualMessages.ContainsKey(longId)
                    && Descendants(_messageViews[longId].View).OfType<NativeStreamingMarkdown>().Any(block => block.IsRevealing);
            }
            if (!_virtualMessages.ContainsKey(longId) || !virtualRevealing)
                throw new InvalidOperationException("Beim Wechsel einer laufenden Antwort in die virtuelle Ansicht erschien der Text auf einmal.");

            // Real runs: a stopped answer is continued ("Lauf fortsetzen"). The same message turns live again and grows;
            // the new text reveals and fades like in a first run, in the direct view and in the virtual one.
            var continued = new List<object>();
            var scrolledBack = new List<object>();
            foreach (var longAnswer in new[] { false, true })
            {
                var continuedId = Guid.NewGuid().ToString();
                var stoppedText = string.Join("\n\n", Enumerable.Range(0, longAnswer ? 90 : 4).Select(index => paragraph + index));
                object Stopped(string content, string status) => new { id = continuedId, sessionId = session, role = "assistant", content, status,
                    createdAt = at, updatedAt = DateTimeOffset.UtcNow };
                snapshot["isRunning"] = JsonSerializer.SerializeToElement(false);
                snapshot.Remove("runMessageId");
                snapshot.Remove("activeRunSessionId");
                snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { Stopped(stoppedText, "cancelled") });
                ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
                RenderMessagesNow();
                await Task.Delay(1_200, _lifetime.Token);
                NativeStreamingMarkdown.ResetFadeDiagnostics();
                snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
                snapshot["runMessageId"] = JsonSerializer.SerializeToElement(continuedId);
                snapshot["activeRunSessionId"] = JsonSerializer.SerializeToElement(session);
                snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { Stopped(stoppedText, "streaming") });
                ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
                RenderMessagesNow();
                var addition = " Der fortgesetzte Lauf schreibt weiter. " + string.Concat(Enumerable.Repeat("Neuer Text des fortgesetzten Laufs erscheint weich. ", 12))
                    + "\n\n" + string.Concat(Enumerable.Repeat("Ein weiterer Absatz folgt nach der Fortsetzung. ", 8));
                var sent = 0;
                var bursts = new Random(11);
                while (sent < addition.Length)
                {
                    sent = Math.Min(addition.Length, sent + bursts.Next(6, 40));
                    ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = continuedId,
                        content = stoppedText + addition[..sent], updatedAt = DateTimeOffset.UtcNow }));
                    await Task.Delay(bursts.Next(60, 200), _lifetime.Token);
                }
                bool Revealing() => _messageViews.TryGetValue(continuedId, out var entry)
                    && Descendants(entry.View).OfType<NativeStreamingMarkdown>().Any(block => block.IsRevealing);
                for (var wait = 0; wait < 200 && Revealing(); wait++) await Task.Delay(50, _lifetime.Token);
                var result = new { longAnswer, virtualView = _virtualMessages.ContainsKey(continuedId), added = addition.Length,
                    faded = NativeStreamingMarkdown.FadedCharacters, unfaded = NativeStreamingMarkdown.UnfadedCharacters,
                    reasons = NativeStreamingMarkdown.UnfadedReasons.ToArray() };
                continued.Add(result);
                if (result.unfaded > 0 || result.faded < addition.Length * 0.9 || !result.virtualView)
                    throw new InvalidOperationException("Der Text eines fortgesetzten Laufs erschien ohne Einblendung: " + JsonSerializer.Serialize(continued));
                if (!longAnswer) continue;
                // The reader scrolls back in the running long answer: sections written long ago are realized again. They are
                // shown as they are. Replaying their reveal would let their height grow frame by frame and the view jump.
                _scrollNewSessionToLatest = false;
                var replayed = 0;
                var offsets = new HashSet<int>();
                var grown = stoppedText + addition;
                foreach (var target in new[] { 0.0, ConversationScroll.ScrollableHeight * 0.4 })
                {
                    ConversationScroll.ChangeView(null, target, null, true);
                    for (var frame = 0; frame < 45; frame++)
                    {
                        await Task.Delay(33, _lifetime.Token);
                        if (frame % 6 == 0)
                        {
                            grown += " Weiterer Text.";
                            ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = continuedId,
                                content = grown, updatedAt = DateTimeOffset.UtcNow }));
                        }
                        replayed = Math.Max(replayed, Descendants(_messageViews[continuedId].View).OfType<NativeStreamingMarkdown>()
                            .Count(block => block.IsRevealing && block.Source.Length - block.RevealedLength > 40 && !grown.EndsWith(block.Source, StringComparison.Ordinal)));
                        if (frame >= 12) offsets.Add((int)Math.Round(ConversationScroll.VerticalOffset));
                    }
                    scrolledBack.Add(new { target = (int)target, replayed, positions = offsets.Count });
                    if (replayed > 0 || offsets.Count > 1)
                        throw new InvalidOperationException("Beim Zurückscrollen im laufenden Text wird alter Text erneut eingeblendet oder die Ansicht springt: "
                            + JsonSerializer.Serialize(scrolledBack));
                    offsets.Clear();
                }
            }

            // A long own prompt (virtual view, right-aligned bubble whose width follows its realized sections) above an
            // answer that is still thinking: following the end must hold one position, not jump between two.
            var prompt = new System.Text.StringBuilder();
            // Long paragraphs at the start, only short lines at the end: the bubble is wide while the start is realized
            // and narrow at the end.
            for (var index = 0; index < 50; index++)
                prompt.Append($"Absatz {index}: " + string.Concat(Enumerable.Repeat("Ein längerer Satz über die Bewegung der Teilchen. ", 4 + index % 5)) + "\n\n");
            for (var index = 0; index < 160; index++) prompt.Append(index % 9 == 0 ? $"## Teil {index}\n\n" : $"- Punkt {index}\n\n");
            prompt.Append("Kurz.");
            var promptId = Guid.NewGuid().ToString();
            var thinkingId = Guid.NewGuid().ToString();
            snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
            snapshot["runMessageId"] = JsonSerializer.SerializeToElement(thinkingId);
            snapshot["activeRunSessionId"] = JsonSerializer.SerializeToElement(session);
            snapshot["messages"] = JsonSerializer.SerializeToElement(new object[]
            {
                new { id = promptId, sessionId = session, role = "user", content = prompt.ToString(), status = "completed", createdAt = at, updatedAt = at },
                new { id = thinkingId, sessionId = session, role = "assistant", content = "", status = "streaming", createdAt = at.AddSeconds(1), updatedAt = DateTimeOffset.UtcNow },
            });
            _scrollNewSessionToLatest = true;
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            RenderMessagesNow();
            await Task.Delay(1_500, _lifetime.Token);
            var tailPositions = new HashSet<int>();
            var tailWidths = new HashSet<int>();
            for (var frame = 0; frame < 120; frame++)
            {
                await Task.Delay(25, _lifetime.Token);
                // The running answer's header ticks every second.
                if (frame % 40 == 0) RenderMessagesNow();
                tailPositions.Add((int)Math.Round(ConversationScroll.VerticalOffset));
                if (_virtualMessages.TryGetValue(promptId, out var promptView)) tailWidths.Add((int)Math.Round(promptView.Panel.ActualWidth));
            }
            // Reading the prompt from its start back to the end realizes wide and narrow sections in turn.
            var resetsBefore = _virtualMessages.TryGetValue(promptId, out var read) ? read.Panel.HeightResets : -1;
            _scrollNewSessionToLatest = false;
            for (var step = 0; step <= 10; step++)
            {
                ConversationScroll.ChangeView(null, ConversationScroll.ScrollableHeight * step / 10, null, true);
                await Task.Delay(120, _lifetime.Token);
                if (_virtualMessages.TryGetValue(promptId, out var promptView)) tailWidths.Add((int)Math.Round(promptView.Panel.ActualWidth));
            }
            var heightResets = (read?.Panel.HeightResets ?? 0) - resetsBefore;
            // Prompt and answer share one width: the prompt's text starts at the answer's text column, both end at the same edge.
            ConversationScroll.ChangeView(null, ConversationScroll.ScrollableHeight, null, true);
            await Task.Delay(400, _lifetime.Token);
            var promptBubble = _messageViews[promptId].View;
            var answerBubble = _messageViews[thinkingId].View;
            double Left(FrameworkElement element) => element.TransformToVisual(ConversationContent).TransformPoint(new Windows.Foundation.Point()).X;
            var promptText = Left(MessageBody(promptBubble)) ;
            var answerText = Left(MessageBody(answerBubble));
            var promptRight = Left(promptBubble) + promptBubble.ActualWidth;
            var answerRight = Left(answerBubble) + answerBubble.ActualWidth;
            var sameWidth = Math.Abs(promptText - answerText) < 1.5 && Math.Abs(promptRight - answerRight) < 1.5;
            await SaveStreamingRevealFrameAsync(MessagesPanel, "native-streaming-reveal-prompt-width.png");
            var followTail = new { virtualPrompt = _virtualMessages.ContainsKey(promptId), positions = tailPositions.Count, widths = tailWidths.Count,
                heightResets, sameWidth, promptText, answerText, promptRight, answerRight, offsets = string.Join(",", tailPositions.Take(8)), panelWidths = string.Join(",", tailWidths.Take(8)) };
            if (!followTail.virtualPrompt || followTail.positions > 1 || heightResets > 0 || !sameWidth)
                throw new InvalidOperationException("Am Ende eines laufenden Chats unter einer langen eigenen Nachricht springt die Ansicht: "
                    + JsonSerializer.Serialize(followTail));

            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-streaming-reveal-validation.json"),
                JsonSerializer.Serialize(new { passed = true, metrics, openedMidAnswerShowsWrittenText = true, continued, scrolledBack, followTail,
                    burstWithCompletionReveals = true, virtualSwitchContinuesReveal = true,
                    modelRequests = 0, userDataModified = false }), _lifetime.Token);
        }
        finally { ApplyEvent("state.snapshot", original); RenderMessagesNow(); }
    }

    /// <summary>
    /// Measures on real pixels that a fade highlighter hides text at its first step and that swapping its
    /// brush in place repaints it (the fade clock relies on that; it never re-lays out text).
    /// </summary>
    private async Task<object> VerifyFadeRepaintSmokeAsync()
    {
        var probe = new TextBlock { Text = "Einblendprobe: Wörter erscheinen sanft", FontSize = 28, Foreground = NativeThemeBrushes.Text, Margin = new Thickness(8) };
        var host = new Border { Child = probe, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumnSpan(host, 8);
        LayoutRoot.Children.Add(host);
        try
        {
            var ramp = NativeTextFade.RampFor(NativeThemeBrushes.Text.Color);
            var plain = await StreamingRevealInkAsync(host);
            var highlighter = new TextHighlighter { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Foreground = ramp[0] };
            highlighter.Ranges.Add(new TextRange { StartIndex = 0, Length = probe.Text.Length });
            probe.TextHighlighters.Add(highlighter);
            var hidden = await StreamingRevealInkAsync(host);
            highlighter.Foreground = ramp[NativeTextFade.Steps / 2];
            var half = await StreamingRevealInkAsync(host);
            highlighter.Foreground = ramp[NativeTextFade.Steps];
            var full = await StreamingRevealInkAsync(host);
            probe.TextHighlighters.Clear();
            var result = new { plain, hidden, half, full };
            if (!(plain > 0 && hidden < plain * 0.15 && half > hidden && half < full && full > plain * 0.7))
                throw new InvalidOperationException("Der Einblend-Highlighter zeichnet den Text nicht neu: " + JsonSerializer.Serialize(result));
            return result;
        }
        finally { LayoutRoot.Children.Remove(host); }
    }

    /// <summary>The summed glyph coverage (alpha) of an element rendered on a transparent background.</summary>
    private async Task<double> StreamingRevealInkAsync(FrameworkElement element)
    {
        LayoutRoot.UpdateLayout();
        await WaitForNativePreviewFrameAsync();
        await WaitForNativePreviewFrameAsync();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        var pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
        double ink = 0;
        for (var index = 3; index < pixels.Length; index += 4) ink += pixels[index];
        return ink / 255;
    }

    /// <summary>Saves a frame over the dark chat backdrop (the glass backdrop itself is not part of a render).</summary>
    private static async Task SaveStreamingRevealFrameAsync(FrameworkElement element, string filename)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) return;
        var pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
        for (var index = 0; index + 3 < pixels.Length; index += 4)
        {
            var uncovered = 255 - pixels[index + 3];
            for (var channel = 0; channel < 3; channel++) pixels[index + channel] = (byte)Math.Min(255, pixels[index + channel] + 32 * uncovered / 255);
            pixels[index + 3] = 255;
        }
        using var file = File.Create(Path.Combine(App.Current.DataDirectory, filename));
        using var stream = file.AsRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    /// <summary>Every text a reader currently sees in a streamed answer, per text element.</summary>
    private static IEnumerable<string> StreamingRevealVisibleTexts(NativeStreamingMarkdown markdown)
    {
        static string InlineText(Inline inline) => inline switch
        {
            Run run => run.Text,
            LineBreak => "\n",
            Span span => string.Concat(span.Inlines.Select(InlineText)),
            _ => "",
        };
        foreach (var child in markdown.Children)
        {
            switch (child)
            {
                case TextBlock text when text.FontFamily.Source != "Cascadia Mono":
                    yield return string.Concat(text.Inlines.Select(InlineText));
                    break;
                case NativeMathParagraph paragraph:
                    yield return string.Concat(paragraph.TrailingInlines.Select(InlineText));
                    break;
            }
        }
    }
}
