using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// The conversation's lazy loading through the real SQLite -> host -> XAML path, sampled on every rendered frame:
    /// a session switch, jumps into a long message, fast scrollbar jumps, a width change, the same without animations,
    /// an older page above the reader, scrolling up through the whole history (step by step and animated) and a
    /// return visit. The text the reader looks at never moves by itself, nothing is shown empty, and the view never
    /// alternates between two positions.
    /// </summary>
    private async Task VerifyLazyLoadSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Isoliertes Testprofil erforderlich.");
        var directory = Path.GetFullPath(App.Current.DataDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var smokeBase = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Missum-Smoke"));
        var parent = Directory.GetParent(directory);
        var database = App.Current.GetService<IMissumDatabase>();
        if (parent is null || !Guid.TryParseExact(parent.Name, "N", out _)
            || !string.Equals(parent.Parent?.FullName, smokeBase, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(database.DatabasePath)), directory, StringComparison.OrdinalIgnoreCase)
            || Environment.GetEnvironmentVariable("ASSISTANT_DISABLE_RUNTIME_AUTOSTART") != "1")
            throw new InvalidOperationException("Der Nachlade-Smoke benötigt eine frische, isolierte Datenbank unter %TEMP%\\Missum-Smoke.");

        var report = new Dictionary<string, object>();
        var failures = new List<string>();
        var previousForce = NativeTextFade.ForceAnimations;
        var previousFixture = _selectionInputSmokeActive;
        NativeTextFade.ForceAnimations = true;
        _selectionInputSmokeActive = true;
        ReadingPositionTrace.Clear();
        ReadingPositionTracing = true;
        try
        {
            var chats = App.Current.GetService<IChatRepository>();
            var (quiet, history, longIds) = await Task.Run(async () =>
            {
                var first = await chats.CreateSessionAsync("Nachlade-Smoke: kurze Sitzung", ChatMode.General, _lifetime.Token);
                for (var index = 0; index < 3; index++)
                    await chats.AddMessageAsync(first.Id, index % 2 == 0 ? ChatRole.User : ChatRole.Assistant,
                        $"Kurze Nachricht {index}.", MessageStatus.Completed, cancellationToken: _lifetime.Token);
                var second = await chats.CreateSessionAsync("Nachlade-Smoke: langer Verlauf", ChatMode.General, _lifetime.Token);
                var longOnes = new List<string>();
                for (var index = 0; index < 60; index++)
                {
                    var role = index % 2 == 0 ? ChatRole.User : ChatRole.Assistant;
                    var content = index % 6 == 5 || index == 58 ? LazyLoadLongText(index)
                        : index % 4 == 3 ? LazyLoadMediumText(index)
                        : $"Nachricht {index:D2}: Kontrollfall mit kurzer Rückfrage und einer knappen Antwort.";
                    var message = await chats.AddMessageAsync(second.Id, role, content, MessageStatus.Completed, cancellationToken: _lifetime.Token);
                    if (content.Length > 8192) longOnes.Add(message.Id.ToString());
                }
                return (first.Id, second.Id, longOnes);
            }, _lifetime.Token);

            // 1. Session switch: the cards fade in, the view starts at the end and never leaves it.
            if (!await CommandAsync("session.open", new { sessionId = quiet })) throw new InvalidOperationException("Kurze Sitzung nicht geöffnet.");
            ShowChatView();
            RenderMessagesNow();
            await WaitForLazyLoadAsync(() => _messages.Count == 3, "Die kurze Sitzung wurde nicht geladen.");
            await Task.Delay(400, _lifetime.Token);
            report["sessionSwitch"] = await LazyLoadSessionSwitchAsync(history, 24, failures, "Sitzungswechsel");

            var target = longIds.LastOrDefault(id => _virtualMessages.ContainsKey(id) && DisplayMessages.ContainsKey(id))
                ?? throw new InvalidOperationException("Keine lange Nachricht im geladenen Verlauf.");
            _scrollNewSessionToLatest = false;
            OnToolDisclosureInteraction();

            // 2. Jumps into a long message (scrollbar drag, timeline): nothing visible moves after the jump.
            var jumps = new List<object>();
            foreach (var fraction in new[] { 0.2, 0.55, 0.85 }) jumps.Add(await LazyLoadJumpAsync(target, fraction, failures, ""));
            report["jumps"] = jumps;

            // 3. Fast scrollbar jumps across the message: every frame shows content, and it settles still.
            report["fastScroll"] = await LazyLoadFastScrollAsync(target, failures);

            // 4. The wrapping width changes while reading: the section at the top stays where it is.
            report["widthChange"] = await LazyLoadWidthChangeAsync(target, failures);

            // 5. Without animations: the same, and no card fades.
            NativeTextFade.ForceAnimations = false;
            NativeTextFade.DisableAnimations = true;
            try { report["withoutAnimations"] = await LazyLoadJumpAsync(target, 0.4, failures, " ohne Animationen"); }
            finally { NativeTextFade.DisableAnimations = false; NativeTextFade.ForceAnimations = true; }

            // 6. An older page arrives above the reader, who stays where they are: the read section does not move.
            report["olderPage"] = await LazyLoadOlderPageAsync(failures);

            // 7. Scrolling up through the whole history, step by step (scrollbar) and animated (wheel): the content moves
            // exactly as scrolled, while pages are inserted and long messages are measured above.
            report["scrollUp"] = await LazyLoadScrollUpAsync(failures);
            report["animatedScroll"] = await LazyLoadAnimatedScrollAsync(failures);

            // 8. A return visit: heights measured before are known, the end is reached at once and stays.
            var estimatedBefore = _virtualMessages.Values.Sum(state => state.Panel.EstimatedRows);
            if (!await CommandAsync("session.open", new { sessionId = quiet })) throw new InvalidOperationException("Kurze Sitzung nicht erneut geöffnet.");
            ShowChatView();
            RenderMessagesNow();
            await WaitForLazyLoadAsync(() => _messages.Count == 3, "Die kurze Sitzung wurde nicht erneut geladen.");
            await Task.Delay(300, _lifetime.Token);
            var revisit = await LazyLoadSessionSwitchAsync(history, 24, failures, "Erneuter Besuch");
            var estimatedAfter = _virtualMessages.Values.Sum(state => state.Panel.EstimatedRows);
            report["returnVisit"] = new { revisit, estimatedRowsBefore = estimatedBefore, estimatedRowsAfter = estimatedAfter,
                storedHeights = NativeBlockHeights.Count };
            if (NativeBlockHeights.Count == 0) failures.Add("Erneuter Besuch: keine gemessenen Höhen gespeichert.");

            // Over all scenarios: the view never alternated between two positions.
            var flips = LazyLoadPositionFlips();
            report["positionFlips"] = flips;
            if (flips.Count > 0) failures.Add("Der Verlauf wechselte zwischen zwei Positionen: " + string.Join("; ", flips.Take(4)));
            report["readingPositionCorrections"] = ReadingPositionCorrections;
        }
        finally
        {
            NativeTextFade.ForceAnimations = previousForce;
            ReadingPositionTracing = false;
            NativeTextFade.DisableAnimations = false;
            _selectionInputSmokeActive = previousFixture;
        }
        report["readingPositionTrace"] = ReadingPositionTrace.TakeLast(120).ToArray();
        report["moves"] = LazyLoadMoves.ToArray();
        report["passed"] = failures.Count == 0;
        report["failures"] = failures;
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-lazy-load-validation.json"),
            JsonSerializer.Serialize(report, LazyLoadReportOptions), _lifetime.Token);
        if (failures.Count > 0) throw new InvalidOperationException("Nachladen: " + string.Join(" | ", failures));
    }

    private static readonly JsonSerializerOptions LazyLoadReportOptions = new()
    { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>
    /// Resolves right after a frame was drawn (CompositionTarget.Rendered): the state sampled then is what that frame
    /// showed, after every layout pass and correction of it.
    /// </summary>
    private static Task LazyLoadFrameAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Rendered(object? sender, RenderedEventArgs args)
        {
            CompositionTarget.Rendered -= Rendered;
            done.TrySetResult();
        }
        CompositionTarget.Rendered += Rendered;
        // A frame is only drawn when something changed on this thread (a scroll animation runs in the compositor):
        // two ticks without one count as a frame that shows the unchanged state.
        var ticks = 0;
        NativeFrameClock.Subscribe(_ =>
        {
            if (done.Task.IsCompleted) return false;
            if (++ticks < 3) return true;
            CompositionTarget.Rendered -= Rendered;
            done.TrySetResult();
            return false;
        });
        return done.Task;
    }

    /// <summary>Every realized section and card part with its position in the viewport (including a held correction).</summary>
    private static readonly List<string> LazyLoadMoves = [];

    private static string LazyLoadDescribe(FrameworkElement view)
    {
        var content = view is ContentControl { Content: FrameworkElement inner } ? inner : view;
        var anchor = content.Tag as NativeSourceAnchor ?? view.Tag as NativeSourceAnchor;
        return $"{view.GetType().Name}/{content.GetType().Name}@{anchor?.Start.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}";
    }

    private List<(FrameworkElement View, double Y)> LazyLoadVisibleSections()
    {
        var result = new List<(FrameworkElement, double)>();
        foreach (var card in MessagesPanel.Children.OfType<Border>())
        {
            if (card.Visibility != Visibility.Visible || !card.IsLoaded) continue;
            var cardY = LazyLoadY(card);
            if (cardY > ConversationScroll.ViewportHeight || cardY + card.ActualHeight < 0) continue;
            foreach (var child in MessageBody(card).Children.OfType<FrameworkElement>())
                foreach (var view in child is NativeVirtualizingBlockPanel panel ? panel.RealizedViews : [child])
                {
                    if (!view.IsLoaded || view.ActualHeight <= 0 || view.Visibility != Visibility.Visible) continue;
                    var y = LazyLoadY(view);
                    if (y < ConversationScroll.ViewportHeight && y + view.ActualHeight > 0) result.Add((view, y));
                }
        }
        return result;
    }

    /// <summary>
    /// Where an element is drawn in the viewport: its position from the arrangement (as the frame draws it), the scroll
    /// offset and a held correction. TransformToVisual is not used: between a layout pass and the frame it can combine
    /// the previous frame's positions with the current transform.
    /// </summary>
    private double LazyLoadY(FrameworkElement element) =>
        ContentY(element) + ConversationScroll.Padding.Top - ConversationScroll.VerticalOffset - _gestureShift;

    /// <summary>What is around the viewport middle: the nearest sections, and each visible card's section window.</summary>
    private string LazyLoadEmptyDetails()
    {
        var middle = ConversationScroll.ViewportHeight / 2;
        var near = LazyLoadVisibleSections().OrderBy(item => Math.Abs(item.Y + item.View.ActualHeight / 2 - middle)).Take(3)
            .Select(item => $"{item.View.GetType().Name}:{item.Y:F0}/{item.View.ActualHeight:F0}");
        var cards = MessagesPanel.Children.OfType<Border>().Where(card => card.Visibility == Visibility.Visible)
            .Select(card => (Card: card, Y: LazyLoadY(card))).Where(item => item.Y < ConversationScroll.ViewportHeight && item.Y + item.Card.ActualHeight > 0)
            .Select(item => $"{MessagesPanel.Children.IndexOf(item.Card)}@{item.Y:F0}/{item.Card.ActualHeight:F0}"
                + (MessageBody(item.Card).Children.OfType<NativeVirtualizingBlockPanel>().FirstOrDefault() is { } section
                    ? $" w={section.Window.First}-{section.Window.Last}/{section.LogicalCount} r={section.RealizedCount} vp={section.Viewport?.Top:F0}"
                      + $" rows[{string.Join(",", section.RealizedViews.Select(view => $"{LazyLoadY(view):F0}/{view.ActualHeight:F0}").Take(6))}]" : ""));
        return $"v={ConversationScroll.VerticalOffset:F0} a={ArrangedOffset():F0} s={_gestureShift:F0} w={ConversationContent.Width:F0} near[{string.Join(",", near)}] cards[{string.Join("; ", cards)}]";
    }

    /// <summary>The viewport middle shows content (or the gap between two sections, not a held empty region).</summary>
    private bool LazyLoadMiddleCovered(List<(FrameworkElement View, double Y)> visible)
    {
        if (ConversationScroll.ScrollableHeight <= 0) return true;
        var middle = ConversationScroll.ViewportHeight / 2;
        return visible.Any(item => item.Y - 26 <= middle && item.Y + item.View.ActualHeight + 26 >= middle);
    }

    private async Task<object> LazyLoadSessionSwitchAsync(Guid session, int expected, List<string> failures, string name)
    {
        var fadedBefore = MessagesFadedIn;
        var watch = Stopwatch.StartNew();
        if (!await CommandAsync("session.open", new { sessionId = session })) throw new InvalidOperationException(name + ": Sitzung nicht geöffnet.");
        ShowChatView();
        RenderMessagesNow();
        await WaitForLazyLoadAsync(() => _messages.Count >= expected, name + ": die neuesten Nachrichten wurden nicht geladen.");
        double? atTail = null;
        var lost = 0;
        var maxGap = 0d;
        FrameworkElement? last = null;
        var lastY = double.NaN;
        var lastMoves = 0;
        while (watch.ElapsedMilliseconds < 2_500)
        {
            await LazyLoadFrameAsync();
            var gap = ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset;
            if (atTail is null && ConversationScroll.ScrollableHeight > 300 && gap <= 1) atTail = watch.ElapsedMilliseconds;
            if (atTail is null) continue;
            maxGap = Math.Max(maxGap, gap);
            if (gap > 1) lost++;
            // The last visible section stays where it is once the end is reached.
            var visible = LazyLoadVisibleSections();
            var bottom = visible.OrderByDescending(item => item.Y).FirstOrDefault();
            if (bottom.View is null) continue;
            if (!ReferenceEquals(bottom.View, last)) { last = bottom.View; lastY = bottom.Y; continue; }
            if (Math.Abs(bottom.Y - lastY) > 1) lastMoves++;
            lastY = bottom.Y;
        }
        var cards = MessagesPanel.Children.OfType<Border>().Count(child => child.Visibility == Visibility.Visible);
        var faded = MessagesFadedIn - fadedBefore;
        if (atTail is null) failures.Add(name + ": das Ende des Verlaufs wurde nicht erreicht.");
        if (lost > 0) failures.Add($"{name}: der Verlauf verließ das Ende ({lost} Bilder, bis {maxGap:F0} px).");
        if (lastMoves > 0) failures.Add($"{name}: der letzte sichtbare Abschnitt bewegte sich in {lastMoves} Bildern.");
        if (faded < cards) failures.Add($"{name}: nur {faded} von {cards} Nachrichten blendeten ein.");
        return new { cards, fadedCards = faded, reachedTailMs = atTail, framesOffTail = lost, maxGap = Math.Round(maxGap, 1), lastSectionMoves = lastMoves };
    }

    /// <summary>Jumps into a long message and follows every visible section frame by frame: none moves by itself.</summary>
    private async Task<object> LazyLoadJumpAsync(string messageId, double fraction, List<string> failures, string suffix)
    {
        var panel = _virtualMessages[messageId].Panel;
        var top = MessageOffset(_messageViews[messageId].View);
        ConversationScroll.ChangeView(null, fraction > 0.5 ? top : top + panel.ActualHeight - ConversationScroll.ViewportHeight, null, true);
        await Task.Delay(400, _lifetime.Token);
        var correctionsBefore = ReadingPositionCorrections;
        var fadedBefore = MessagesFadedIn;
        ConversationScroll.ChangeView(null, top + panel.ActualHeight * fraction, null, true);
        var (frames, empty, moved, largest) = await LazyLoadWatchStillAsync(700, settleFrames: 2);
        var name = $"Sprung auf {fraction:P0}{suffix}";
        if (frames == 0) failures.Add(name + ": keine Bilder beobachtet.");
        if (empty > 0) failures.Add($"{name}: die Bildmitte war in {empty} Bildern leer.");
        if (moved > 0) failures.Add($"{name}: {moved} Abschnitte bewegten sich nach dem Sprung (bis {largest:F1} px).");
        if (NativeTextFade.DisableAnimations && MessagesFadedIn != fadedBefore) failures.Add(name + ": trotz abgeschalteter Animationen eingeblendet.");
        return new { fraction, frames, emptyFrames = empty, movedSections = moved, largestMove = Math.Round(largest, 1),
            corrections = ReadingPositionCorrections - correctionsBefore, estimatedRows = panel.EstimatedRows };
    }

    /// <summary>
    /// Watches the visible sections for a while without scrolling: after <paramref name="settleFrames"/> frames no
    /// section moves by more than a pixel between two frames, and the viewport middle always shows content.
    /// </summary>
    private async Task<(int Frames, int Empty, int Moved, double Largest)> LazyLoadWatchStillAsync(int milliseconds, int settleFrames)
    {
        var watch = Stopwatch.StartNew();
        var frames = 0;
        var empty = 0;
        var largest = 0d;
        var moved = new HashSet<FrameworkElement>();
        var previous = new Dictionary<FrameworkElement, double>();
        var traced = ReadingPositionTraced;
        while (watch.ElapsedMilliseconds < milliseconds)
        {
            await LazyLoadFrameAsync();
            frames++;
            var visible = LazyLoadVisibleSections();
            if (frames > settleFrames && !LazyLoadMiddleCovered(visible)) empty++;
            foreach (var (view, y) in visible)
            {
                if (frames > settleFrames && previous.TryGetValue(view, out var before) && Math.Abs(y - before) > 1)
                {
                    moved.Add(view);
                    largest = Math.Max(largest, Math.Abs(y - before));
                    if (LazyLoadMoves.Count < 12)
                        LazyLoadMoves.Add($"f{frames} {LazyLoadDescribe(view)} {before:F1}->{y:F1} h={view.ActualHeight:F1} visible={visible.Count}");
                }
            }
            if (moved.Count > 0 && LazyLoadMoves.Count < 40 && ReadingPositionTraced > traced)
            {
                var fresh = (int)Math.Min(ReadingPositionTraced - traced, ReadingPositionTrace.Count);
                LazyLoadMoves.AddRange(ReadingPositionTrace.Skip(ReadingPositionTrace.Count - fresh).Select(entry => "  " + entry));
                traced = ReadingPositionTraced;
            }
            previous = visible.ToDictionary(item => item.View, item => item.Y);
        }
        return (frames, empty, moved.Count, largest);
    }

    private async Task<object> LazyLoadFastScrollAsync(string messageId, List<string> failures)
    {
        var panel = _virtualMessages[messageId].Panel;
        var top = MessageOffset(_messageViews[messageId].View);
        var empty = 0;
        for (var step = 0; step < 24; step++)
        {
            ConversationScroll.ChangeView(null, top + panel.ActualHeight * ((step * 7) % 24) / 24.0, null, true);
            await LazyLoadFrameAsync();
            await LazyLoadFrameAsync();
            await LazyLoadFrameAsync();
            if (!LazyLoadMiddleCovered(LazyLoadVisibleSections())) empty++;
        }
        var (frames, still, moved, largest) = await LazyLoadWatchStillAsync(600, settleFrames: 2);
        if (empty + still > 0) failures.Add($"Schnelles Scrollen: die Bildmitte war in {empty + still} Bildern leer.");
        if (moved > 0) failures.Add($"Schnelles Scrollen: {moved} Abschnitte bewegten sich danach (bis {largest:F1} px).");
        return new { jumps = 24, emptyFrames = empty + still, frames, movedSections = moved, largestMove = Math.Round(largest, 1) };
    }

    private async Task<object> LazyLoadWidthChangeAsync(string messageId, List<string> failures)
    {
        var panel = _virtualMessages[messageId].Panel;
        var top = MessageOffset(_messageViews[messageId].View);
        ConversationScroll.ChangeView(null, top + panel.ActualHeight * 0.5, null, true);
        await Task.Delay(400, _lifetime.Token);
        var results = new List<object>();
        var width = ConversationContent.Width;
        foreach (var factor in new[] { 0.72, 1.0 })
        {
            // The anchor is the section at the viewport top (the reading anchor): its top keeps its place while
            // everything rewraps.
            var anchorKey = panel.BlockAt(-LazyLoadY(panel));
            var anchorView = anchorKey is null ? null : panel.RealizedView(anchorKey);
            var anchorStart = anchorView is null ? double.NaN : LazyLoadY(anchorView);
            ConversationContent.Width = Math.Round(width * factor);
            var deviation = 0d;
            var blank = 0;
            for (var frame = 0; frame < 30; frame++)
            {
                await LazyLoadFrameAsync();
                if (frame >= 1 && !LazyLoadMiddleCovered(LazyLoadVisibleSections()))
                {
                    if (blank++ == 0) failures.Add($"Breitenwechsel ({factor:P0}) leer in Bild {frame}: {LazyLoadEmptyDetails()}");
                }
                if (anchorView is { IsLoaded: true } && frame >= 1)
                    deviation = Math.Max(deviation, Math.Abs(LazyLoadY(anchorView) - anchorStart));
            }
            results.Add(new { factor, anchor = anchorKey, deviation = Math.Round(deviation, 1), blankFrames = blank });
            if (blank > 0) failures.Add($"Breitenwechsel ({factor:P0}): die Bildmitte war in {blank} Bildern leer.");
            if (anchorView is null || double.IsNaN(anchorStart))
                failures.Add($"Breitenwechsel ({factor:P0}): kein Anker (Panel bei {LazyLoadY(panel):F0}, Höhe {panel.ActualHeight:F0}, Fenster {panel.Window.First}-{panel.Window.Last}, vp {panel.Viewport?.Top:F0}, v={ConversationScroll.VerticalOffset:F0} s={_gestureShift:F0}, Abschnitte "
                    + string.Join(",", panel.RealizedViews.Select(view => $"{LazyLoadY(view):F0}/{view.ActualHeight:F0}{(view.IsLoaded ? "" : "u")}").Take(12)) + ").");
            else if (deviation > 1.5) failures.Add($"Breitenwechsel ({factor:P0}): der gelesene Abschnitt verschob sich um {deviation:F1} px.");
        }
        ConversationContent.Width = width;
        await Task.Delay(300, _lifetime.Token);
        return results;
    }

    private async Task<object> LazyLoadOlderPageAsync(List<string> failures)
    {
        var countBefore = _messages.Count;
        // Above the loading threshold first; the anchor is taken once the scroll to the threshold has settled,
        // before the page arrives.
        ConversationScroll.ChangeView(null, 400, null, true);
        await Task.Delay(400, _lifetime.Token);
        FrameworkElement? anchor = null;
        NativeVirtualizingBlockPanel? anchorPanel = null;
        string? anchorKey = null;
        var anchorStart = double.NaN;
        var replaced = 0;
        var unrealizedBefore = NativeVirtualizingBlockPanel.Unrealized;
        void Capture(object? sender, ScrollViewerViewChangedEventArgs args)
        {
            if (args.IsIntermediate || anchor is not null || _messages.Count != countBefore || ConversationScroll.VerticalOffset >= 240) return;
            var first = LazyLoadVisibleSections().Where(item => item.Y >= 0).OrderBy(item => item.Y).FirstOrDefault();
            anchor = first.View;
            anchorStart = first.Y;
            anchorPanel = anchor is null ? null : VisualTreeHelper.GetParent(anchor) as NativeVirtualizingBlockPanel;
            anchorKey = anchor is null ? null : anchorPanel?.KeyOf(anchor);
        }
        var deviations = new List<double>();
        var trace = new List<string>();
        var watch = Stopwatch.StartNew();
        ConversationScroll.ViewChanged += Capture;
        try
        {
            ConversationScroll.ChangeView(null, 120, null, true);
            while (watch.ElapsedMilliseconds < 3_000)
            {
                await LazyLoadFrameAsync();
                if (anchor is null) continue;
                // A section is followed by its key: its view may be created anew (which is counted).
                if (anchorPanel is not null && anchorKey is not null && anchorPanel.RealizedView(anchorKey) is { } current && !ReferenceEquals(current, anchor))
                {
                    replaced++;
                    anchor = current;
                }
                if (!anchor.IsLoaded)
                {
                    trace.Add($"anchor unloaded {anchor.GetType().Name} key={anchorKey} parent={VisualTreeHelper.GetParent(anchor)?.GetType().Name} count={_messages.Count}");
                    break;
                }
                var shift = LazyLoadY(anchor) - anchorStart;
                if (_messages.Count > countBefore) deviations.Add(Math.Abs(shift));
                if (trace.Count < 40)
                    trace.Add($"{watch.ElapsedMilliseconds}:{shift:F0}/{ConversationScroll.VerticalOffset:F0}/{ConversationScroll.ScrollableHeight:F0}/{_messages.Count}");
            }
        }
        finally { ConversationScroll.ViewChanged -= Capture; }
        var maximum = deviations.DefaultIfEmpty(double.NaN).Max();
        var shifted = deviations.Count(value => value > 1);
        if (anchor is null || _messages.Count <= countBefore || deviations.Count == 0) failures.Add("Ältere Seite: wurde nicht geladen oder kein Anker sichtbar.");
        else if (shifted > 0) failures.Add($"Ältere Seite: die gelesene Nachricht verschob sich in {shifted} Bildern um bis zu {maximum:F1} px.");
        if (replaced > 0) failures.Add($"Ältere Seite: der gelesene Abschnitt wurde {replaced}-mal neu erstellt.");
        return new { messages = _messages.Count, inserted = _messages.Count - countBefore, frames = deviations.Count,
            maximumShift = Math.Round(maximum, 1), framesShifted = shifted, replacedViews = replaced, anchorKey,
            unrealized = NativeVirtualizingBlockPanel.Unrealized - unrealizedBefore, trace = string.Join(" ", trace) };
    }

    /// <summary>
    /// Scrolls up in steps of 90 px until the very first message: the sections visible in two consecutive samples
    /// all moved by exactly the step, whatever is inserted or measured above them.
    /// </summary>
    private async Task<object> LazyLoadScrollUpAsync(List<string> failures)
    {
        OnScrollToBottom(this, new RoutedEventArgs());
        await Task.Delay(500, _lifetime.Token);
        OnToolDisclosureInteraction();
        _scrollNewSessionToLatest = false;
        const double step = 240;
        var watch = Stopwatch.StartNew();
        var frames = 0;
        var wrong = 0;
        var empty = 0;
        var largest = 0d;
        var samples = new List<string>();
        var topFrames = 0;
        var previous = LazyLoadVisibleSections().ToDictionary(item => item.View, item => item.Y);
        while (watch.ElapsedMilliseconds < 45_000 && topFrames < 40)
        {
            var traced = ReadingPositionTraced;
            // The content can move as far as the drawn view is from the top (a held correction included).
            var requested = Math.Max(0, Math.Min(Math.Min(step, ConversationScroll.VerticalOffset), ConversationScroll.VerticalOffset + _gestureShift));
            if (ConversationScroll.VerticalOffset > 0) ConversationScroll.ChangeView(null, Math.Max(0, ConversationScroll.VerticalOffset - step), null, true);
            await LazyLoadFrameAsync();
            await LazyLoadFrameAsync();
            var events = ReadingPositionTraceSince(traced).Select(entry => entry.Replace("anchor ", "@", StringComparison.Ordinal)).ToArray();
            frames++;
            var visible = LazyLoadVisibleSections();
            if (!LazyLoadMiddleCovered(visible))
            {
                empty++;
                // What is around the middle: the nearest sections, and each visible card's panel window.
                if (samples.Count < 16) samples.Add($"EMPTY {frames} {LazyLoadEmptyDetails()}");
            }
            // The sections seen in both samples moved by the same amount: the scroll itself.
            var moves = visible.Where(item => previous.ContainsKey(item.View)).Select(item => item.Y - previous[item.View]).ToArray();
            if (moves.Length > 0)
            {
                var spread = moves.Max() - moves.Min();
                var deviation = Math.Max(spread, Math.Abs(moves.Average() - requested));
                if (deviation > 1.5)
                {
                    wrong++;
                    largest = Math.Max(largest, deviation);
                    if (samples.Count < 16)
                    {
                        // Which sections moved differently: kind, position and height.
                        var odd = visible.Where(item => previous.ContainsKey(item.View) && Math.Abs(item.Y - previous[item.View] - requested) > 1.5)
                            .Take(3).Select(item => $"{(item.View as ContentControl)?.Content?.GetType().Name ?? item.View.GetType().Name}:{item.Y:F0}/{item.View.ActualHeight:F0}");
                        samples.Add($"{frames}:{requested:F0}/{moves.Min():F0}..{moves.Max():F0}@{ConversationScroll.VerticalOffset:F0}[{string.Join(",", odd)}] {{{string.Join(";", events.TakeLast(6))}}} v={ConversationScroll.VerticalOffset:F0} a={ArrangedOffset():F0} s={_gestureShift:F0} {LazyLoadAnchorState()}");
                    }
                }
            }
            previous = visible.ToDictionary(item => item.View, item => item.Y);
            if (ConversationScroll.VerticalOffset <= .5 && !_historyHasMore) topFrames++;
        }
        var reachedTop = ConversationScroll.VerticalOffset <= .5 && !_historyHasMore;
        if (!reachedTop) failures.Add($"Hochscrollen: der Anfang wurde nicht erreicht ({_messages.Count} Nachrichten, Offset {ConversationScroll.VerticalOffset:F0}).");
        if (wrong > 0) failures.Add($"Hochscrollen: in {wrong} Bildern bewegte sich der Inhalt anders als gescrollt (bis {largest:F1} px): " + string.Join(" ", samples));
        if (empty > 0) failures.Add($"Hochscrollen: die Bildmitte war in {empty} Bildern leer.");
        return new { frames, messages = _messages.Count, reachedTop, wrongFrames = wrong, largestDeviation = Math.Round(largest, 1), emptyFrames = empty, samples };
    }

    /// <summary>
    /// Animated scrolling (as a wheel does) down and up through long messages: each animation moves the content
    /// monotonically and lands exactly where it was sent, while sections are realized and measured on the way.
    /// </summary>
    private async Task<object> LazyLoadAnimatedScrollAsync(List<string> failures)
    {
        var results = new List<object>();
        var reversals = 0;
        var off = 0;
        foreach (var distance in new[] { 1400d, 1400, 1400, -900, -900, 2600, -2600 })
        {
            var start = ConversationScroll.VerticalOffset;
            var goal = Math.Clamp(start + distance, 0, ConversationScroll.ScrollableHeight);
            var tracked = LazyLoadVisibleSections().OrderBy(item => Math.Abs(item.Y - ConversationScroll.ViewportHeight / 2)).FirstOrDefault();
            if (tracked.View is null) continue;
            var path = new List<double> { tracked.Y };
            var traced = ReadingPositionTraced;
            ConversationScroll.ChangeView(null, goal, null, false);
            for (var frame = 0; frame < 60; frame++)
            {
                await LazyLoadFrameAsync();
                if (!tracked.View.IsLoaded) break;
                path.Add(LazyLoadY(tracked.View));
            }
            await Task.Delay(200, _lifetime.Token);
            // Content moves against the scroll direction, never back.
            var direction = -Math.Sign(goal - start);
            var back = path.Zip(path.Skip(1), (a, b) => (b - a) * direction).Count(delta => delta < -1.5);
            var travelled = tracked.View.IsLoaded ? LazyLoadY(tracked.View) - tracked.Y : double.NaN;
            var events = ReadingPositionTraceSince(traced).Where(entry => !entry.Contains(" anchor ", StringComparison.Ordinal)).ToArray();
            // The content moved exactly as far as the reader scrolled: the offset change without the corrections of the
            // reading position, which move the offset and the content together and are not seen.
            var corrected = events.Select(entry => entry.Split(' ')).Where(parts => parts.Length >= 3 && parts[1] == "hold" && parts[2].Contains("->", StringComparison.Ordinal))
                .Select(parts => parts[2].Split("->")).Sum(move => double.Parse(move[1], System.Globalization.CultureInfo.InvariantCulture) - double.Parse(move[0], System.Globalization.CultureInfo.InvariantCulture));
            var miss = double.IsNaN(travelled) ? 0 : Math.Abs(travelled + (ConversationScroll.VerticalOffset - start - corrected));
            reversals += back;
            if (miss > 1.5) off++;
            results.Add(new { distance, landed = Math.Round(ConversationScroll.VerticalOffset - start, 1),
                travelled = Math.Round(travelled, 1), reversals = back, miss = Math.Round(miss, 1), corrected = Math.Round(corrected, 1), events = string.Join(";", events.Take(8)) });
        }
        if (reversals > 0) failures.Add($"Animiertes Scrollen: der Inhalt lief in {reversals} Bildern zurück.");
        if (off > 0) failures.Add($"Animiertes Scrollen: in {off} Bewegungen landete der Inhalt anders als gescrollt.");
        return results;
    }

    /// <summary>The reading anchor and how far it is from where it should be (diagnostics).</summary>
    private string LazyLoadAnchorState()
    {
        if (_readingAnchor is not { } anchor) return "A=none";
        var position = AnchorPosition(anchor);
        var drawn = anchor.Panel is { } panel && anchor.Key is { } key && panel.RealizedView(key) is { } view
            ? LazyLoadY(view) - ConversationScroll.Padding.Top : double.NaN;
        return $"A={MessagesPanel.Children.IndexOf(anchor.Card)}:{anchor.Key ?? anchor.Element?.GetType().Name ?? "card"} d={anchor.Distance:F0} now={(position is { } y ? y - VisibleTop : double.NaN):F0} drawn={drawn:F0}";
    }

    /// <summary>Consecutive corrections that went back to where the one before came from (two positions alternating).</summary>
    private static List<string> LazyLoadPositionFlips()
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var holds = ReadingPositionTrace.Select(entry => entry.Split(' '))
            .Where(parts => parts.Length >= 3 && parts[1] is "hold" or "end" && parts[2].Contains("->", StringComparison.Ordinal))
            .Select(parts => (Time: double.Parse(parts[0], culture), Move: parts[2].Split("->")))
            .Select(item => (item.Time, From: double.Parse(item.Move[0], culture), To: double.Parse(item.Move[1], culture))).ToArray();
        var flips = new List<string>();
        for (var index = 1; index < holds.Length; index++)
        {
            var (a, b) = (holds[index - 1], holds[index]);
            if (b.Time - a.Time < 120 && Math.Abs(b.To - a.From) < 2 && Math.Abs(a.To - a.From) > 20)
                flips.Add($"{a.From:F0}->{a.To:F0}->{b.To:F0}");
        }
        return flips;
    }

    private async Task WaitForLazyLoadAsync(Func<bool> condition, string failure)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(8)) throw new InvalidOperationException(failure);
            await Task.Delay(20, _lifetime.Token);
        }
    }

    /// <summary>About 12,000 characters: wide paragraphs, short list lines, headings and a formula.</summary>
    private static string LazyLoadLongText(int seed)
    {
        var text = new StringBuilder($"## Langer Abschnitt {seed}\n\n");
        for (var index = 0; text.Length < 12_000; index++)
            text.Append(((index + seed) % 5) switch
            {
                0 => $"### Teil {index}\n\n",
                1 => $"- Kurzer Punkt {index}\n\n",
                2 => $"Die Größe $E_{{{index}}} = m c^2$ bleibt erhalten.\n\n",
                _ => $"Absatz {index}: " + string.Concat(Enumerable.Repeat("Ein längerer Satz über die Bewegung der Teilchen im Feld. ", 3 + index % 6)) + "\n\n",
            });
        return text.ToString();
    }

    /// <summary>About 2,500 characters: a message laid out at once, with paragraphs, a list and code.</summary>
    private static string LazyLoadMediumText(int seed)
    {
        var text = new StringBuilder($"Antwort {seed}: eine mittellange Erklärung.\n\n");
        for (var index = 0; text.Length < 2_500; index++)
            text.Append((index % 4) switch
            {
                0 => "```csharp\nvar value = " + index + ";\nConsole.WriteLine(value);\n```\n\n",
                1 => $"- Punkt {index} mit etwas Text\n- Noch ein Punkt\n\n",
                _ => string.Concat(Enumerable.Repeat("Ein Satz mit mittlerer Länge, der umbricht. ", 4 + index % 3)) + "\n\n",
            });
        return text.ToString();
    }
}
