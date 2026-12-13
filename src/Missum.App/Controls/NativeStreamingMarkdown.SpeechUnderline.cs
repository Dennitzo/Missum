using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Missum.App.Controls;

public sealed partial class NativeStreamingMarkdown
{
    /// <summary>
    /// The read-aloud mark: an accent-colored line under the spoken text instead of a filled
    /// background. It is a composition layer above the text element, so the text itself, its
    /// colors and its selection stay untouched; a new width re-wraps the lines and redraws it.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, TextRange[]> SpokenMarks = new();

    /// <summary>
    /// The layer of each text element that was ever marked. It stays attached for the element's lifetime and only
    /// its lines change: lines removed from an attached layer leave the screen with the next frame. Detaching the
    /// layer (SetElementChildVisual with null) or replacing it by a new one left the old lines painted until the
    /// text was rendered again, e.g. by scrolling (measured on screen captures by the speech-mark smoke).
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, ContainerVisual> Layers = new();

    /// <summary>The spoken ranges currently underlined in one text element (smokes and diagnostics).</summary>
    internal static IReadOnlyList<TextRange> SpeechMarks(FrameworkElement owner) =>
        SpokenMarks.TryGetValue(owner, out var ranges) ? ranges : [];

    private sealed class SpeechUnderline
    {
        private const float Thickness = 2f;
        private readonly FrameworkElement _owner;
        private TextRange[] _ranges = [];
        private bool _attached;
        private bool _retryAfterLayout;
        private int _layoutRetries;

        internal SpeechUnderline(FrameworkElement owner) => _owner = owner;

        /// <summary>True when exactly these ranges are already visibly marked.</summary>
        internal bool Shows(TextRange[] ranges) => _attached && _drawnLines > 0 && _ranges.Length == ranges.Length
            && _ranges.Zip(ranges).All(static pair => pair.First.StartIndex == pair.Second.StartIndex && pair.First.Length == pair.Second.Length);

        private int _drawnLines;

        internal void Show(TextRange[] ranges)
        {
            _ranges = ranges;
            _layoutRetries = 0;
            SpokenMarks.AddOrUpdate(_owner, ranges);
            if (!_attached)
            {
                _owner.SizeChanged += OnSizeChanged;
                _attached = true;
            }
            Draw();
        }

