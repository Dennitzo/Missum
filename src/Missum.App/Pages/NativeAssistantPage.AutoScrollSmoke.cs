using System.Text.Json;
using Microsoft.UI.Xaml;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// Two conversations run at once (a company and its project sessions). Changing from a long running one to a
    /// short running one shows the short one: the height the long one held during its run does not stay behind it.
    /// </summary>
    private async Task VerifyRunningSessionSwitchSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Sitzungswechsel-Prüfung benötigt ein isoliertes Profil.");
        var now = DateTimeOffset.UtcNow;
        JsonElement Running(Guid owner, params object[] messages)
        {
            var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
            snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(owner);
            snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
            snapshot["activeRunSessionId"] = JsonSerializer.SerializeToElement(owner);
            snapshot["chatMode"] = JsonSerializer.SerializeToElement("general");
            snapshot["messages"] = JsonSerializer.SerializeToElement(messages);
            return JsonSerializer.SerializeToElement(snapshot);
        }
        var oldFixture = _selectionInputSmokeActive;
        _selectionInputSmokeActive = true;
        try
        {
            foreach (var scrollEchoBeforeLayout in new[] { false, true })
            {
                var longOwner = Guid.NewGuid();
                ApplyEvent("state.snapshot", Running(longOwner, new { id = Guid.NewGuid().ToString(), sessionId = longOwner, role = "assistant",
                    status = "streaming", createdAt = now, updatedAt = now,
                    content = string.Join("\n\n", Enumerable.Range(0, 220).Select(index => $"Abschnitt {index}: Ein langer laufender Verlauf.")) }));
                RenderMessagesNow();
                await WaitForPagingSmokeAsync(() => ConversationScroll.ScrollableHeight > 2500
                    && ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset <= 2 && _tailFloor > 2500,
                    "Der lange laufende Verlauf steht nicht an seinem Ende.");
                var longHeight = ConversationContent.ActualHeight;
                var shortOwner = Guid.NewGuid();
                var prompt = Guid.NewGuid().ToString();
                ApplyEvent("state.snapshot", Running(shortOwner,
                    new { id = prompt, sessionId = shortOwner, role = "user", status = "completed", createdAt = now, updatedAt = now, content = "Weiter." },
                    new { id = Guid.NewGuid().ToString(), sessionId = shortOwner, role = "assistant", status = "streaming",
                        createdAt = now.AddSeconds(1), updatedAt = now.AddSeconds(1), content = "" }));
                // The former conversation's last scroll can arrive before the new one is laid out.
                if (scrollEchoBeforeLayout) ObserveReadingPositionScroll(false);
                RenderMessagesNow();
                await Task.Delay(500, _lifetime.Token);
                LayoutRoot.UpdateLayout();
                await WaitForNativePreviewFrameAsync();
                var card = _messageViews.TryGetValue(prompt, out var entry) ? entry.View : null;
                var y = card is { IsLoaded: true } ? card.TransformToVisual(ConversationScroll).TransformPoint(new()).Y : double.NaN;
                if (!(y >= 0 && y < ConversationScroll.ViewportHeight) || ConversationContent.ActualHeight > ConversationScroll.ViewportHeight + 400)
                    throw new InvalidOperationException($"Nach dem Wechsel zwischen zwei laufenden Sitzungen (Scroll-Echo vor Layout: {scrollEchoBeforeLayout}) "
                        + $"bleibt eine Lücke: Prompt bei y={y:F0}, Inhalt {ConversationContent.ActualHeight:F0} (vorher {longHeight:F0}), "
                        + $"Mindesthöhe {ConversationContent.MinHeight:F0}, Offset {ConversationScroll.VerticalOffset:F0}, Fenster {ConversationScroll.ViewportHeight:F0}.");
            }
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-running-switch-validation.json"),
                JsonSerializer.Serialize(new { passed = true, runningSessionSwitchLeavesNoGap = true, modelRequests = 0, userDataModified = false }), _lifetime.Token);
        }
        finally
        {
            _selectionInputSmokeActive = oldFixture;
            ApplyEvent("state.snapshot", original);
            RenderMessagesNow();
        }
    }

    private async Task VerifyConversationAutoScrollSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Scrollprüfung benötigt ein isoliertes Profil.");
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(owner);
        snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
        snapshot["activeRunSessionId"] = JsonSerializer.SerializeToElement(owner);
        snapshot["runMessageId"] = JsonSerializer.SerializeToElement(id);
        snapshot["chatMode"] = JsonSerializer.SerializeToElement("general");
        snapshot["messages"] = JsonSerializer.SerializeToElement(new[] { new {
            id, sessionId = owner, role = "assistant", status = "streaming", createdAt = now, updatedAt = now,
            content = string.Join("\n\n", Enumerable.Range(0, 55).Select(index => $"Abschnitt {index}: Diese Nachricht bleibt während der fortlaufenden Ausgabe stabil lesbar.")),
        } });
        var oldFixture = _selectionInputSmokeActive;
        _selectionInputSmokeActive = true;
        bool AtTail() => ConversationScroll.ScrollableHeight > 250 && ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset <= 2;
        void Append(string text)
        {
            ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new { sessionId = owner, messageId = id,
                contentAppend = text, updatedAt = DateTimeOffset.UtcNow }));
            RenderMessagesNow(deferLayout: true);
        }
        try
        {
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            RenderMessagesNow();
            await WaitForPagingSmokeAsync(AtTail, "Neue Sitzung folgt ihrem neuesten Inhalt nicht.");
            // A framework anchor can move the offset even with no user input.
            // The next completed layout must still follow the real tail.
            ConversationScroll.ChangeView(null, ConversationScroll.ScrollableHeight - 8, null, true);
            Append("\n\nEin weiterer Absatz nach einer Layoutkorrektur.");
            await WaitForPagingSmokeAsync(AtTail, "Eine fremde Layoutkorrektur hat AutoScroll ausgeschaltet.");
            if (!TryHandleFollowingWheel(20) || !TryHandleFollowingWheel(20) || !_scrollNewSessionToLatest || !CanFollowConversationTail)
                throw new InvalidOperationException("Kleine Radbewegungen deaktivieren AutoScroll vor drei Zeilen.");
            Append("\n\nAuch kleine Touchpadbewegungen unterbrechen die Ausgabe nicht.");
            await WaitForPagingSmokeAsync(AtTail, "Kleine Radbewegungen verlieren die letzte Ausgabe.");
            ReadingPositionTrace.Clear();
            ReadingPositionTracing = true;
            var beforeWheel = $"v={ConversationScroll.VerticalOffset:F0} s={_gestureShift:F0} sh={ConversationScroll.ScrollableHeight:F0} lim={LayoutScrollLimit:F0}";
            if (!TryHandleFollowingWheel(30) || _scrollNewSessionToLatest || CanFollowConversationTail)
                throw new InvalidOperationException("Drei Zeilen bewussten Hochscrollens pausieren AutoScroll nicht.");
            await Task.Delay(100, _lifetime.Token);
            // What the reader sees: the offset and a correction still held as a transform.
            var readingOffset = ConversationScroll.VerticalOffset + _gestureShift;
            var atCapture = $"v={ConversationScroll.VerticalOffset:F0} s={_gestureShift:F0} sh={ConversationScroll.ScrollableHeight:F0} lim={LayoutScrollLimit:F0}"
                + $" ext={ConversationScroll.ExtentHeight:F0} vh={ConversationScroll.ViewportHeight:F0} ah={ConversationScroll.ActualHeight:F0} pad={ConversationScroll.Padding.Top:F0}/{ConversationScroll.Padding.Bottom:F0}"
                + $" ch={ConversationContent.ActualHeight:F0} cd={ConversationContent.DesiredSize.Height:F0} cmin={ConversationContent.MinHeight:F0} cm={ConversationContent.Margin.Top:F0}/{ConversationContent.Margin.Bottom:F0}"
                + $" mp={MessagesPanel.ActualHeight:F0} floor={_tailFloor:F0}";
            Append("\n\nDer Nutzer liest jetzt einen früheren Bereich; diese neue Ausgabe darf ihn nicht verschieben.");
            await Task.Delay(160, _lifetime.Token);
            ReadingPositionTracing = false;
            if (Math.Abs(ConversationScroll.VerticalOffset + _gestureShift - readingOffset) > 2)
                throw new InvalidOperationException($"Streaming verschiebt die explizite Leseposition: {readingOffset:F0} -> "
                    + $"{ConversationScroll.VerticalOffset:F0}+{_gestureShift:F0} wheel[{beforeWheel}] capture[{atCapture}] [{string.Join(" | ", ReadingPositionTrace.TakeLast(30))}]");
            OnScrollToBottom(this, new RoutedEventArgs());
            await WaitForPagingSmokeAsync(AtTail, "Zum neuesten Beitrag reaktiviert AutoScroll nicht.");
            var footer = _messageActionViews[id].Panel;
            var footerParent = footer.Parent;
            var footerY = footer.TransformToVisual(ConversationScroll).TransformPoint(new()).Y;
            ApplyEvent("status.changed", JsonSerializer.SerializeToElement(new { sessionId = owner, messageId = id,
                generationState = "promptProcessing", totalPromptTokens = 100, processedPromptTokens = 80,
                generationUpdatedAt = now.AddSeconds(2) }));
            RenderMessagesNow(); RefreshThinkingIndicators();
            await WaitForPagingSmokeAsync(AtTail, "Kontextverarbeitung löst die Verankerung am Ende.");
            ApplyEvent("status.changed", JsonSerializer.SerializeToElement(new { sessionId = owner, messageId = id,
                generationState = "tokenProgress", generatedTokens = 10, generationUpdatedAt = now.AddSeconds(3) }));
            Append("\n\nDie Antwort wird nach der Kontextverarbeitung weitergeschrieben.");
            await WaitForPagingSmokeAsync(AtTail, "Das Ende der Kontextverarbeitung verschiebt die letzte Ausgabe.");
            if (!ReferenceEquals(footer, _messageActionViews[id].Panel) || !ReferenceEquals(footerParent, footer.Parent)
                || Math.Abs(footer.TransformToVisual(ConversationScroll).TransformPoint(new()).Y - footerY) > 3)
                throw new InvalidOperationException("Der feste Nachrichtenfooter springt nach dem Kontextstatus.");
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-scroll-validation.json"),
                JsonSerializer.Serialize(new { passed = true, minimumManualLines = 3, incidentalWheelIgnored = true,
                    frameworkOffsetDoesNotCancelFollow = true, manualReadingStable = true, returnToLatestRestoresFollow = true,
                    contextPhaseKeepsTailAndFooter = true, modelRequests = 0, userDataModified = false }), _lifetime.Token);
        }
        finally
        {
            _selectionInputSmokeActive = oldFixture;
            ApplyEvent("state.snapshot", original);
            RenderMessagesNow();
        }
    }
}
