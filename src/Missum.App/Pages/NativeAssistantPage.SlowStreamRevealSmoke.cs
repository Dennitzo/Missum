using System.Text.Json;
using Missum.App.Controls;
using Microsoft.UI.Xaml;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// MISSUM_SMOKE_UI_RESPONSIVENESS=slow-reveal: a slow model (one token every half to two and a half seconds,
    /// like DeepSeek-V4.1 offloaded to system RAM) writes a Claude Science shaped answer: visible reasoning,
    /// narration that arrives as a whole, tool steps and the answer itself, in the direct and in the virtual view.
    /// Every character and every tool row that appears while the answer runs must fade in, and a fade must be
    /// painted on screen without any text following it.
    /// Writes native-slow-reveal-validation.json.
    /// </summary>
    private async Task VerifySlowStreamingRevealSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Isoliertes Testprofil erforderlich.");
        var reasoningBefore = _settings.Current.IsReasoningVisible;
        var results = new List<object>();
        var failures = new List<string>();
        var onScreen = await VerifyFadeOnScreenAsync(failures);
        try
        {
            foreach (var (name, visibleReasoning, earlier) in new[] { ("direct", true, 0), ("directHiddenReasoning", false, 0), ("virtual", true, 9_500) })
            {
                await _settings.UpdateAsync(current => current with { IsReasoningVisible = visibleReasoning });
                var result = await RunSlowStreamAsync(original, name, earlier);
                results.Add(result.Report);
                failures.AddRange(result.Failures.Select(failure => name + ": " + failure));
            }
        }
        finally
        {
            await _settings.UpdateAsync(current => current with { IsReasoningVisible = reasoningBefore });
            ApplyEvent("state.snapshot", original);
            RenderMessagesNow();
        }
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-slow-reveal-validation.json"),
            JsonSerializer.Serialize(new { passed = failures.Count == 0, failures, onScreen, results, modelRequests = 0, userDataModified = false }), _lifetime.Token);
        if (failures.Count > 0) throw new InvalidOperationException("Langsamer Stream ohne Einblendung: " + string.Join(" | ", failures));
    }

    /// <summary>
    /// One fade on an otherwise still window, measured on screen captures (a RenderTargetBitmap renders afresh and
    /// cannot show whether the compositor repaints a fade step): the word must pass through intermediate strengths.
    /// Before, a slow stream showed a new word only when its fade had ended.
    /// </summary>
    private async Task<object> VerifyFadeOnScreenAsync(List<string> failures)
    {
        var green = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 255, 0));
        var probe = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "Dieses Wort blendet weich und sichtbar ein", FontSize = 30,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White), IsTextSelectionEnabled = true, Margin = new Thickness(12) };
        var host = new Microsoft.UI.Xaml.Controls.Border { Child = probe, Background = green, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        Microsoft.UI.Xaml.Controls.Grid.SetColumnSpan(host, 8);
        Microsoft.UI.Xaml.Controls.Grid.SetRowSpan(host, 8);
        Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(host, 1000);
        LayoutRoot.Children.Add(host);
        try
        {
            await Task.Delay(1_200, _lifetime.Token);
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(App.Current.MainWindow);
            var screenshots = new Missum.App.Services.DesktopScreenshotService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Missum.App.Services.DesktopScreenshotService>.Instance);
            var target = screenshots.ListTargets().First(item => item.Id == "window-" + handle.ToString("X", System.Globalization.CultureInfo.InvariantCulture));
            async Task<long> InkAsync()
            {
                var shot = await screenshots.CaptureAsync(target, CancellationToken.None);
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(shot.Content));
                stream.Seek(0);
                var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                var data = await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
                    new Windows.Graphics.Imaging.BitmapTransform(), Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                    Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
                var pixels = data.DetachPixelData();
                var width = (int)decoder.PixelWidth;
                // White glyphs on the pure green host: red and blue rise only where text is painted.
                long ink = 0;
                var inside = false;
                for (var index = 0; index + 3 < pixels.Length; index += 4)
                {
                    if (index / 4 % width == 0) inside = false;
                    var (blue, greenValue, red) = (pixels[index], pixels[index + 1], pixels[index + 2]);
                    if (greenValue > 240 && red < 20 && blue < 20) { inside = true; continue; }
                    if (inside && greenValue > 200) ink += Math.Min(red, blue);
                }
                return ink / 255;
            }
            var full = await InkAsync();
            var phrase = NativeTextFade.Begin();
            NativeTextFade.AddText(phrase, probe.TextHighlighters, 0, probe.Text.Length, Microsoft.UI.Colors.White);
            var samples = new List<long>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed.TotalMilliseconds < NativeTextFade.DurationMs + 500) samples.Add(await InkAsync());
            var between = samples.Where(ink => ink > full * 0.08 && ink < full * 0.92).Distinct().Count();
            if (full < 500) failures.Add("Bildschirmprobe fand den Probetext nicht");
            else if (between < 2) failures.Add($"Einblendung wird auf dem Bildschirm nicht gezeichnet: {string.Join(",", samples)} von {full}");
            else if (samples[^1] < full * 0.95) failures.Add("Probetext blieb nach der Einblendung blass");
            return new { full, samples, intermediateStrengths = between };
        }
        finally { LayoutRoot.Children.Remove(host); }
    }

    private async Task<(object Report, List<string> Failures)> RunSlowStreamAsync(JsonElement original, string name, int earlierCharacters)
    {
        var session = Guid.NewGuid();
        var id = Guid.NewGuid().ToString();
        var at = DateTimeOffset.UtcNow;
        var paragraph = "Ein früherer Absatz dieser Antwort, der vor dem Zuschauen geschrieben wurde und gleich da ist. ";
        var earlier = earlierCharacters == 0 ? "" : string.Join("\n\n", Enumerable.Range(0, earlierCharacters / paragraph.Length + 1).Select(index => paragraph + index)) + "\n\n";
        var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(session);
        snapshot["activeRunSessionId"] = JsonSerializer.SerializeToElement(session);
        snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
        snapshot["runMessageId"] = JsonSerializer.SerializeToElement(id);
        snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new { id, sessionId = session, role = "assistant",
            content = earlier, status = "streaming", createdAt = at, updatedAt = DateTimeOffset.UtcNow } });
        ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
        RenderMessagesNow();
        await Task.Delay(700, _lifetime.Token);
        RenderMessagesNow();
        await Task.Delay(300, _lifetime.Token);
        NativeStreamingMarkdown.ResetFadeDiagnostics();
        var elementsBefore = NativeTextFade.FadedElements;
        var highlightersBefore = NativeTextFade.CreatedHighlighters;
        var random = new Random(11);
        var content = earlier;
        var revision = 1L;
        var steps = 0;
        void Delta(object payload) => ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(payload));
        void Phase(string state) => ApplyEvent("status.changed", JsonSerializer.SerializeToElement(new { sessionId = session, messageId = id,
            runStatus = "running", generationState = state, generationUpdatedAt = DateTimeOffset.UtcNow }));
        var visibleReasoning = _settings.Current.IsReasoningVisible;
        var expected = 0;
        async Task SlowAsync(string text, Action<string, string> publish, string state, bool visible = true)
        {
            // Tokens of three to seven characters, 500 to 2,500 ms apart.
            for (var position = 0; position < text.Length;)
            {
                var next = Math.Min(text.Length, position + random.Next(3, 8));
                publish(text[..next], text[position..next]);
                position = next;
                Phase(state);
                await Task.Delay(random.Next(500, 2_500), _lifetime.Token);
            }
            if (visible) expected += text.Length;
        }
        Task ReasonAsync(string stepId, string text) => SlowAsync(text, (detail, _) => Delta(new { sessionId = session, messageId = id, revision = ++revision,
            toolStep = new { id = stepId, tool = "assistant.reasoning", status = "running", contentOffset = content.Length, detail },
            toolStepCount = steps, updatedAt = DateTimeOffset.UtcNow }), "reasoningDelta", visibleReasoning);
        void Step(object step)
        {
            Delta(new { sessionId = session, messageId = id, revision = ++revision, toolStep = step, toolStepCount = steps, updatedAt = DateTimeOffset.UtcNow });
        }

        Phase("generationStarted");
        await Task.Delay(900, _lifetime.Token);
        steps++;
        await ReasonAsync("slow-reasoning-1", "Ich prüfe zuerst die Messreihe und wähle dann **das Verfahren** aus.");
        Step(new { id = "slow-reasoning-1", tool = "assistant.reasoning", status = "completed", contentOffset = content.Length,
            detail = "Ich prüfe zuerst die Messreihe und wähle dann **das Verfahren** aus." });
        // The narration of a turn arrives as a whole after a long pause.
        var narration = string.Concat(Enumerable.Repeat("Die Messreihe ist vollständig, ich werte sie jetzt mit dem Skript aus. ", 11));
        steps++;
        Step(new { id = "slow-narration-1", tool = "assistant.narration", status = "completed", contentOffset = content.Length, detail = narration });
        expected += narration.Length;
        Phase("toolCallGeneration");
        await Task.Delay(2_200, _lifetime.Token);
        steps++;
        Step(new { id = "slow-tool-1", tool = "coding.command", status = "running", contentOffset = content.Length, title = "python auswertung.py" });
        await Task.Delay(1_800, _lifetime.Token);
        Step(new { id = "slow-tool-1", tool = "coding.command", status = "completed", contentOffset = content.Length, title = "python auswertung.py" });
        Phase("generationStarted");
        await Task.Delay(1_600, _lifetime.Token);
        steps++;
        await ReasonAsync("slow-reasoning-2", "Das Ergebnis passt. Ich fasse es zusammen.");
        Step(new { id = "slow-reasoning-2", tool = "assistant.reasoning", status = "completed", contentOffset = content.Length,
            detail = "Das Ergebnis passt. Ich fasse es zusammen." });
        await SlowAsync("## Ergebnis\nDie Steigung beträgt $m = 2{,}4$ und der Fehler bleibt **unter einem Prozent**.\n\nDamit ist die Annahme bestätigt.",
            (_, appended) =>
            {
                content += appended;
                Delta(new { sessionId = session, messageId = id, revision = ++revision, contentAppend = appended, updatedAt = DateTimeOffset.UtcNow });
            }, "contentDelta");
        // Everything received is shown before the answer completes.
        bool Revealing() => _messageViews.TryGetValue(id, out var entry)
            && Descendants(entry.View).OfType<NativeStreamingMarkdown>().Any(block => block.IsRevealing);
        for (var wait = 0; wait < 200 && Revealing(); wait++) await Task.Delay(50, _lifetime.Token);
        var stillRevealing = Revealing();
        await Task.Delay((int)NativeTextFade.DurationMs + 200, _lifetime.Token);
        var report = new
        {
            name, expected, virtualView = _virtualMessages.ContainsKey(id),
            faded = NativeStreamingMarkdown.FadedCharacters, unfaded = NativeStreamingMarkdown.UnfadedCharacters,
            reasons = NativeStreamingMarkdown.UnfadedReasons.ToArray(),
            fadedElements = NativeTextFade.FadedElements - elementsBefore,
            highlighters = NativeTextFade.CreatedHighlighters - highlightersBefore, stillRevealing,
        };
        var failures = new List<string>();
        if (report.unfaded > 0) failures.Add($"{report.unfaded} Zeichen ohne Einblendung ({string.Join("; ", report.reasons.Take(6))})");
        if (report.faded < expected * 0.95) failures.Add($"nur {report.faded} von {expected} Zeichen eingeblendet");
        if (report.fadedElements < 1) failures.Add("Werkzeugschritt erschien ohne Einblendung");
        if (stillRevealing) failures.Add("Anzeige wurde nicht fertig");
        // Short and long answers share one renderer (sections in a virtualizing panel).
        if (!report.virtualView) failures.Add("falsche Ansicht");
        return (report, failures);
    }
}
