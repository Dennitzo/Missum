using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Missum.App.Controls;

/// <summary>A native, accessible formula; its original LaTeX remains copyable.</summary>
public sealed class NativeFormulaView : Button, IDisposable
{
    private readonly string _source;
    internal string Source => _source;
    private readonly bool _display;
    private readonly double _fontSize;
    private readonly string? _renderLatex;
    private readonly bool? _darkHint;
    private bool? _renderedDark;
    private long _renderGeneration;
    private CancellationTokenSource? _renderCancellation;
    internal bool IsTypeset { get; private set; }
    internal bool IsRendering { get; private set; }
    internal double RenderedHeight { get; private set; }

    /// <summary>
    /// The conversation's theme, for formulas created outside the tree (a section realized while scrolling): the
    /// prepared bitmap is then taken in the constructor and the paragraph is laid out once at its final line height,
    /// instead of rendering for the wrong theme first and growing a frame later.
    /// </summary>
    internal static bool? ConversationDark { get; set; }
    internal double RenderedBaselineOffset { get; private set; }

    /// <param name="darkHint">The owner's theme while this view is not in the tree yet: a formula prepared ahead
    /// of a streaming reveal is then taken from the cache in the constructor instead of rendering empty first.</param>
    public NativeFormulaView(string source, bool display, double fontSize = 16, Uri? linkUri = null, string? renderLatex = null,
        bool? darkHint = null)
    {
        _source = source; _display = display; _fontSize = fontSize; _renderLatex = renderLatex; _darkHint = darkHint;
        Padding = new Thickness(0);
        MinWidth = 0; MinHeight = 0;
        FontSize = fontSize;
        FontFamily = new FontFamily("Segoe UI Variable Text");
        FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        Foreground = linkUri is null ? NativeThemeBrushes.Text : NativeThemeBrushes.ReadableAccent;
        BorderThickness = new Thickness(0);
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(this, "Formel: " + source);
        var copyLabel = renderLatex is null ? "LaTeX kopieren" : "Formeltext kopieren";
        var tooltip = linkUri is null ? copyLabel : "Link öffnen: " + linkUri + " · Rechtsklick: " + copyLabel;
        ToolTipService.SetToolTip(this, tooltip);
        async Task<bool> CopySourceAsync() => await NativeClipboard.WriteTextAsync(_source);
        var menu = new MenuFlyout();
        var copyItem = new MenuFlyoutItem { Text = copyLabel };
        copyItem.Click += async (_, _) => await CopySourceAsync();
        menu.Items.Add(copyItem); ContextFlyout = menu;
        Click += async (_, _) =>
        {
            if (linkUri is not null) { await Windows.System.Launcher.LaunchUriAsync(linkUri); return; }
            var copied = await CopySourceAsync();
            ToolTipService.SetToolTip(this, copied
                ? renderLatex is null ? "✓ LaTeX kopiert" : "✓ Formeltext kopiert"
                : NativeClipboard.UnavailableMessage);
            await Task.Delay(2000);
            ToolTipService.SetToolTip(this, tooltip);
        };
        Loaded += (_, _) => Render();
        ActualThemeChanged += (_, _) => Render();
        Unloaded += (_, _) => Dispose();
        Render();
    }

    /// <summary>The TeX that is typeset for a formula's original source text (shared with streaming preparation).</summary>
    internal static string LatexFor(string source, string? renderLatex)
    {
        if (renderLatex is not null) return renderLatex;
        var trim = source.Trim();
        var delimiter = (trim.StartsWith("$$", StringComparison.Ordinal) && trim.EndsWith("$$", StringComparison.Ordinal))
            || (trim.StartsWith(@"\(", StringComparison.Ordinal) && trim.EndsWith(@"\)", StringComparison.Ordinal))
            || (trim.StartsWith(@"\[", StringComparison.Ordinal) && trim.EndsWith(@"\]", StringComparison.Ordinal)) ? 2
            : trim.StartsWith('$') && trim.EndsWith('$') ? 1 : 0;
        return delimiter > 0 && trim.Length >= delimiter * 2 ? trim[delimiter..^delimiter] : trim;
    }

