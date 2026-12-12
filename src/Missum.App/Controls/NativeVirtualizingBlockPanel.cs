using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Missum.App.Controls;

/// <summary>
/// The sections (text paragraphs, tool steps, files, receipts) of one message. Every message uses it, short or long,
/// so a message never switches between two presentations. Sections near the viewport are realized inside the layout
/// pass itself, before the frame is drawn: scrolling never shows a blank region and a section is measured before it
/// becomes visible. Sections outside keep their measured height (<see cref="NativeBlockHeights"/>), or an estimate
/// until they were laid out once. This panel never scrolls: the page keeps the reading position in one place.
/// </summary>
internal sealed class NativeVirtualizingBlockPanel : Panel
{
    /// <param name="Group">Sections of one text (its paragraphs, lists, formulas, tables, code) share a group: they are
    /// spaced as inside that text.</param>
    internal sealed record Row(string Key, object Version, double EstimatedHeight,
        Func<FrameworkElement> Create, Action<FrameworkElement>? Update = null, string? ReplacesKey = null, string? Kind = null,
        Func<double, double>? Estimate = null, string? Group = null);

    /// <summary>The gap between two sections, as between the blocks of a message card.</summary>
    internal const double RowSpacing = 12;

    /// <summary>The gap between two sections of one text, as between its blocks when it is shown as a whole.</summary>
    internal const double GroupSpacing = NativeStreamingMarkdown.BlockSpacing;

    private static double Gap(Row above, Row below) => above.Group is { } group && group == below.Group ? GroupSpacing : RowSpacing;

    private readonly Dictionary<string, (object Version, string? Kind, FrameworkElement View)> _realized = new(StringComparer.Ordinal);
    private readonly Dictionary<FrameworkElement, string> _viewKeys = [];
    private readonly Dictionary<string, int> _rowIndices = new(StringComparer.Ordinal);
    private IReadOnlyList<Row> _rows = [];
    private double[] _heights = [];
    private bool[] _exact = [];
    private double[] _offsets = [0];
    private Rect? _viewport;
    private double _width = double.NaN;
    private (int First, int Last) _window = (-1, -1);
    private bool _earlierQueued;
    private bool _trimQueued;
    private bool _trimDue;

    internal Func<bool>? PinSelection { get; set; }
    internal Action<string, FrameworkElement?>? RealizationChanged { get; set; }
    internal Action? EarlierRequested { get; set; }
    internal Action? LayoutChanged { get; set; }

    /// <summary>Raised after every arrangement, inside the layout pass (the page keeps the reading position there).</summary>
    internal Action? Arranged { get; set; }
    internal Action<Action>? Project { get; set; }

    /// <summary>
    /// Where the reader looks, relative to this panel, computed when asked: from the arrangement, the scroll offset and
    /// a correction the page holds as a render transform. The effective viewport is only the reason to look again: it
    /// is not raised for a transform, can arrive after the frame (a card that just became visible) and can describe a
    /// transform other than the current one. Without a source the effective viewport is used.
    /// </summary>
    internal Func<Rect?>? ViewportSource { get; set; }

    private Rect? CurrentViewport => ViewportSource?.Invoke() ?? _viewport;
    internal ScrollViewer? ScrollOwner { get; set; }

    /// <summary>Owner of the stored heights: the message id, so measurements outlive this panel.</summary>
    internal string HeightScope { get; set; } = Guid.NewGuid().ToString("N");

    internal int LogicalCount => _rows.Count;
    internal int RealizedCount => _realized.Count;
    internal IReadOnlyList<FrameworkElement> RealizedViews => _realized
        .OrderBy(pair => _rowIndices.GetValueOrDefault(pair.Key, int.MaxValue)).Select(pair => pair.Value.View).ToArray();

    /// <summary>How often the wrapping width changed after the first layout (smokes).</summary>
    internal int HeightResets { get; private set; }

