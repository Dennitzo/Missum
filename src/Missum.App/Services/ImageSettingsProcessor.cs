using Missum.Ai.Contracts;
using SkiaSharp;

namespace Missum.App.Services;

/// <summary>
/// Applies the "Bild erstellen" settings to an image file: Format crops to the aspect ratio around the centre,
/// Auflösung scales the longest edge, Upscale enlarges by 2× or 4× (high-quality cubic resampling, the longest edge
/// at most 8192 px) and Filter recolours or softens. The result is always written as a new PNG.
/// </summary>
internal static class ImageSettingsProcessor
{
    public const int MaximumEdge = 8192;

    public static (int Width, int Height) Apply(string source, string target, ImageSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using var original = SKBitmap.Decode(source) ?? throw new InvalidDataException("Das Bild kann nicht gelesen werden.");
        using var cropped = Crop(original, settings.Format);
        var (width, height) = TargetSize(cropped.Width, cropped.Height, settings);
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Die Bildfläche konnte nicht angelegt werden.");
        using (var paint = new SKPaint { IsAntialias = true })
        {
            if (settings.Filter is { } filter)
            {
                if (filter == "soft")
                    paint.ImageFilter = SKImageFilter.CreateBlur(Math.Max(width, height) / 900f, Math.Max(width, height) / 900f);
                else paint.ColorFilter = SKColorFilter.CreateColorMatrix(Matrix(filter));
            }
            using var image = SKImage.FromBitmap(cropped);
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
        }
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        data.SaveTo(output);
        return (width, height);
    }

    /// <summary>The size after Auflösung and Upscale: Auflösung sets the longest edge, Upscale multiplies it.</summary>
    public static (int Width, int Height) TargetSize(int width, int height, ImageSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        double scale = 1;
        if (settings.Resolution is { } resolution) scale = resolution / (double)Math.Max(width, height);
        if (settings.Upscale is { } upscale) scale *= upscale;
        var longest = Math.Max(width, height) * scale;
        if (longest > MaximumEdge) scale *= MaximumEdge / longest;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>The largest centred area with the aspect ratio of <paramref name="format"/>.</summary>
    public static SKRectI CropArea(int width, int height, string? format)
    {
        if (format is null) return new SKRectI(0, 0, width, height);
        var ratio = ImageSettings.Ratio(format);
        var (cropWidth, cropHeight) = width / (double)height > ratio
            ? ((int)Math.Round(height * ratio), height)
            : (width, (int)Math.Round(width / ratio));
        var left = (width - cropWidth) / 2;
        var top = (height - cropHeight) / 2;
        return new SKRectI(left, top, left + cropWidth, top + cropHeight);
    }

    private static SKBitmap Crop(SKBitmap source, string? format)
    {
        var area = CropArea(source.Width, source.Height, format);
        var result = new SKBitmap(area.Width, area.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (!source.ExtractSubset(result, area))
        {
            using var canvas = new SKCanvas(result);
            canvas.DrawBitmap(source, area, new SKRect(0, 0, area.Width, area.Height));
        }
        return result;
    }

    private static float[] Matrix(string filter) => filter switch
    {
        "grayscale" =>
        [
            0.2126f, 0.7152f, 0.0722f, 0, 0,
            0.2126f, 0.7152f, 0.0722f, 0, 0,
            0.2126f, 0.7152f, 0.0722f, 0, 0,
            0, 0, 0, 1, 0,
        ],
        "sepia" =>
        [
            0.393f, 0.769f, 0.189f, 0, 0,
            0.349f, 0.686f, 0.168f, 0, 0,
            0.272f, 0.534f, 0.131f, 0, 0,
            0, 0, 0, 1, 0,
        ],
        "warm" =>
        [
            1.08f, 0, 0, 0, 0.02f,
            0, 1.02f, 0, 0, 0.01f,
            0, 0, 0.88f, 0, 0,
            0, 0, 0, 1, 0,
        ],
        "cool" =>
        [
            0.9f, 0, 0, 0, 0,
            0, 1.0f, 0, 0, 0.01f,
            0, 0, 1.1f, 0, 0.03f,
            0, 0, 0, 1, 0,
        ],
        // More contrast around the middle grey: 1.25 × (c − 0.5) + 0.5.
        _ =>
        [
            1.25f, 0, 0, 0, -0.125f,
            0, 1.25f, 0, 0, -0.125f,
            0, 0, 1.25f, 0, -0.125f,
            0, 0, 0, 1, 0,
        ],
    };
}
