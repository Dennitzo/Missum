using System.Text.RegularExpressions;

namespace Missum.App.Services;

/// <summary>
/// Finds the place in Publikation.md that a finding of the typeset document belongs to. The renderer reports findings in
/// document order with the index of the heading above and a piece of unchanged text; repeated text is told apart by that
/// chapter and by the order. Code never counts.
/// </summary>
internal sealed partial class PublicationSourceLocator
{
    private const int MinimumPiece = 4;
    private static readonly int[] ShorterRadii = [60, 30, 15, 8, 4];
    private readonly string _original;
    private readonly string _prose;
    private readonly List<int> _headings = [];
    private readonly bool _knowsHeadings;
    private int _last = -1;

    /// <param name="original">The manuscript.</param>
    /// <param name="headingCount">Headings the renderer found; with another number chapters are not used.</param>
    internal PublicationSourceLocator(string original, int headingCount)
    {
        _original = original;
        var prose = original.ToCharArray();
        foreach (var (start, end) in ScientificPublicationImages.CodeRanges(original))
            for (var index = start; index < Math.Min(end, prose.Length); index++)
                if (prose[index] is not ('\r' or '\n')) prose[index] = '\0';
        _prose = new string(prose);
        string? formulaEnd = null;
        var offset = 0;
        foreach (var line in _prose.Split('\n'))
        {
            var text = line.Trim();
            if (formulaEnd is not null) { if (text.Contains(formulaEnd, StringComparison.Ordinal)) formulaEnd = null; }
            else if (text.StartsWith("$$", StringComparison.Ordinal) || text.StartsWith("\\[", StringComparison.Ordinal))
            {
                var closing = text[0] == '$' ? "$$" : "\\]";
                if (!text[2..].Contains(closing, StringComparison.Ordinal)) formulaEnd = closing;
            }
            else if (HeadingLine().IsMatch(line)) _headings.Add(offset);
            offset += line.Length + 1;
        }
        _knowsHeadings = _headings.Count == headingCount;
    }

    /// <summary>The heading line, or null.</summary>
    internal (int Index, string Title)? Heading(int heading)
    {
        if (!_knowsHeadings || heading < 0 || heading >= _headings.Count) return null;
        var start = _headings[heading];
        var end = _original.IndexOf('\n', start);
        var line = _original[start..(end < 0 ? _original.Length : end)].TrimEnd();
        var title = line.TrimStart('#').Trim();
        return (start + line.Length - title.Length, title);
    }

    /// <summary>
    /// The index of the finding at <paramref name="needleOffset"/> within the text, or null. When the whole text does not
    /// stand in the manuscript, a shorter piece around the finding counts if it occurs once in the chapter.
    /// </summary>
    internal int? Find(int heading, string needle, int needleOffset)
    {
        if (needle.Length == 0) return null;
        var start = _knowsHeadings && heading >= 0 && heading < _headings.Count ? _headings[heading] : 0;
        var end = _knowsHeadings && heading + 1 < _headings.Count ? _headings[heading + 1] : _prose.Length;
        var index = Search(Math.Max(start, _last + 1 - needleOffset), end);
        if (index < 0) index = Search(start, end);
        if (index >= 0) return _last = index + needleOffset;
        foreach (var radius in ShorterRadii)
        {
            var from = Math.Max(0, needleOffset - radius);
            var piece = needle[from..Math.Min(needle.Length, needleOffset + radius)];
            // The manuscript with its code second: a finding may be code that was not recognised.
            foreach (var text in new[] { _prose, _original })
                if (Single(text, piece) is { } found) return _last = found + needleOffset - from;
        }
        return null;

        int? Single(string text, string piece)
        {
            if (piece.Trim().Length < MinimumPiece) return null;
            var first = text.IndexOf(piece, start, end - start, StringComparison.Ordinal);
            return first < 0 || text.IndexOf(piece, first + 1, end - first - 1, StringComparison.Ordinal) >= 0 ? null : first;
        }

        int Search(int from, int to) => from >= to ? -1 : _prose.IndexOf(needle, from, to - from, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^#{1,6}\s+\S")]
    private static partial Regex HeadingLine();
}
