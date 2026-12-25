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
    public static (int Width, int Height) Apply(string source, string target, ImageSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using var original = Upright(source);
        using var cropped = Crop(original, settings.Format);
        var (width, height) = settings.TargetSize(cropped.Width, cropped.Height);
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Die Bildfläche konnte nicht angelegt werden.");
        using (var paint = new SKPaint { IsAntialias = true })
        {
            if (settings.Filter is { } filter)
            {
                if (filter == "soft")
                    // Clamp: the borders blur into themselves, not into transparency.
                    paint.ImageFilter = SKImageFilter.CreateBlur(Math.Max(width, height) / 900f, Math.Max(width, height) / 900f, SKShaderTileMode.Clamp);
                else paint.ColorFilter = SKColorFilter.CreateColorMatrix(Matrix(filter));
            }
            using var image = SKImage.FromBitmap(cropped);
            surface.Canvas.Clear(SKColors.Transparent);
            // Shrinking averages all pixels (mipmaps); the cubic filter alone reads 4 × 4 of them and leaves jagged edges.
            var sampling = width < cropped.Width ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
                : new SKSamplingOptions(SKCubicResampler.Mitchell);
            surface.Canvas.DrawImage(image, new SKRect(0, 0, width, height), sampling, paint);
        }
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        data.SaveTo(output);
        return (width, height);
    }

    /// <summary>The image as people see it: a photo stored lying on its side is turned by its EXIF note.</summary>
    private static SKBitmap Upright(string source)
    {
        SKEncodedOrigin origin;
        using (var codec = SKCodec.Create(source)) origin = codec?.EncodedOrigin ?? SKEncodedOrigin.TopLeft;
        var stored = SKBitmap.Decode(source) ?? throw new InvalidDataException("Das Bild kann nicht gelesen werden.");
        var (degrees, mirrored) = origin switch
        {
            SKEncodedOrigin.TopRight => (0, true),
            SKEncodedOrigin.BottomRight => (180, false),
            SKEncodedOrigin.BottomLeft => (180, true),
            SKEncodedOrigin.LeftTop => (90, true),
            SKEncodedOrigin.RightTop => (90, false),
            SKEncodedOrigin.RightBottom => (270, true),
            SKEncodedOrigin.LeftBottom => (270, false),
            _ => (0, false),
        };
        if (degrees == 0 && !mirrored) return stored;
        using (stored)
        {
            var turned = degrees is 90 or 270 ? new SKBitmap(stored.Height, stored.Width) : new SKBitmap(stored.Width, stored.Height);
            using var canvas = new SKCanvas(turned);
            canvas.Clear(SKColors.Transparent);
            // Read from the last step to the first: centre the stored image, turn it, mirror it, move it into place.
            canvas.Translate(turned.Width / 2f, turned.Height / 2f);
            if (mirrored) canvas.Scale(-1, 1);
            canvas.RotateDegrees(degrees);
            canvas.DrawBitmap(stored, -stored.Width / 2f, -stored.Height / 2f);
            return turned;
        }
    }

    /// <summary>The largest centred area with the aspect ratio of <paramref name="format"/>.</summary>
    public static SKRectI CropArea(int width, int height, string? format)
    {
        var (cropWidth, cropHeight) = ImageSettings.CropSize(width, height, format);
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
