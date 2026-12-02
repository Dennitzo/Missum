namespace Missum.Core.Research;

/// <summary>Status colors of the Lean web as CSS hex values.</summary>
public sealed record LeanNetStatusColors(string Verified, string Open, string Failed);

/// <summary>
/// Picks the status colors of the Lean web. Verified proofs use Missum's accent color as long as it stays
/// clearly apart from the warning colors (open, failed), from grey (unchecked) and from the background;
/// otherwise they turn green, so every status in the legend remains distinguishable.
/// </summary>
public static class LeanNetColors
{
    private const double OpenHue = 36, FailedHue = 343;
    private const double MinimumHueDistance = 40, MinimumSaturation = 0.28, MinimumContrast = 2.2;

    public static LeanNetStatusColors Choose(byte accentRed, byte accentGreen, byte accentBlue, byte backgroundRed, byte backgroundGreen, byte backgroundBlue, bool dark)
    {
        // Light backgrounds need darker warning colors to keep them readable.
        var open = dark ? "#F2A541" : "#B8740F";
        var failed = dark ? "#EF6B8F" : "#C93A64";
        var green = dark ? "#45C08E" : "#1E8A5C";
        var accent = $"#{accentRed:X2}{accentGreen:X2}{accentBlue:X2}";
        var (hue, saturation) = HueAndSaturation(accentRed, accentGreen, accentBlue);
        var contrast = Contrast(Luminance(accentRed, accentGreen, accentBlue), Luminance(backgroundRed, backgroundGreen, backgroundBlue));
        var usable = saturation >= MinimumSaturation && contrast >= MinimumContrast
            && HueDistance(hue, OpenHue) >= MinimumHueDistance && HueDistance(hue, FailedHue) >= MinimumHueDistance;
        return new LeanNetStatusColors(usable ? accent : green, open, failed);
    }

    internal static (double Hue, double Saturation) HueAndSaturation(byte red, byte green, byte blue)
    {
        double r = red / 255.0, g = green / 255.0, b = blue / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (delta < 1e-9) return (0, 0);
        var lightness = (max + min) / 2;
        var saturation = delta / (1 - Math.Abs(2 * lightness - 1));
        double hue = max == r ? 60 * (((g - b) / delta) % 6) : max == g ? 60 * ((b - r) / delta + 2) : 60 * ((r - g) / delta + 4);
        return ((hue + 360) % 360, saturation);
    }

    private static double HueDistance(double first, double second)
    {
        var distance = Math.Abs(first - second) % 360;
        return Math.Min(distance, 360 - distance);
    }

    private static double Luminance(byte red, byte green, byte blue)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(red) + 0.7152 * Channel(green) + 0.0722 * Channel(blue);
    }

    private static double Contrast(double first, double second) => (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
}
