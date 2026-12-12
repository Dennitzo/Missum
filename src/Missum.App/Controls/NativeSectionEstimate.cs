namespace Missum.App.Controls;

/// <summary>
/// The height of a text section that was never laid out, from its source and the wrapping width: 16 px body text with a
/// 26 px line box, about 7.6 px per character. It is only a placeholder until the section is measured once; afterwards
/// <see cref="NativeBlockHeights"/> knows the real height. A stable, width-aware estimate keeps the space held for
/// unseen history close to the real one, so the correction when it is first measured stays small.
/// </summary>
internal static class NativeSectionEstimate
{
    private const double LineHeight = 26;
    private const double CharacterWidth = 7.6;

    internal static double Text(string source, double width)
    {
        if (string.IsNullOrEmpty(source)) return LineHeight;
        var perLine = Math.Max(24, width / CharacterWidth);
        double lines = 0;
        var paragraphs = 0;
        var code = false;
        var blank = true;
        foreach (var raw in source.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.StartsWith("```")) { code = !code; lines += 1.5; continue; }
            if (line.IsEmpty) { blank = true; continue; }
            if (blank) { paragraphs++; blank = false; }
            // Code does not wrap (it scrolls); headings are taller.
            lines += code ? 1 : Math.Max(1, Math.Ceiling(raw.Length / perLine)) * (line.StartsWith("#") ? 1.3 : 1);
        }
        return Math.Max(LineHeight, lines * LineHeight + Math.Max(0, paragraphs - 1) * 12);
    }
}
