using System.Text.Json;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Missum.App.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// Read-aloud mark in a paragraph with an inline formula (RichTextBlock) and in plain text
    /// (TextBlock): the text keeps its colors, only an accent underline marks the spoken text.
    /// </summary>
    private async Task VerifySpeechUnderlineSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Vorlese-Smoke erfordert das isolierte Testprofil.");
        const string mathSource = "Die Energie $E=mc^2$ bleibt erhalten, und der Impuls bleibt es ebenso.";
        const string plainSource = "Ein zweiter Absatz ohne Formel wird ebenfalls nur unterstrichen.";
        var owner = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        var state = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        state["activeSessionId"] = JsonSerializer.SerializeToElement(owner);
        state["chatMode"] = JsonSerializer.SerializeToElement("general");
        state["messages"] = JsonSerializer.SerializeToElement(new[] { new { id = messageId, sessionId = owner, role = "assistant",
            content = mathSource + "\n\n" + plainSource, status = "completed", createdAt = at, updatedAt = at } });
        try
        {
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(state)); RenderMessagesNow();
            await Task.Delay(200, _lifetime.Token); await WaitForNativeMathPreparationAsync(LayoutRoot); UpdateLayout();
            var view = _messageViews[messageId.ToString()].View;
            // Every paragraph is its own section: the read-aloud mark is set where the paragraph lives.
            var sections = Descendants(view).OfType<NativeStreamingMarkdown>().ToArray();
            NativeStreamingMarkdown Section(int at) => sections.Last(section => section.Tag is NativeSourceAnchor anchor && anchor.Start <= at);
            int Local(int at) => at - ((NativeSourceAnchor)Section(at).Tag).Start;
            var markdown = Section(0);
            var accent = NativeThemeBrushes.ReadableAccent.Color;
            foreach (var (start, length, kind) in new[] { (0, mathSource.Length, "Formelabsatz"),
                (mathSource.Length + 2, plainSource.Length, "Textabsatz") })
            {
                foreach (var section in sections) section.ClearSpeechHighlight();
                Section(start).SetSpeechHighlight(Local(start), length);
                await Task.Delay(120, _lifetime.Token); UpdateLayout(); await Task.Delay(60, _lifetime.Token);
                var underlined = Descendants(view).OfType<Microsoft.UI.Xaml.FrameworkElement>()
                    .Where(static element => element is TextBlock or RichTextBlock)
                    .Select(element => (Element: element, Visual: ElementCompositionPreview.GetElementChildVisual(element) as ContainerVisual))
                    .Where(static item => item.Visual is { Children.Count: > 0 }).ToArray();
                if (underlined.Length != 1)
                    throw new InvalidOperationException($"Vorlesen im {kind}: {underlined.Length} unterstrichene Textelemente statt einem.");
                var lines = underlined[0].Visual!.Children.OfType<SpriteVisual>().ToArray();
                if (lines.Length == 0 || lines.Any(line => ((CompositionColorBrush)line.Brush).Color != accent || line.Size.Y > 3 || line.Size.X < 40))
                    throw new InvalidOperationException($"Vorlesen im {kind}: Die Unterstreichung fehlt oder hat nicht die Akzentfarbe.");
                var highlighters = underlined[0].Element switch
                {
                    TextBlock text => NativeTextFade.CountOthers(text.TextHighlighters),
                    RichTextBlock rich => NativeTextFade.CountOthers(rich.TextHighlighters),
                    _ => 0,
                };
                if (highlighters > 0) throw new InvalidOperationException($"Vorlesen im {kind} färbt den Text noch ein.");
                if (kind == "Formelabsatz" && underlined[0].Element is not RichTextBlock)
                    throw new InvalidOperationException("Der Formelabsatz wurde nicht als RichTextBlock unterstrichen.");
                // The underline ends with the text, not at the paragraph end or the block edge.
                if (lines.Max(static line => line.Offset.X + line.Size.X) > underlined[0].Element.ActualWidth + 16)
                    throw new InvalidOperationException($"Vorlesen im {kind}: Die Unterstreichung reicht über den Text hinaus.");
            }
            foreach (var section in sections) section.ClearSpeechHighlight();
            markdown.SetSpeechHighlight(0, mathSource.Length);
            await Task.Delay(120, _lifetime.Token); UpdateLayout();
            await SaveMathPreviewAsync(ConversationScroll, "native-speech-underline-math.png");
            foreach (var section in sections) section.ClearSpeechHighlight();
            await Task.Delay(60, _lifetime.Token);
            if (Descendants(view).OfType<Microsoft.UI.Xaml.FrameworkElement>()
                .Any(static element => ElementCompositionPreview.GetElementChildVisual(element) is ContainerVisual { Children.Count: > 0 }
                    && element is TextBlock or RichTextBlock))
                throw new InvalidOperationException("Die Unterstreichung bleibt nach dem Vorlesen stehen.");
        }
        finally { ApplyEvent("state.snapshot", original); RenderMessagesNow(); }
    }

    /// <summary>What the reader sees: pixels in the color of the read-aloud mark on a capture of the window.</summary>
    private async Task<int> SpeechMarkPixelsOnScreenAsync(string? save = null)
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(App.Current.MainWindow);
        var screenshots = new Missum.App.Services.DesktopScreenshotService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Missum.App.Services.DesktopScreenshotService>.Instance);
        var target = screenshots.ListTargets().First(item => item.Id == "window-" + handle.ToString("X", System.Globalization.CultureInfo.InvariantCulture));
        var accentColor = NativeThemeBrushes.ReadableAccent.Color;
        var shot = await screenshots.CaptureAsync(target, CancellationToken.None);
        if (save is not null) await File.WriteAllBytesAsync(Path.Combine(App.Current.DataDirectory, save), shot.Content, _lifetime.Token);
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(shot.Content));
        stream.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var data = await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
            new Windows.Graphics.Imaging.BitmapTransform(), Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
            Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        var pixels = data.DetachPixelData();
        var count = 0;
        for (var index = 0; index + 3 < pixels.Length; index += 4)
            if (Math.Abs(pixels[index] - accentColor.B) < 12 && Math.Abs(pixels[index + 1] - accentColor.G) < 12
                && Math.Abs(pixels[index + 2] - accentColor.R) < 12) count++;
        return count;
    }

    /// <summary>
    /// A running answer is read aloud step by step (narration, tool, narration). The mark follows the spoken
    /// sentence from one text to the next and leaves a text that has been read, without any new rendering of the
    /// conversation in between (before, the last sentence of every read text stayed underlined until the reader scrolled).
    /// Writes native-speech-mark-validation.json.
    /// </summary>
    private async Task VerifySpeechMarkLeavesFinishedTextSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Vorlese-Smoke erfordert das isolierte Testprofil.");
        const string first = "Der bisherige Eintrag ist noch als Teilerledigung formuliert. Für die endgültige Fassung lese ich beides gezielt nach.";
        const string second = "Ich lese den neuen Abschnitt, damit der Eintrag die dort formulierten Aussagen wiedergibt.";
        var session = Guid.NewGuid();
        var id = Guid.NewGuid();
        var state = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        state["activeSessionId"] = JsonSerializer.SerializeToElement(session);
        state["activeRunSessionId"] = JsonSerializer.SerializeToElement(session);
        state["isRunning"] = JsonSerializer.SerializeToElement(true);
        state["runMessageId"] = JsonSerializer.SerializeToElement(id);
        state["messages"] = JsonSerializer.SerializeToElement(new[] { new { id, sessionId = session, role = "assistant",
            content = "", status = "streaming", createdAt = DateTimeOffset.UtcNow, updatedAt = DateTimeOffset.UtcNow } });
        var observed = new List<object>();
        var failures = new List<string>();
        try
        {
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(state)); RenderMessagesNow();
            var revision = 1L;
            var steps = 0;
            void Step(object step) => ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = id,
                revision = ++revision, toolStep = step, toolStepCount = ++steps, updatedAt = DateTimeOffset.UtcNow }));
            void Update(object step) => ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = id,
                revision = ++revision, toolStep = step, toolStepCount = steps, updatedAt = DateTimeOffset.UtcNow }));
            void Phase(string generation) => ApplyEvent("status.changed", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = id,
                runStatus = "running", generationState = generation, generationUpdatedAt = DateTimeOffset.UtcNow }));
            // The model writes the text while it is read: the same step grows token by token.
            async Task WriteAsync(string stepId, string text)
            {
                Phase("generationStarted");
                Step(new { id = stepId, tool = "assistant.narration", status = "running", contentOffset = 0, detail = text[..6] });
                for (var position = 6; position < text.Length; position = Math.Min(text.Length, position + 9))
                {
                    Update(new { id = stepId, tool = "assistant.narration", status = "running", contentOffset = 0, detail = text[..Math.Min(text.Length, position + 9)] });
                    Phase("contentDelta");
                    await Task.Delay(35, _lifetime.Token);
                }
            }
            var view = _messageViews[id.ToString()].View;
            string[] Marked() => Descendants(view).OfType<NativeStreamingMarkdown>()
                .Where(block => Descendants(block).Prepend(block).OfType<Microsoft.UI.Xaml.FrameworkElement>()
                    .Any(static element => element is TextBlock or RichTextBlock
                        && ElementCompositionPreview.GetElementChildVisual(element) is ContainerVisual { Children.Count: > 0 }))
                .Select(static block => block.Tag is NativeSourceAnchor anchor ? anchor.StepId ?? "" : "").ToArray();
            Task<int> AccentPixelsAsync(string? save = null) => SpeechMarkPixelsOnScreenAsync(save);
            var control = Guid.NewGuid();
            var sequence = 0L;
            async Task<string[]> SpeakAsync(string name, Guid playback, string stepId, string speechState, string? sentence, string source)
            {
                ApplyEvent("speech.progress", JsonSerializer.SerializeToElement(new
                {
                    ownerClientId = "desktop", sessionId = session, sourceMessageId = id, sourceStepId = stepId,
                    controlPlaybackId = control, playbackId = playback, state = speechState, eventSequence = ++sequence,
                    sourceUnits = sentence is null ? [] : new[] { new { sentenceStart = source.IndexOf(sentence, StringComparison.Ordinal),
                        sentenceLength = sentence.Length, sentenceSource = sentence } },
                }, JsonOptions));
                // No rendering of the conversation here: the mark must move and leave on its own.
                await Task.Delay(350, _lifetime.Token);
                var marked = Marked();
                observed.Add(new { name, marked, accentPixels = await AccentPixelsAsync() });
                return marked;
            }
            var one = Guid.NewGuid();
            var two = Guid.NewGuid();
            var firstSentence = first[..(first.IndexOf(". ", StringComparison.Ordinal) + 1)];
            var lastSentence = first[(first.IndexOf(". ", StringComparison.Ordinal) + 2)..];
            await WriteAsync("say-1", first);
            await Task.Delay(1_500, _lifetime.Token);
            var restPixels = await AccentPixelsAsync();
            observed.Add(new { name = "vor dem Vorlesen", marked = Marked(), accentPixels = restPixels });
            if (!(await SpeakAsync("erster Satz", one, "say-1", "playing", firstSentence, first)).SequenceEqual(["say-1"]))
                failures.Add("Der erste Satz wurde nicht markiert.");
            if (!(await SpeakAsync("letzter Satz", one, "say-1", "playing", lastSentence, first)).SequenceEqual(["say-1"]))
                failures.Add("Der letzte Satz des ersten Textes wurde nicht markiert.");
            // The model goes on while the last sentence is still spoken: the step completes, a tool runs, the next text streams.
            Update(new { id = "say-1", tool = "assistant.narration", status = "completed", contentOffset = 0, detail = first });
            Phase("toolCallGeneration");
            await Task.Delay(300, _lifetime.Token);
            Step(new { id = "read-1", tool = "coding.read", status = "running", contentOffset = 0, title = "Datei lesen" });
            await Task.Delay(300, _lifetime.Token);
            Update(new { id = "read-1", tool = "coding.read", status = "completed", contentOffset = 0, title = "Datei lesen" });
            observed.Add(new { name = "nach Werkzeug, letzter Satz läuft noch", marked = Marked() });
            await WriteAsync("say-2", second);
            if ((await SpeakAsync("erster Text fertig", one, "say-1", "completed", null, first)).Length != 0)
                failures.Add("Der erste Text bleibt nach dem Vorlesen unterstrichen.");
            var afterFirst = await AccentPixelsAsync("native-speech-mark-1-validation.png");
            await SpeakAsync("letzter Satz erneut", one, "say-1", "playing", lastSentence, first);
            if (!(await SpeakAsync("zweiter Text", two, "say-2", "playing", second, second)).SequenceEqual(["say-2"]))
                failures.Add("Beim Wechsel zum zweiten Text bleibt der erste unterstrichen oder der zweite fehlt.");
            Update(new { id = "say-2", tool = "assistant.narration", status = "completed", contentOffset = 0, detail = second });
            Step(new { id = "read-2", tool = "coding.read", status = "running", contentOffset = 0, title = "Datei lesen" });
            await Task.Delay(400, _lifetime.Token);
            if ((await SpeakAsync("zweiter Text fertig", two, "say-2", "completed", null, second)).Length != 0)
                failures.Add("Der zweite Text bleibt nach dem Vorlesen unterstrichen.");
            // On screen, too: once nothing is read, no line in the accent color is left (the second, streamed text and
            // the tool rows add none of their own beyond what was there after the first text).
            var afterSecond = await AccentPixelsAsync("native-speech-mark-2-validation.png");
            // The same picture after everything was drawn anew: a line that only a new rendering removes shows as a difference.
            foreach (var key in _messages.Keys.ToArray()) InvalidateMessagePresentation(key);
            RenderMessagesNow();
            await Task.Delay(1_200, _lifetime.Token); UpdateLayout(); await Task.Delay(300, _lifetime.Token);
            var redrawn = await AccentPixelsAsync("native-speech-mark-3-validation.png");
            observed.Add(new { name = "Bildschirm", restPixels, afterFirst, afterSecond, redrawn });
            if (afterSecond > redrawn + 60)
                failures.Add($"Die Unterstreichung bleibt auf dem Bildschirm stehen ({afterSecond} Akzentpixel, neu gezeichnet {redrawn}).");
        }
        finally { SetMessageSpeechHighlight(null); ApplyEvent("state.snapshot", original); RenderMessagesNow(); }
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-speech-mark-validation.json"),
            JsonSerializer.Serialize(new { passed = failures.Count == 0, failures, observed, modelRequests = 0, userDataModified = false }), _lifetime.Token);
        if (failures.Count > 0) throw new InvalidOperationException("Vorlese-Markierung: " + string.Join(" | ", failures));
    }
}
