using CSharpMath.Atom;
using CSharpMath.SkiaSharp;
using SkiaSharp;
using System.Text;

namespace Missum.App.Controls;

/// <summary>A transparent, two-pixel-per-DIP formula image. Treat Png as read-only.</summary>
public sealed record NativeMathBitmap(byte[] Png, double Width, double Height, string? Error)
{
    /// <summary>Distance from the bitmap's top to the TeX baseline, in DIPs.</summary>
    public double BaselineOffset { get; init; }
    public double Descent => Math.Max(0, Height - BaselineOffset);
}

/// <summary>The size a typeset formula takes, whatever the theme: a view whose image is not ready reserves it.</summary>
public readonly record struct NativeMathMetrics(double Width, double Height, double BaselineOffset)
{
    public double Descent => Math.Max(0, Height - BaselineOffset);
}

/// <summary>Typesets LaTeX without a browser or a network dependency.</summary>
public static class NativeMathRenderer
{
    private const int MaximumFormulaLength = 8192;
    private const int MaximumNesting = 32;
    private const int MaximumPixelWidth = 8192;
    private const int MaximumPixelHeight = 4096;
    private const long MaximumPixelCount = 8 * 1024 * 1024;
    // Streaming prepares formulas ahead of the reveal: keep a long answer's formulas resident.
    private const int MaximumCacheEntries = 256;
    private const int MaximumCacheBytes = 24 * 1024 * 1024;
    private const float PixelScale = 2;
    // A one-DIP transparent guard preserves antialiasing without inflating inline spacing.
    private const float Padding = 1;
    private static readonly object Gate = new();
    private static readonly object RasterGate = new();
    private static readonly SemaphoreSlim RasterizationWorker = new(1, 1);
    private static readonly Dictionary<CacheKey, LinkedListNode<CacheItem>> Cache = [];
    private static readonly LinkedList<CacheItem> Recency = new();
    private static readonly Lazy<HashSet<string>> KnownCommands = new(() =>
        LaTeXSettings.Commands.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal));
    private static int _cachedBytes;
    // Sizes outlive the images (a few numbers per formula): a section realized again is laid out at its final size
    // even when its image left the image cache or was rendered for the other theme.
    private const int MaximumMetricsEntries = 8192;
    private static readonly Dictionary<MetricsKey, NativeMathMetrics> Metrics = [];
    private static readonly Dictionary<MetricsKey, Task> Measuring = [];

    private readonly record struct MetricsKey(string Latex, bool Display, double FontSize)
    {
        internal MetricsKey(CacheKey key) : this(key.Latex, key.Display, key.FontSize) { }
    }

    static NativeMathRenderer()
    {
        NativeBoxedMathPainter.RegisterCommands();
        NativeMathCompatibility.RegisterCommands();
    }

    public static async Task<NativeMathBitmap> RenderAsync(string latex, bool display, double fontSize = 16,
        bool dark = true, CancellationToken cancellationToken = default)
    {
        // Await admission without blocking ThreadPool threads on CSharpMath's
        // shared font lock. Recycling or a changed source cancels queued work.
        await RasterizationWorker.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Render(latex, display, fontSize, dark), cancellationToken).ConfigureAwait(false);
        }
        finally { RasterizationWorker.Release(); }
    }

    /// <summary>A finished image (typeset or failed) without rasterizing; false when it still has to be rendered.</summary>
    public static bool TryGetCached(string latex, bool display, double fontSize, bool dark, out NativeMathBitmap bitmap)
    {
        if (!TryCreateKey(latex, display, fontSize, dark, out var key, out var failure))
        {
            bitmap = failure!;
            return true;
        }
        return TryTakeCached(key, out bitmap);
    }

    private static readonly Dictionary<CacheKey, Task> Preparing = [];

    /// <summary>The final size of a formula that was typeset or measured before; false for an unknown or failing one.</summary>
    public static bool TryGetMetrics(string latex, bool display, double fontSize, out NativeMathMetrics metrics)
    {
        metrics = default;
        if (!TryCreateKey(latex, display, fontSize, true, out var key, out _)) return false;
        lock (Gate) return Metrics.TryGetValue(new MetricsKey(key), out metrics);
    }

    /// <summary>
    /// Measures a formula in the background without rasterizing it, so that a view created for it later (a section
    /// realized by scrolling or a jump) reserves its final size at once instead of growing when the image arrives.
    /// </summary>
    public static Task MeasureAsync(string latex, bool display, double fontSize)
    {
        if (!TryCreateKey(latex, display, fontSize, true, out var key, out _)) return Task.CompletedTask;
        var metricsKey = new MetricsKey(key);
        lock (Gate)
        {
            if (Metrics.ContainsKey(metricsKey)) return Task.CompletedTask;
            if (Measuring.TryGetValue(metricsKey, out var running)) return running;
            var task = MeasureCoreAsync(key, metricsKey);
            if (!task.IsCompleted) Measuring[metricsKey] = task;
            return task;
        }
    }

    private static async Task MeasureCoreAsync(CacheKey key, MetricsKey metricsKey)
    {
        try
        {
            await RasterizationWorker.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(() =>
                {
                    lock (RasterGate)
                    {
                        lock (Gate) if (Metrics.ContainsKey(metricsKey)) return;
                        if (Typeset(key, out _) is { } metrics) Remember(metricsKey, metrics);
                    }
                }).ConfigureAwait(false);
            }
            finally { RasterizationWorker.Release(); }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
        finally { lock (Gate) Measuring.Remove(metricsKey); }
    }

    private static void Remember(MetricsKey key, NativeMathMetrics metrics)
    {
        lock (Gate)
        {
            if (Metrics.Count >= MaximumMetricsEntries && !Metrics.ContainsKey(key)) Metrics.Clear();
            Metrics[key] = metrics;
        }
    }

    /// <summary>
    /// Typesets a formula in the background so that the view created later finds its image in the cache.
    /// Concurrent requests for the same formula share one rasterization.
    /// </summary>
    public static Task PrepareAsync(string latex, bool display, double fontSize, bool dark)
    {
        if (!TryCreateKey(latex, display, fontSize, dark, out var key, out _)) return Task.CompletedTask;
        lock (Gate)
        {
            if (Cache.ContainsKey(key)) return Task.CompletedTask;
            if (Preparing.TryGetValue(key, out var running)) return running;
            var task = PrepareCoreAsync(latex, display, fontSize, dark, key);
            if (!task.IsCompleted) Preparing[key] = task;
            return task;
        }
    }

    private static async Task PrepareCoreAsync(string latex, bool display, double fontSize, bool dark, CacheKey key)
    {
        try { await RenderAsync(latex, display, fontSize, dark).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { lock (Gate) Preparing.Remove(key); }
    }

    private static bool TryCreateKey(string latex, bool display, double fontSize, bool dark, out CacheKey key, out NativeMathBitmap? failure)
    {
        key = default;
        failure = null;
        if (string.IsNullOrWhiteSpace(latex)) { failure = Failure("Die Formel ist leer."); return false; }
        if (latex.Length > MaximumFormulaLength) { failure = Failure("Die Formel ist zu lang für die Vorschau."); return false; }
        latex = NormalizeEscapedLatex(latex);
        latex = NormalizeSizedDelimiters(latex);
        if (ExceedsNestingLimit(latex)) { failure = Failure("Die Formel ist zu tief verschachtelt für die Vorschau."); return false; }
        if (!double.IsFinite(fontSize) || fontSize is < 8 or > 64)
        {
            failure = Failure("Die Schriftgröße der Formel liegt außerhalb des unterstützten Bereichs.");
            return false;
        }
        key = new CacheKey(latex, display, fontSize, dark);
        return true;
    }

    public static NativeMathBitmap Render(string latex, bool display, double fontSize = 16, bool dark = true)
    {
        if (!TryCreateKey(latex, display, fontSize, dark, out var key, out var failure)) return failure!;
        if (TryTakeCached(key, out var cached)) return cached;
        // CSharpMath shares font/typeface caches: serialize rasterization. The cache has its own short
        // lock, so a UI-thread lookup never waits for a formula that is being typeset.
        lock (RasterGate)
        {
            if (TryTakeCached(key, out cached)) return cached;
            var image = RenderCore(key);
            if (image.Error is null) Remember(new MetricsKey(key), new(image.Width, image.Height, image.BaselineOffset));
            lock (Gate)
            {
                var node = Recency.AddFirst(new CacheItem(key, image));
                Cache.Add(key, node);
                _cachedBytes += image.Png.Length;
                while (Cache.Count > MaximumCacheEntries || _cachedBytes > MaximumCacheBytes)
                {
                    var oldest = Recency.Last!;
                    _cachedBytes -= oldest.Value.Image.Png.Length;
                    Cache.Remove(oldest.Value.Key);
                    Recency.RemoveLast();
                }
            }
            return image;
        }
    }

    private static bool TryTakeCached(CacheKey key, out NativeMathBitmap image)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached))
            {
                Recency.Remove(cached);
                Recency.AddFirst(cached);
                image = cached.Value.Image;
                return true;
            }
        }
        image = null!;
        return false;
    }

    /// <summary>Lays a formula out (no image): its size, or null with the reason it cannot be shown. Under RasterGate.</summary>
    private static NativeMathMetrics? Typeset(CacheKey key, out string? failure, Action<NativeBoxedMathPainter, System.Drawing.RectangleF, double, double>? draw = null)
    {
        failure = null;
        var painter = new NativeBoxedMathPainter
        {
            FontSize = (float)key.FontSize,
            LineStyle = key.Display ? LineStyle.Display : LineStyle.Text,
            TextColor = key.Dark ? new SKColor(242, 242, 246) : new SKColor(32, 32, 36),
            DisplayErrorInline = false,
            AntiAlias = true,
            LaTeX = NormalizeCommandBoundaries(key.Latex)
        };
        if (!string.IsNullOrWhiteSpace(painter.ErrorMessage))
        {
            failure = "Formel konnte nicht dargestellt werden: " + ShortError(painter.ErrorMessage);
            return null;
        }
        var bounds = painter.Measure();
        var width = Math.Ceiling((bounds.Width + Padding * 2) * PixelScale);
        var height = Math.Ceiling((bounds.Height + Padding * 2) * PixelScale);
        if (!double.IsFinite(width) || !double.IsFinite(height) || bounds.Width <= 0 || bounds.Height <= 0)
        {
            failure = "Die Formel enthält keinen darstellbaren Inhalt.";
            return null;
        }
        if (width > MaximumPixelWidth || height > MaximumPixelHeight || width * height > MaximumPixelCount)
        {
            failure = "Die Formel ist zu groß für die Vorschau.";
            return null;
        }
        draw?.Invoke(painter, bounds, width, height);
        return new NativeMathMetrics(width / PixelScale, height / PixelScale, Padding - bounds.Top);
    }

    private static NativeMathBitmap RenderCore(CacheKey key)
    {
        try
        {
            NativeMathBitmap? image = null;
            Typeset(key, out var failure, (painter, bounds, width, height) => image = Rasterize(painter, bounds, width, height));
            return image ?? Failure(failure ?? "Die Formelvorschau konnte nicht erstellt werden.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A malformed or unsupported expression must never break the surrounding conversation.
            return Failure("Formel konnte nicht dargestellt werden: " + ShortError(exception.Message));
        }
    }

    private static NativeMathBitmap Rasterize(NativeBoxedMathPainter painter, System.Drawing.RectangleF bounds, double width, double height)
    {
        using var surface = SKSurface.Create(new SKImageInfo((int)width, (int)height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null) return Failure("Die Formelvorschau konnte nicht erstellt werden.");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(PixelScale);
        // Measure reports a negative top because Draw(x, y) takes a baseline position.
        painter.Draw(canvas, Padding - bounds.Left, Padding - bounds.Top);
        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded is null) return Failure("Die Formelvorschau konnte nicht gespeichert werden.");
        return new NativeMathBitmap(encoded.ToArray(), width / PixelScale, height / PixelScale, null)
        {
            BaselineOffset = Padding - bounds.Top
        };
    }

    private static bool ExceedsNestingLimit(string latex)
    {
        var depth = 0;
        for (var index = 0; index < latex.Length; index++)
        {
            if (latex[index] == '\\')
            {
                if (index + 1 < latex.Length && latex[index + 1] is '{' or '}' or '\\') index++;
                continue;
            }
            if (latex[index] == '{' && ++depth > MaximumNesting) return true;
            if (latex[index] == '}' && depth > 0) depth--;
        }
        return false;
    }

    internal static string NormalizeEscapedLatex(string latex)
    {
        // Undo at most three JSON-escape layers, stopping as soon as genuine
        // TeX control words occur. Aligned/matrix row separators stay distinct.
        for (var layer = 0; layer < 3; layer++)
        {
            var normalized = NormalizeEscapedLatexLayer(latex);
            if (normalized == latex) break;
            latex = normalized;
        }
        return latex;
    }

    private static string NormalizeEscapedLatexLayer(string latex)
    {
        // Some model replies retain JSON escaping. Decode only when all commands have
        // doubled slashes; genuine aligned/matrix row breaks must remain untouched.
        var escapedCommands = false;
        for (var index = 0; index < latex.Length; index++)
        {
            if (latex[index] != '\\') continue;
            var start = index;
            while (index < latex.Length && latex[index] == '\\') index++;
            var slashes = index - start;
            if (index >= latex.Length || !char.IsAsciiLetter(latex[index])) continue;
            if (slashes % 2 == 1) return latex;
            if (slashes >= 2 && index + 1 < latex.Length && char.IsAsciiLetter(latex[index + 1])) escapedCommands = true;
        }
        if (!escapedCommands) return latex;

        var normalized = new StringBuilder(latex.Length);
        for (var index = 0; index < latex.Length; index++)
        {
            if (latex[index] != '\\')
            {
                normalized.Append(latex[index]);
                continue;
            }
            var start = index;
            while (index < latex.Length && latex[index] == '\\') index++;
            var slashes = index - start;
            var commandFollows = index < latex.Length &&
                (char.IsAsciiLetter(latex[index]) || latex[index] is ',' or ';' or '!' or ':' or '{' or '}');
            normalized.Append('\\', slashes >= 4 && slashes % 2 == 0 ? slashes / 2 : slashes == 2 && commandFollows ? 1 : slashes);
            index--;
        }
        return normalized.ToString();
    }

    private static string NormalizeSizedDelimiters(string latex)
    {
        // CSharpMath lacks TeX's explicit big/Big delimiter sizing. Remove only
        // those unsupported visual prefixes before a real delimiter; retain
        // every delimiter and mathematical token. The original source remains
        // available for selection/copy in NativeFormulaView.
        var result = new StringBuilder(latex.Length);
        for (var index = 0; index < latex.Length;)
        {
            if (latex[index] != '\\') { result.Append(latex[index++]); continue; }
            var start = index++;
            if (index >= latex.Length || !char.IsAsciiLetter(latex[index]))
            {
                result.Append(latex[start]);
                if (index < latex.Length) result.Append(latex[index++]);
                continue;
            }
            while (index < latex.Length && char.IsAsciiLetter(latex[index])) index++;
            var command = latex[(start + 1)..index];
            var size = command.EndsWith('l') || command.EndsWith('r') || command.EndsWith('m') ? command[..^1] : command;
            if (size is not ("big" or "Big" or "bigg" or "Bigg") || KnownCommands.Value.Contains("\\" + command))
            { result.Append(latex.AsSpan(start, index - start)); continue; }
            var next = index;
            while (next < latex.Length && char.IsWhiteSpace(latex[next])) next++;
            var delimiter = next < latex.Length && "()[]|.<>/".Contains(latex[next]);
            if (!delimiter && next < latex.Length && latex[next] == '\\')
            {
                var end = next + 1;
                while (end < latex.Length && char.IsAsciiLetter(latex[end])) end++;
                if (end == next + 1 && end < latex.Length) end++;
                delimiter = latex[next..end] is "\\{" or "\\}" or "\\|" or "\\langle" or "\\rangle"
                    or "\\lbrace" or "\\rbrace" or "\\lvert" or "\\rvert" or "\\lVert" or "\\rVert"
                    or "\\vert" or "\\Vert" or "\\backslash" or "\\lfloor" or "\\rfloor" or "\\lceil" or "\\rceil";
            }
            if (!delimiter) result.Append(latex.AsSpan(start, index - start));
        }
        return result.ToString();
    }

    private static string NormalizeCommandBoundaries(string latex)
    {
        // CSharpMath's command scanner also consumes =, * and ' after a control word.
        // TeX treats these as following tokens (e.g. \alpha=1 and \beta'). An ignored
        // command-terminating space preserves their meaning without rewriting text
        // or changing any genuinely registered suffixed command.
        var normalized = new StringBuilder(latex.Length);
        for (var index = 0; index < latex.Length; index++)
        {
            if (latex[index] != '\\' || index + 1 >= latex.Length)
            {
                normalized.Append(latex[index]);
                continue;
            }

            var start = index;
            normalized.Append(latex[index++]);
            if (!char.IsAsciiLetter(latex[index]) && latex[index] != '@')
            {
                normalized.Append(latex[index]);
                continue;
            }
            while (index < latex.Length && (char.IsAsciiLetter(latex[index]) || latex[index] == '@'))
                normalized.Append(latex[index++]);
            if (latex.AsSpan(start, index - start).SequenceEqual(@"\begin")
                && NativeMathCompatibility.IsAlignedEnvironment(latex.AsSpan(index)))
            {
                normalized.Length -= index - start;
                normalized.Append(NativeMathCompatibility.AlignedCommand);
            }
            if (index < latex.Length && latex[index] is '=' or '*' or '\'')
            {
                var command = latex[start..index];
                if (KnownCommands.Value.Contains(command) && !KnownCommands.Value.Contains(command + latex[index]))
                    normalized.Append(' ');
            }
            index--;
        }
        return normalized.ToString();
    }

    private static string ShortError(string value)
    {
        var line = value.Split(['\r', '\n'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Unbekannter Fehler.";
        return line.Length <= 180 ? line : line[..180] + "…";
    }

    private static NativeMathBitmap Failure(string message) => new([], 0, 0, message);
    private readonly record struct CacheKey(string Latex, bool Display, double FontSize, bool Dark);
    private sealed record CacheItem(CacheKey Key, NativeMathBitmap Image);
}
