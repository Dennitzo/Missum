using Missum.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

/// <summary>
/// The one place that keeps the conversation where the reader is. Nothing else compensates scrolling.
/// <list type="bullet">
/// <item>Following the live end: after every layout pass the view sits at the end.</item>
/// <item>Reading: the section at the top of the viewport is the anchor (a message section by key, or an element
/// outside the sections). After every layout pass — older history inserted, a long message prepared, a section measured,
/// a step opened above — the view is placed so that the anchor is exactly where it was. The target is absolute
/// (anchor position minus its distance to the viewport top), so repeated passes never add up a correction twice.</item>
/// <item>A correction is shown in the same layout pass as the change that caused it: the content's arrangement places
/// it (<see cref="NativeConversationContent.Arranged"/>, before the frame is drawn) as a render transform of the
/// content, which every pass sets to exactly the part the scroll offset has not taken over yet. The offset follows
/// afterwards (a view change lands a pass or a frame later). No frame shows the uncorrected position.</item>
/// <item>The view changes this makes are marked: their echo is not taken as the reader's scrolling.</item>
/// <item>While the reader scrolls (a manipulation or an animated scroll), the correction stays in the transform and is
/// not scrolled, so their scrolling is never interrupted; it is folded into the offset when the gesture ends.</item>
/// <item>While a run is active the content never gets shorter (a floor of its largest height), so a shrinking live end
/// does not pull the view down.</item>
/// </list>
/// </summary>
public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// What the reader looks at: a section of a message (panel and key, with its view as fallback) or an element of the
    /// message card, and the distance of its top to the viewport top (negative when it starts above).
    /// </summary>
    private sealed record ReadingAnchor(Border Card, NativeVirtualizingBlockPanel? Panel, string? Key, FrameworkElement? Element,
        double Distance, long Intent);

    private ReadingAnchor? _readingAnchor;
    private double? _pendingScrollTarget;
    private bool _readingGesture;
    private double _gestureShift;
    private readonly TranslateTransform _gestureTransform = new();
    private double _tailFloor;
    private bool _readingPositionSubscribed;
    /// <summary>The arranged offset when the reading position was last taken or held: a different one was scrolled.</summary>
    private double? _heldOffset;
    /// <summary>When the reader last scrolled without a manipulation (scrollbar, keys, navigation).</summary>
    private long _readerScrolledAt;
    private bool _foldQueued;
    private double _windowsRealizedAt = double.NaN;
    /// <summary>The content's height while it is being arranged (its ActualHeight follows only afterwards).</summary>
    private double? _arrangingHeight;

    /// <summary>
    /// The reader is scrolling: a manipulation, or a view change of theirs within the last moments. Corrections are then
    /// only drawn (the transform) and become the offset once they paused, so no view change of ours crosses theirs.
    /// </summary>
    private bool ReaderScrolling => _readingGesture || Environment.TickCount64 - _readerScrolledAt < 120;

    /// <summary>Corrections the reading position made (smokes).</summary>
    internal static long ReadingPositionCorrections { get; private set; }

    /// <summary>Whether anchor events are traced (a smoke reads them); off, nothing is formatted.</summary>
    internal static bool ReadingPositionTracing { get; set; }

    /// <summary>Recent anchor events while <see cref="ReadingPositionTracing"/> is on.</summary>
    internal static List<string> ReadingPositionTrace { get; } = [];

    /// <summary>How many entries were traced so far (the trace itself keeps the last 400).</summary>
    internal static long ReadingPositionTraced { get; private set; }

    /// <summary>The entries traced since <paramref name="mark"/> (a former <see cref="ReadingPositionTraced"/>).</summary>
    internal static IEnumerable<string> ReadingPositionTraceSince(long mark) =>
        ReadingPositionTrace.TakeLast((int)Math.Clamp(ReadingPositionTraced - mark, 0, ReadingPositionTrace.Count));

    private static void TraceReading(string entry)
    {
        ReadingPositionTraced++;
        if (ReadingPositionTrace.Count >= 400) ReadingPositionTrace.RemoveAt(0);
        ReadingPositionTrace.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{NativeTextFade.Now:F0} {entry}"));
    }

    /// <summary>The reader is not at the live end, not selecting and not navigating: what they read stays put.</summary>
    private bool ReadingPositionActive => !ShouldFollowConversationTail && _conversationSelection?.IsSelecting != true
        && !HasPromptTimelineTarget && BodyGrid.Visibility == Visibility.Visible && IsConversationActiveView && !_disposed;

    private bool FollowsConversationEnd => ShouldFollowConversationTail && CanFollowConversationTail
        && _conversationSelection?.IsSelecting != true && !HasPromptTimelineTarget
        && BodyGrid.Visibility == Visibility.Visible && IsConversationActiveView && !_disposed;

    private void EnsureReadingPositionHold()
    {
        if (_readingPositionSubscribed) return;
        _readingPositionSubscribed = true;
        ConversationContent.RenderTransform = _gestureTransform;
        ConversationContent.LayoutUpdated += OnReadingPositionLayoutUpdated;
        ConversationContent.Arranged = size => OnConversationContentArranged(size.Height, "content");
        MessagesPanel.Arranged = () => OnConversationContentArranged(null, "messages");
    }

    /// <summary>A new conversation (or tab) starts without an anchor, a floor or a held correction.</summary>
    private void ResetReadingPosition()
    {
        _readingAnchor = null;
        _pendingScrollTarget = null;
        _heldOffset = null;
        _readingGesture = false;
        _windowsRealizedAt = double.NaN;
        SetGestureShift(0);
        _tailFloor = 0;
        if (ConversationContent.MinHeight != 0) ConversationContent.MinHeight = 0;
    }

    /// <summary>
    /// An element's position in the content, from the arrangement itself (the layout offsets up to the content). Inside
    /// a layout pass this is the state the frame will draw; TransformToVisual can still report a position of the
    /// previous frame for an element whose arrangement has not been committed yet.
    /// </summary>
    private double ContentY(FrameworkElement element)
    {
        var y = 0d;
        for (DependencyObject? current = element; current is UIElement item; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ConversationContent)) return y;
            y += item.ActualOffset.Y;
        }
        return element.TransformToVisual(ConversationContent).TransformPoint(new()).Y;
    }

    /// <summary>The viewport top in content coordinates, as the reader sees it (including a held correction).</summary>
    private double VisibleTop => ArrangedOffset() - ConversationScroll.Padding.Top + _gestureShift;

    /// <summary>
    /// The scroll offset the current arrangement was made with, measured from the content's position in the viewport
    /// (the offset property can lag the arrangement while a view change is applied).
    /// </summary>
    private double ArrangedOffset()
    {
        try
        {
            var visual = MessagesPanel.TransformToVisual(ConversationScroll).TransformPoint(new()).Y;
            return ContentY(MessagesPanel) + ConversationScroll.Padding.Top - visual - _gestureShift;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { return ConversationScroll.VerticalOffset; }
    }

    /// <summary>
    /// The viewport top in content coordinates as it is drawn now: the scroll offset and the held correction, or our
    /// own view change's target once the offset reached it (the transform goes in the same pass).
    /// </summary>
    private double DrawnViewportTop
    {
        get
        {
            var offset = ConversationScroll.VerticalOffset;
            var top = _pendingScrollTarget is { } pending && Math.Abs(offset - pending) <= .5 ? pending : offset + _gestureShift;
            return top - ConversationScroll.Padding.Top;
        }
    }

    /// <summary>
    /// The sections are realized where the content is drawn: once the drawn viewport moved far enough since their
    /// windows were taken (scrolling, a held correction), every message takes its window again.
    /// </summary>
    private void RefreshSectionWindowsIfMoved()
    {
        var top = DrawnViewportTop;
        if (!double.IsNaN(_windowsRealizedAt) && Math.Abs(top - _windowsRealizedAt) < 150) return;
        _windowsRealizedAt = top;
        foreach (var (id, state) in _virtualMessages)
            if (DisplayMessages.ContainsKey(id)) state.Panel.FollowViewport();
    }

    /// <summary>
    /// The largest offset the current layout allows. The scroll viewer's padding (including the composer's inset) is
    /// outside its viewport and its extent: the content scrolls exactly its height minus the viewport.
    /// </summary>
    private double LayoutScrollLimit => Math.Max(0, (_arrangingHeight ?? ConversationContent.ActualHeight) - ConversationScroll.ViewportHeight);

    private void CaptureReadingAnchor()
    {
        _readingAnchor = null;
        if (!ReadingPositionActive) return;
        var top = VisibleTop;
        foreach (var card in MessagesPanel.Children.OfType<Border>())
        {
            if (card.Visibility != Visibility.Visible || !card.IsLoaded) continue;
            var cardY = ContentY(card);
            if (cardY + card.ActualHeight <= top) continue;
            if (cardY >= top) { Anchor(card, null, null, null, cardY - top); return; }
            foreach (var child in MessageBody(card).Children.OfType<FrameworkElement>())
            {
                if (child.Visibility != Visibility.Visible || !child.IsLoaded) continue;
                var childY = ContentY(child);
                if (childY + child.ActualHeight <= top) continue;
                if (child is NativeVirtualizingBlockPanel panel && childY < top && panel.BlockAt(top - childY) is { } key
                    && panel.BlockOffset(key) is { } offset)
                {
                    Anchor(card, panel, key, panel.RealizedView(key), childY + offset - top);
                    return;
                }
                Anchor(card, null, null, child, childY - top);
                return;
            }
            Anchor(card, null, null, null, cardY - top);
            return;
        }
    }

    private void Anchor(Border card, NativeVirtualizingBlockPanel? panel, string? key, FrameworkElement? element, double distance)
    {
        _readingAnchor = new(card, panel, key, element, distance, _conversationScrollIntent);
        _heldOffset = ArrangedOffset();
        if (ReadingPositionTracing) TraceReading($"anchor {MessagesPanel.Children.IndexOf(card)}:{key ?? element?.GetType().Name ?? "card"} d={distance:F0} off={ConversationScroll.VerticalOffset:F0} a={_heldOffset:F0} shift={_gestureShift:F0} follow={FollowsConversationEnd}");
    }

    /// <summary>Where the anchor is now, in content coordinates; null when it left the conversation.</summary>
    private double? AnchorPosition(ReadingAnchor anchor)
    {
        if (anchor.Card.Visibility != Visibility.Visible || !anchor.Card.IsLoaded || !MessagesPanel.Children.Contains(anchor.Card)) return null;
        if (anchor.Panel is { } panel)
        {
            if (panel.IsLoaded && anchor.Key is { } key && panel.BlockOffset(key) is { } offset) return ContentY(panel) + offset;
            // A renamed live slot keeps its view.
            if (anchor.Element is { IsLoaded: true } view && VisualTreeHelper.GetParent(view) == panel) return ContentY(view);
            return null;
        }
        if (anchor.Element is { } element)
            return element.IsLoaded && element.Visibility == Visibility.Visible && IsWithin(element, anchor.Card) ? ContentY(element) : null;
        return ContentY(anchor.Card);
    }

    private static bool IsWithin(DependencyObject element, DependencyObject ancestor)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    /// <summary>
    /// The content was arranged (inside the layout pass, before the frame is drawn): what changed in it is corrected in
    /// the same frame, as a transform. Only when no view change is on its way — a scroll in the same pass is resolved
    /// by the full hold afterwards, which also moves the offset.
    /// </summary>
    private void OnConversationContentArranged(double? height, string source)
    {
        if (_disposed || _heldOffset is not { } held) return;
        try
        {
            var applied = ArrangedOffset();
            if (Math.Abs(applied - held) > .5 || Math.Abs(ConversationScroll.VerticalOffset - held) > .5) return;
            _arrangingHeight = height;
            double target;
            if (FollowsConversationEnd) target = LayoutScrollLimit;
            else if (ReadingPositionActive && _readingAnchor is { } anchor && anchor.Intent == _conversationScrollIntent
                && AnchorPosition(anchor) is { } position)
                target = Math.Clamp(position - anchor.Distance + ConversationScroll.Padding.Top, 0, LayoutScrollLimit);
            else return;
            if (ReadingPositionTracing && Math.Abs(target - applied - _gestureShift) >= .5)
                TraceReading($"arranged {source} t={target:F0} a={applied:F0} s={_gestureShift:F0}->{target - applied:F0}");
            SetGestureShift(target - applied);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // An element is in the middle of leaving the tree: the hold after the pass takes care of it.
        }
        finally { _arrangingHeight = null; }
    }

    private void OnReadingPositionLayoutUpdated(object? sender, object args)
    {
        if (_disposed) return;
        try { HoldReadingPosition(); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // An element left the tree in the middle of the pass: start over from the visible position.
            _readingAnchor = null;
        }
    }

    private void HoldReadingPosition()
    {
        HoldTailFloor();
        if (FollowsConversationEnd)
        {
            _readingAnchor = null;
            Place(LayoutScrollLimit, "end");
            return;
        }
        if (!ReadingPositionActive)
        {
            _readingAnchor = null;
            _heldOffset = null;
            if (_gestureShift != 0 && !_readingGesture)
            {
                // Selecting or navigating takes over: the held correction becomes a plain offset.
                var folded = ArrangedOffset() + _gestureShift;
                SetGestureShift(0);
                _pendingScrollTarget = null;
                ConversationScroll.ChangeView(null, folded, null, true);
            }
            return;
        }
        // The reader scrolled since the anchor was taken (their view change is still on its way): take it anew.
        if (_readingAnchor is null || _readingAnchor.Intent != _conversationScrollIntent && !_readingGesture && _pendingScrollTarget is null)
        {
            CaptureReadingAnchor();
            return;
        }
        // Our correction landed in this arrangement, or the offset moved without one (the reader or a navigation
        // scrolled, and its view change event may still be on its way): then the anchor moves with the view, whatever
        // else changed in the same pass, and what is visible afterwards is the new anchor.
        var applied = ArrangedOffset();
        var scrolled = false;
        if (_pendingScrollTarget is { } pending && Math.Abs(applied - pending) <= .5)
        {
            _pendingScrollTarget = null;
            _heldOffset = applied;
        }
        else if (_heldOffset is { } held && Math.Abs(applied - held) > .5)
        {
            _readingAnchor = _readingAnchor with { Distance = _readingAnchor.Distance - (applied - held) };
            scrolled = true;
            _readerScrolledAt = Environment.TickCount64;
            if (ReadingPositionTracing) TraceReading($"scrolled {held:F0}->{applied:F0} v={ConversationScroll.VerticalOffset:F0} p={_pendingScrollTarget:F0}");
        }
        if (AnchorPosition(_readingAnchor) is not { } position)
        {
            if (ReadingPositionTracing) TraceReading("anchor lost");
            CaptureReadingAnchor();
            return;
        }
        Place(Math.Clamp(position - _readingAnchor.Distance + ConversationScroll.Padding.Top, 0, LayoutScrollLimit), "hold");
        if (scrolled) CaptureReadingAnchor();
    }

    /// <summary>
    /// Shows the view at <paramref name="target"/> now (the part the offset has not reached yet as a transform) and,
    /// unless the reader is scrolling, moves the offset there.
    /// </summary>
    private void Place(double target, string reason)
    {
        var applied = ArrangedOffset();
        if (ReadingPositionTracing && Math.Abs(target - applied - _gestureShift) >= .5)
            TraceReading($"place {reason} t={target:F0} a={applied:F0} v={ConversationScroll.VerticalOffset:F0} s={_gestureShift:F0}->{target - applied:F0} lim={LayoutScrollLimit:F0} sh={ConversationScroll.ScrollableHeight:F0}");
        SetGestureShift(target - applied);
        _heldOffset = applied;
        if (reason == "hold" && ReaderScrolling) QueueFold();
        else if (!_readingGesture) ScrollTo(target, applied, reason);
    }

    /// <summary>Once the reader paused, a correction held in the transform becomes the offset.</summary>
    private void QueueFold()
    {
        if (_foldQueued) return;
        _foldQueued = true;
        NativeFrameClock.Subscribe(_ =>
        {
            if (_disposed) return _foldQueued = false;
            if (ReaderScrolling) return true;
            _foldQueued = false;
            try { HoldReadingPosition(); }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            { _readingAnchor = null; }
            return false;
        });
    }

    private void ScrollTo(double target, double applied, string reason)
    {
        if (Math.Abs(target - applied) <= .5) { _pendingScrollTarget = null; return; }
        if (_pendingScrollTarget is { } pending && Math.Abs(pending - target) <= .5) return;
        // The scroll viewer takes over grown content after this pass and would clamp the view change to its old extent
        // (which would read as the reader scrolling): until then the correction stays drawn and is scrolled next frame.
        if (target > ConversationScroll.ScrollableHeight + .5 && ConversationScroll.ExtentHeight + .5 < ConversationContent.ActualHeight)
        {
            QueueFold();
            return;
        }
        _pendingScrollTarget = target;
        if (reason == "hold") ReadingPositionCorrections++;
        if (ReadingPositionTracing) TraceReading($"{reason} {applied:F0}->{target:F0}");
        ConversationScroll.ChangeView(null, target, null, true);
    }

    private void SetGestureShift(double shift)
    {
        if (Math.Abs(shift) < .5) shift = 0;
        if (shift == _gestureShift) return;
        _gestureShift = shift;
        _gestureTransform.Y = -shift;
        // The sections are realized where the content is drawn, not where the offset alone would put it.
        RefreshSectionWindowsIfMoved();
    }

    /// <summary>
    /// The conversation's view changed. Its own correction (the marked echo) keeps the anchor; the reader's scrolling
    /// sets a new one. During a manipulation or an animated scroll the anchor follows the reader and corrections are held.
    /// </summary>
    private void ObserveReadingPositionScroll(bool intermediate)
    {
        EnsureReadingPositionHold();
        RefreshSectionWindowsIfMoved();
        var offset = ConversationScroll.VerticalOffset;
        if (intermediate)
        {
            if (_pendingScrollTarget is { } ours && Math.Abs(offset - ours) <= 1) return;
            _readingGesture = true;
        }
        else if (_readingGesture)
        {
            // The gesture ended: the held correction becomes the offset; the transform shrinks as the offset lands.
            _readingGesture = false;
            if (ReadingPositionTracing && _gestureShift != 0) TraceReading($"fold {offset:F0}+{_gestureShift:F0}");
        }
        // The hold tells our own correction landing from the reader's scrolling by the arrangement.
        try { HoldReadingPosition(); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { _readingAnchor = null; }
    }

    /// <summary>
    /// During a run the content keeps its largest height: the live end shrinking does not move the view. The floor
    /// follows what the conversation itself needs (not the arranged height, which contains the floor and can still be
    /// the one of the conversation shown before), and it only covers a shrinking live end: once the content is more
    /// than half a viewport shorter — another running conversation was opened, a snapshot replaced the messages — the
    /// floor is given up, so no empty stretch stands where the conversation should be.
    /// </summary>
    private void HoldTailFloor()
    {
        if (!_running || !IsConversationActiveView)
        {
            if (_tailFloor > 0) { _tailFloor = 0; ConversationContent.MinHeight = 0; }
            return;
        }
        var needed = 0d;
        foreach (var child in ConversationContent.Children)
            if (child is FrameworkElement { Visibility: Visibility.Visible } element)
                needed = Math.Max(needed, element.DesiredSize.Height);
        if (needed > _tailFloor + .5) _tailFloor = needed;
        else if (_tailFloor - needed > Math.Max(120, ConversationScroll.ViewportHeight / 2)) _tailFloor = needed;
        else return;
        ConversationContent.MinHeight = _tailFloor;
    }
}