    private void Render()
    {
        var dark = IsLoaded ? ActualTheme != ElementTheme.Light : _darkHint ?? ConversationDark ?? ActualTheme != ElementTheme.Light;
        if (_renderedDark == dark) return;
        _renderedDark = dark;
        var latex = LatexFor(_source, _renderLatex);
        _renderCancellation?.Cancel();
        _renderCancellation?.Dispose();
        _renderCancellation = null;
        var generation = ++_renderGeneration;
        // A formula prepared ahead of the streaming reveal is ready now: no empty slot, no second layout pass.
        if (NativeMathRenderer.TryGetCached(latex, _display, _fontSize, dark, out var cached))
        {
            IsRendering = false;
            try { ApplyBitmap(cached); return; }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        _renderCancellation = new CancellationTokenSource();
        if (Content is null && NativeMathRenderer.TryGetMetrics(latex, _display, _fontSize, out var metrics))
        {
            // The formula was typeset or measured before: its slot takes the image's final size (and baseline), so the
            // paragraph is laid out once and does not grow when the image arrives.
            MinWidth = metrics.Width; MinHeight = metrics.Height;
            RenderedHeight = metrics.Height;
            RenderedBaselineOffset = metrics.BaselineOffset;
            Margin = _display ? new Thickness(0) : new Thickness(0, 0, 0, -metrics.Descent);
        }
        else
        {
            RenderedHeight = Math.Max(RenderedHeight, _fontSize + 4);
            // Preserve a native layout slot while the first bitmap is prepared.
            // RenderedHeight alone informs the paragraph baseline but does not
            // give a display-formula ScrollViewer a measurable child yet.
            if (Content is null) { MinWidth = _fontSize; MinHeight = _fontSize + 4; }
        }
        IsRendering = true;
        _ = RenderAsync(latex, dark, generation, _renderCancellation.Token);
    }

    private async Task RenderAsync(string latex, bool dark, long generation, CancellationToken cancellationToken)
    {
        NativeMathBitmap bitmap;
        try { bitmap = await NativeMathRenderer.RenderAsync(latex, _display, _fontSize, dark, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (generation != _renderGeneration || cancellationToken.IsCancellationRequested) return;
            IsRendering = false;
            try { ApplyBitmap(bitmap); }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                IsTypeset = false;
                Content = new TextBlock { Text = _source, TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true, FontSize = _fontSize };
            }
        });
    }

    public void Dispose()
    {
        _renderCancellation?.Cancel();
        _renderCancellation?.Dispose();
        _renderCancellation = null;
        _renderedDark = null;
        _renderGeneration++;
        IsRendering = false;
        GC.SuppressFinalize(this);
    }

    private void ApplyBitmap(NativeMathBitmap bitmap)
    {
        MinWidth = 0; MinHeight = 0;
        IsTypeset = bitmap.Error is null && bitmap.Png.Length > 0;
        RenderedHeight = bitmap.Height;
        RenderedBaselineOffset = bitmap.BaselineOffset;
        if (!IsTypeset)
        {
            Margin = new Thickness(0);
            Content = new TextBlock { Text = _source, TextWrapping = TextWrapping.Wrap, FontSize = _fontSize,
                FontFamily = FontFamily, IsTextSelectionEnabled = true };
            ToolTipService.SetToolTip(this, "Formel als LaTeX · " + bitmap.Error);
            return;
        }
        using var memory = new MemoryStream(bitmap.Png);
        using var stream = memory.AsRandomAccessStream();
        var source = new BitmapImage();
        source.SetSource(stream);
        Content = new Image { Source = source, Width = bitmap.Width, Height = bitmap.Height, Stretch = Stretch.Uniform };
        // WinUI treats a Button's entire desired height as its inline baseline. Remove the
        // formula's descent from that layout height so its actual TeX baseline meets the
        // surrounding text. The image keeps its natural height, including scripts/fractions.
        Margin = _display ? new Thickness(0) : new Thickness(0, 0, 0, -bitmap.Descent);
    }
}