    /// <summary>Sections laid out with an estimated height at least once (smokes and diagnostics).</summary>
    internal int EstimatedRows => _exact.Count(exact => !exact);

    /// <summary>Sections realized within the current viewport window.</summary>
    internal (int First, int Last) Window => _window;

    /// <summary>The viewport as this panel last saw it (smokes and diagnostics).</summary>
    internal Rect? Viewport => CurrentViewport;

    /// <summary>Sections taken out of the tree because they left the window (smokes and diagnostics).</summary>
    internal static long Unrealized { get; private set; }

    /// <summary>The key of a realized section's view.</summary>
    internal string? KeyOf(FrameworkElement view) => _viewKeys.GetValueOrDefault(view);

    internal NativeVirtualizingBlockPanel()
    {
        EffectiveViewportChanged += OnEffectiveViewportChanged;
    }

    private void OnEffectiveViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        _viewport = args.EffectiveViewport;
        // A new window is realized in the next layout pass.
        if (WindowFor(CurrentViewport) != _window) InvalidateMeasure();
    }

    internal void SetRows(IReadOnlyList<Row> rows)
    {
        var previous = new Dictionary<string, (Row Row, double Height, bool Exact)>(StringComparer.Ordinal);
        for (var index = 0; index < _rows.Count; index++) previous[_rows[index].Key] = (_rows[index], _heights[index], _exact[index]);
        var nextKeys = rows.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            // A live slot renamed (thinking row → answer): it keeps its view and its height.
            if (_realized.ContainsKey(row.Key) || row.ReplacesKey is not { Length: > 0 } replaced
                || nextKeys.Contains(replaced) || row.Update is null || !_realized.Remove(replaced, out var existing)) continue;
            if (previous.Remove(replaced, out var old)) previous[row.Key] = old;
            NativeBlockHeights.Rename(HeightScope, replaced, row.Key);
            RealizationChanged?.Invoke(replaced, null);
            _viewKeys[existing.View] = row.Key;
            row.Update(existing.View);
            _realized[row.Key] = (row.Version, row.Kind, existing.View);
            RealizationChanged?.Invoke(row.Key, existing.View);
        }
        _rows = rows;
        _rowIndices.Clear();
        for (var index = 0; index < _rows.Count; index++) _rowIndices[_rows[index].Key] = index;
        _heights = new double[_rows.Count];
        _exact = new bool[_rows.Count];
        for (var index = 0; index < _rows.Count; index++)
        {
            var row = _rows[index];
            if (previous.TryGetValue(row.Key, out var known) && known.Row.Kind == row.Kind)
                (_heights[index], _exact[index]) = (known.Height, known.Exact);
            else (_heights[index], _exact[index]) = StoredOrEstimated(row);
        }
        foreach (var key in _realized.Keys.Where(key => !_rowIndices.ContainsKey(key)).ToArray()) Unrealize(key);
        foreach (var (key, entry) in _realized.ToArray())
        {
            var row = _rows[_rowIndices[key]];
            if (Equals(entry.Version, row.Version) && entry.Kind == row.Kind) continue;
            row.Update?.Invoke(entry.View);
            _realized[key] = (row.Version, row.Kind, entry.View);
        }
        Reindex();
        _window = (-1, -1);
        InvalidateMeasure();
    }

    private (double Height, bool Exact) StoredOrEstimated(Row row)
    {
        var width = double.IsFinite(_width) ? _width : 0;
        if (NativeBlockHeights.TryGet(HeightScope, row.Key, width, out var stored, out var exact)) return (stored, exact);
        var estimate = width > 0 && row.Estimate is { } estimator ? estimator(width) : row.EstimatedHeight;
        return (Math.Max(1, estimate), false);
    }

    private void Reindex()
    {
        if (_offsets.Length != _rows.Count + 1) _offsets = new double[_rows.Count + 1];
        var y = 0d;
        var previous = -1;
        // Collapsed sections take no gap: they start where the next shown section starts.
        var collapsed = 0;
        for (var index = 0; index < _rows.Count; index++)
        {
            if (_heights[index] <= 0) { collapsed++; continue; }
            if (previous >= 0) y += Gap(_rows[previous], _rows[index]);
            for (var start = index - collapsed; start <= index; start++) _offsets[start] = y;
            collapsed = 0;
            y += _heights[index];
            previous = index;
        }
        for (var start = _rows.Count - collapsed; start <= _rows.Count; start++) _offsets[start] = y;
    }

    /// <summary>The bottom of the last shown section.</summary>
    private double TotalHeight => _offsets[^1];

    /// <summary>The top of a section in this panel, realized or not.</summary>
    internal double? BlockOffset(string key) => _rowIndices.TryGetValue(key, out var index) ? _offsets[index] : null;

    internal double? BlockHeight(string key) => _rowIndices.TryGetValue(key, out var index) ? _heights[index] : null;

    /// <summary>The section that contains a position of this panel (the last one starting above it).</summary>
    internal string? BlockAt(double y)
    {
        if (_rows.Count == 0) return null;
        var index = Array.BinarySearch(_offsets, 0, _rows.Count, y);
        index = index >= 0 ? index : ~index - 1;
        index = Math.Clamp(index, 0, _rows.Count - 1);
        // Skip collapsed sections that share the start of the next one.
        while (index + 1 < _rows.Count && _heights[index] <= 0) index++;
        return _rows[index].Key;
    }

    internal FrameworkElement? RealizedView(string key) => _realized.TryGetValue(key, out var entry) ? entry.View : null;

    internal void QueueRefresh() => InvalidateMeasure();

    internal void RefreshViewport() => InvalidateMeasure();

    /// <summary>The viewport moved: a new window is realized in the next layout pass, the same one is left alone.</summary>
    internal void FollowViewport()
    {
        if (WindowFor(CurrentViewport) != _window) InvalidateMeasure();
    }

    private (int First, int Last) WindowFor(Rect? viewport)
    {
        if (_rows.Count == 0 || viewport is not { } view || view.IsEmpty || !double.IsFinite(view.Top)) return (0, 0);
        var screen = Math.Max(300, view.Height);
        var from = view.Top - Math.Max(1600, screen * 2);
        var to = view.Bottom + Math.Max(900, screen);
        if (to < 0 || from > TotalHeight) return (0, 0);
        var first = Array.BinarySearch(_offsets, 0, _rows.Count, from);
        first = Math.Clamp(first >= 0 ? first : ~first - 1, 0, _rows.Count - 1);
        var last = Array.BinarySearch(_offsets, 0, _rows.Count, to);
        last = Math.Clamp(last >= 0 ? last : ~last, first + 1, _rows.Count);
        return (first, last);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : double.IsFinite(_width) ? _width : 0;
        if (!double.IsFinite(_width) || Math.Abs(width - _width) > .5)
        {
            if (double.IsFinite(_width) && _width > 0) HeightResets++;
            _width = width;
            // Realized sections are measured again below; the others take their height for this width, if known.
            for (var index = 0; index < _rows.Count; index++)
                if (!_realized.ContainsKey(_rows[index].Key)) (_heights[index], _exact[index]) = StoredOrEstimated(_rows[index]);
            Reindex();
        }
        var changed = false;
        var viewport = CurrentViewport;
        // Measuring a realized section can change the offsets and therefore the window: settle within this pass.
        for (var pass = 0; pass < 4; pass++)
        {
            var window = WindowFor(viewport);
            changed |= Realize(window);
            changed |= MeasureRealized(width);
            Reindex();
            _window = window;
            if (WindowFor(viewport) == window) break;
        }
        _trimDue = false;
        if (changed && LayoutChanged is { } layoutChanged) DispatcherQueue.TryEnqueue(() => layoutChanged());
        QueueEarlierIfReached();
        return new Size(width, TotalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (key, entry) in _realized)
        {
            if (!_rowIndices.TryGetValue(key, out var index)) continue;
            entry.View.Arrange(new Rect(0, _offsets[index], finalSize.Width, entry.View.DesiredSize.Height));
        }
        Arranged?.Invoke();
        return new Size(finalSize.Width, TotalHeight);
    }

    private bool MeasureRealized(double width)
    {
        var changed = false;
        foreach (var (key, entry) in _realized)
        {
            if (!_rowIndices.TryGetValue(key, out var index)) continue;
            entry.View.Measure(new Size(width, double.PositiveInfinity));
            var height = entry.View.Visibility == Visibility.Visible ? entry.View.DesiredSize.Height : 0;
            if (_exact[index] && Math.Abs(_heights[index] - height) < .25) continue;
            _heights[index] = height;
            _exact[index] = true;
            if (width > 0) NativeBlockHeights.Put(HeightScope, key, width, height);
            changed = true;
        }
        return changed;
    }

    private bool Realize((int First, int Last) window)
    {
        var (first, last) = window;
        var pin = PinSelection?.Invoke() == true;
        var changed = false;
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        foreach (var key in _realized.Keys.ToArray())
        {
            var index = _rowIndices.GetValueOrDefault(key, -1);
            if (index >= first && index < last) continue;
            // A selection owns its native runs, and focus stays where the keyboard is.
            if (pin || focused is not null && Contains(_realized[key].View, focused)) continue;
            // A section that left the window is removed once the frame has settled: within one frame the viewport can
            // pass through positions that are never drawn (content inserted above, before the reading position is
            // held), and a section that comes back would be created anew.
            if (index >= 0 && !_trimDue) { QueueTrim(); continue; }
            Unrealize(key);
            changed = true;
        }
        for (var index = first; index < last; index++)
        {
            var row = _rows[index];
            if (_realized.TryGetValue(row.Key, out var entry))
            {
                if (Equals(entry.Version, row.Version) && entry.Kind == row.Kind) continue;
                row.Update?.Invoke(entry.View);
                _realized[row.Key] = (row.Version, row.Kind, entry.View);
                continue;
            }
            var view = row.Create();
            _viewKeys[view] = row.Key;
            _realized[row.Key] = (row.Version, row.Kind, view);
            Children.Insert(ChildIndexFor(index), view);
            RealizationChanged?.Invoke(row.Key, view);
            changed = true;
        }
        return changed;
    }

    private void QueueTrim()
    {
        if (_trimQueued) return;
        _trimQueued = true;
        NativeFrameClock.Subscribe(_ =>
        {
            _trimQueued = false;
            _trimDue = true;
            InvalidateMeasure();
            return false;
        });
    }

    /// <summary>Children stay in reading order (tab order, selection and accessibility follow it).</summary>
    private int ChildIndexFor(int rowIndex)
    {
        var position = 0;
        foreach (var child in Children)
        {
            if (child is FrameworkElement view && _viewKeys.TryGetValue(view, out var key)
                && _rowIndices.GetValueOrDefault(key, int.MaxValue) > rowIndex) return position;
            position++;
        }
        return position;
    }

    private void Unrealize(string key)
    {
        if (!_realized.Remove(key, out var entry)) return;
        Unrealized++;
        Children.Remove(entry.View);
        _viewKeys.Remove(entry.View);
        if (entry.View is IDisposable disposable) disposable.Dispose();
        RealizationChanged?.Invoke(key, null);
    }

    private static bool Contains(DependencyObject ancestor, DependencyObject element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    private void QueueEarlierIfReached()
    {
        if (EarlierRequested is null || _earlierQueued || _rows.Count == 0 || CurrentViewport is not { } view || view.IsEmpty) return;
        // The first section is in view: older tool steps of this message are loaded.
        if (!_realized.ContainsKey(_rows[0].Key) || view.Bottom < 0 || view.Top > Math.Max(view.Height, 300)) return;
        _earlierQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _earlierQueued = false;
            EarlierRequested?.Invoke();
        });
    }
}