        internal void Clear()
        {
            if (_attached) _owner.SizeChanged -= OnSizeChanged;
            if (_retryAfterLayout) _owner.LayoutUpdated -= OnLayoutUpdated;
            _attached = false;
            _retryAfterLayout = false;
            _drawnLines = 0;
            SpokenMarks.Remove(_owner);
            if (Layers.TryGetValue(_owner, out var layer)) layer.Children.RemoveAll();
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Draw();

        private void OnLayoutUpdated(object? sender, object e)
        {
            _owner.LayoutUpdated -= OnLayoutUpdated;
            _retryAfterLayout = false;
            if (_attached) Draw();
        }

        private void Draw()
        {
            var compositor = ElementCompositionPreview.GetElementVisual(_owner).Compositor;
            if (!Layers.TryGetValue(_owner, out var container))
            {
                container = compositor.CreateContainerVisual();
                Layers.Add(_owner, container);
                ElementCompositionPreview.SetElementChildVisual(_owner, container);
            }
            container.Children.RemoveAll();
            var brush = compositor.CreateColorBrush(NativeThemeBrushes.ReadableAccent.Color);
            var lines = Lines();
            foreach (var (left, right, bottom) in lines)
            {
                if (right - left < 1) continue;
                var line = compositor.CreateSpriteVisual();
                line.Brush = brush;
                line.Offset = new Vector3((float)left, (float)bottom - Thickness, 0);
                line.Size = new Vector2((float)(right - left), Thickness);
                container.Children.InsertAtTop(line);
            }
            _drawnLines = container.Children.Count;
            // A text element that is not laid out yet reports empty character boxes: draw again
            // once the next layout pass has placed the text.
            if (lines.Count == 0 && !_retryAfterLayout && _layoutRetries++ < 3 && (_ranges.Length > 0 || _owner is ScrollViewer))
            {
                _retryAfterLayout = true;
                _owner.LayoutUpdated += OnLayoutUpdated;
            }
        }

        /// <summary>One segment per visual line: a formula gets a line under its whole width.</summary>
        private List<(double Left, double Right, double Bottom)> Lines()
        {
            if (_owner is ScrollViewer formula)
            {
                var width = formula.Content is FrameworkElement content ? Math.Min(content.ActualWidth, formula.ActualWidth) : formula.ActualWidth;
                return width > 0 ? [(0, width, formula.ActualHeight)] : [];
            }
            var lines = new List<(double Left, double Right, double Bottom)>();
            foreach (var range in _ranges)
                foreach (var rect in CharacterRects(range.StartIndex, range.StartIndex + range.Length))
                {
                    if (rect.Height <= 0) continue;
                    // Just below the glyphs, not at the bottom of a tall line box (LineHeight 26).
                    var bottom = rect.Y + Math.Min(rect.Height, FontSize(_owner) * 1.3) + 1;
                    var index = lines.FindIndex(line => Math.Abs(line.Bottom - bottom) < rect.Height / 2);
                    if (index < 0) lines.Add((rect.X, rect.X + rect.Width, bottom));
                    else lines[index] = (Math.Min(lines[index].Left, rect.X), Math.Max(lines[index].Right, rect.X + rect.Width),
                        Math.Max(lines[index].Bottom, bottom));
                }
            return lines;
        }

        /// <summary>
        /// Rectangles of the characters in [start, end), counted like TextHighlighter: run text and
        /// line breaks count, inline UI containers (formulas) do not.
        /// </summary>
        private IEnumerable<Rect> CharacterRects(int start, int end)
        {
            var offset = 0;
            var inlines = _owner switch
            {
                TextBlock text => (IEnumerable<Inline>)text.Inlines,
                RichTextBlock rich => rich.Blocks.OfType<Paragraph>().SelectMany(static paragraph => paragraph.Inlines),
                _ => [],
            };
            foreach (var run in Runs(inlines))
            {
                if (run is LineBreak)
                {
                    offset++;
                    continue;
                }
                var text = ((Run)run).Text ?? string.Empty;
                var first = Math.Max(start, offset);
                var last = Math.Min(end, offset + text.Length);
                for (var index = first; index < last; index++)
                {
                    if (char.IsWhiteSpace(text[index - offset]) && index == last - 1) continue;
                    var position = run.ContentStart.GetPositionAtOffset(index - offset, LogicalDirection.Forward);
                    if (position is null) continue;
                    var rect = position.GetCharacterRect(LogicalDirection.Forward);
                    // Some text stacks report a caret rectangle; the next caret gives the character width.
                    // Only a caret inside the same run measures the width: the caret after the last
                    // character can sit at the paragraph end, i.e. at the right edge of the block.
                    var fontSize = FontSize(_owner);
                    if (rect.Width <= 0 && index - offset + 1 < text.Length
                        && run.ContentStart.GetPositionAtOffset(index - offset + 1, LogicalDirection.Forward) is { } next)
                    {
                        var after = next.GetCharacterRect(LogicalDirection.Forward);
                        if (Math.Abs(after.Y - rect.Y) < 1 && after.X > rect.X) rect.Width = after.X - rect.X;
                    }
                    if (rect.Width <= 0 || rect.Width > fontSize * 2) rect.Width = fontSize * 0.5;
                    yield return rect;
                }
                offset += text.Length;
                if (offset >= end) yield break;
            }
        }

        private static double FontSize(FrameworkElement owner) => owner switch
        {
            TextBlock text => text.FontSize,
            RichTextBlock rich => rich.FontSize,
            _ => 16,
        };

        private static IEnumerable<Inline> Runs(IEnumerable<Inline> inlines)
        {
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case Run or LineBreak:
                        yield return inline;
                        break;
                    case Span span:
                        foreach (var child in Runs(span.Inlines)) yield return child;
                        break;
                }
            }
        }
    }
}
