using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Controls;

/// <summary>RichTextBlock supplies true inline UI containers, so formulas wrap with the surrounding sentence.</summary>
public sealed class NativeMathParagraph : UserControl
{
    private readonly Paragraph _paragraph = new();
    private readonly RichTextBlock _text = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, LineHeight = 26 };
    private readonly List<(NativeStreamingMarkdown.MathInlineSpec Spec, Inline Inline, Run? Run)> _runs = [];
    private double _renderedFontSize;
    internal InlineCollection TrailingInlines => _paragraph.Inlines;
    internal IList<TextHighlighter> TextHighlighters => _text.TextHighlighters;
    internal RichTextBlock TextView => _text;
    // InlineUIContainer children may not exist in the visual tree until the
    // first arrange. Async readiness must still see their logical workers.
    internal IEnumerable<NativeFormulaView> FormulaViews => _runs.SelectMany(run => Formulas(run.Inline));
    internal TextAlignment TextAlignment { get => _text.TextAlignment; set => _text.TextAlignment = value; }

    public NativeMathParagraph()
    {
        FontFamily = new FontFamily("Segoe UI Variable Text");
        FontSize = 16;
        FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        Foreground = NativeThemeBrushes.Text;
        _text.FontFamily = FontFamily;
        _text.Blocks.Add(_paragraph);
        Content = _text;
    }

    public void UpdateText(string text)
    {
        var tokenized = NativeStreamingMarkdown.TokenizeMath(text);
        UpdateTokenizedText(tokenized.Text, tokenized.Prefix);
    }

    /// <summary>The text that TextHighlighter indices count: run text only, formulas excluded.</summary>
    internal string VisibleText => string.Concat(_runs.Where(static run => run.Run is not null).Select(static run => run.Run!.Text));

    /// <param name="fade">Receives the newly visible characters and formulas of a streaming reveal.</param>
    /// <param name="previousVisible">Text that was already visible in the element this paragraph replaces.</param>
    internal void UpdateTokenizedText(string text, string mathTokenPrefix, INativeRevealFade? fade = null, string? previousVisible = null)
    {
        var fontChanged = _renderedFontSize != FontSize;
        var oldVisible = _runs.Count == 0 && previousVisible is not null ? previousVisible : VisibleText;
        List<NativeFormulaView>? createdFormulas = null;
        _text.FontSize = FontSize;
        _text.FontWeight = FontWeight;
        _text.Foreground = Foreground;
        _text.FontFamily = FontFamily;
        _renderedFontSize = FontSize;
        var pieces = NativeStreamingMarkdown.ParseMathInlines(text, mathTokenPrefix);
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            if (i < _runs.Count && _runs[i].Spec == piece && (!piece.IsMath || !fontChanged)) continue;
            if (!piece.IsMath && i < _runs.Count && _runs[i].Run is { } oldText && _runs[i].Spec.Kind == piece.Kind)
            {
                oldText.Text = piece.Text;
                if (_runs[i].Inline is Hyperlink link) link.NavigateUri = piece.Uri;
                _runs[i] = (piece, _runs[i].Inline, oldText);
                continue;
            }
            Run? run = null;
            Inline content;
            if (piece.IsMath)
            {
                var formula = new NativeFormulaView(piece.Text, piece.Display, FontSize, piece.Uri, piece.RenderLatex,
                    IsLoaded ? ActualTheme != ElementTheme.Light : null);
                formula.SizeChanged += (_, _) => UpdateFormulaLineHeight();
                content = new InlineUIContainer { Child = formula };
                (createdFormulas ??= []).Add(formula);
            }
            else
            {
                run = new Run { Text = piece.Text, FontFamily = new FontFamily(piece.Kind == NativeStreamingMarkdown.InlineKind.Code ? "Cascadia Mono" : "Segoe UI Variable Text") };
                content = run;
            }
            Inline inline = piece.Kind switch
            {
                NativeStreamingMarkdown.InlineKind.Bold => new Bold { Inlines = { content } },
                // WinUI Hyperlink rejects InlineUIContainer; the native formula button owns the link instead.
                NativeStreamingMarkdown.InlineKind.Link when !piece.IsMath => new Hyperlink { NavigateUri = piece.Uri, Foreground = NativeThemeBrushes.ReadableAccent, Inlines = { content } },
                _ => content,
            };
            if (i < _runs.Count) { _paragraph.Inlines.RemoveAt(i); _paragraph.Inlines.Insert(i, inline); _runs[i] = (piece, inline, run); }
            else { _paragraph.Inlines.Add(inline); _runs.Add((piece, inline, run)); }
        }
        while (_runs.Count > pieces.Count) { _paragraph.Inlines.RemoveAt(_runs.Count - 1); _runs.RemoveAt(_runs.Count - 1); }
        // A fraction may need more depth than a text glyph. Reserve its natural height
        // after baseline alignment rather than shrinking or clipping the formula image.
        UpdateFormulaLineHeight();
        FadeNewContent(pieces, oldVisible, createdFormulas, fade);
    }

    private void FadeNewContent(IReadOnlyList<NativeStreamingMarkdown.MathInlineSpec> pieces, string oldVisible,
        List<NativeFormulaView>? createdFormulas, INativeRevealFade? fade)
    {
        var newVisible = VisibleText;
        var common = NativeStreamingMarkdown.CommonPrefix(oldVisible, newVisible);
        // Earlier fade ranges index the old text: a rewrite cancels them instead of tinting wrong characters.
        if (common < oldVisible.Length)
        {
            NativeTextFade.Cancel(_text.TextHighlighters);
            return;
        }
        if (fade is null) return;
        var textColor = (Foreground as SolidColorBrush ?? NativeThemeBrushes.Text).Color;
        var offset = 0;
        for (var index = 0; index < pieces.Count; index++)
        {
            var piece = pieces[index];
            if (piece.IsMath) continue;
            var start = Math.Max(common, offset);
            var end = offset + piece.Text.Length;
            var link = index < _runs.Count ? _runs[index].Inline as Hyperlink : null;
            if (end > start) fade.Text(_text.TextHighlighters, start, end - start,
                piece.Kind == NativeStreamingMarkdown.InlineKind.Link ? NativeThemeBrushes.ReadableAccent.Color : textColor, link);
            offset = end;
        }
        if (createdFormulas is not null) foreach (var formula in createdFormulas) fade.Element(formula);
    }

    private void UpdateFormulaLineHeight()
    {
        var formulaHeight = _runs.Select(run => FormulaHeight(run.Inline)).DefaultIfEmpty().Max();
        var height = Math.Max(FontSize * 26 / 16, formulaHeight + FontSize * 0.2);
        if (Math.Abs(_text.LineHeight - height) > .1) _text.LineHeight = height;
    }

    private static double FormulaHeight(Inline inline) => inline switch
    {
        InlineUIContainer { Child: NativeFormulaView formula } => formula.RenderedHeight,
        Span span => span.Inlines.Select(FormulaHeight).DefaultIfEmpty().Max(),
        _ => 0
    };

    private static IEnumerable<NativeFormulaView> Formulas(Inline inline) => inline switch
    {
        InlineUIContainer { Child: NativeFormulaView formula } => [formula],
        Span span => span.Inlines.SelectMany(Formulas),
        _ => [],
    };
}
