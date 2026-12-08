using System.Text.RegularExpressions;

namespace Missum.App.Controls;

/// <summary>A formula that is complete in the received text; it is typeset before the reveal reaches it.</summary>
internal readonly record struct NativeRevealFormula(int Start, int End, string Text, bool Display, string? RenderLatex);

/// <summary>Inside (ContentStart, ContentEnd] a cut closes the construct with <see cref="Closer"/>.</summary>
internal readonly record struct NativeRevealClosable(int ContentStart, int ContentEnd, string Closer);

/// <summary>
/// Where a streamed answer may be cut for display, and how much reading time each part is worth.
/// Cuts sit at word ends. Inside bold text, code spans and link labels a cut closes the construct
/// ("**half**"), so a long bold phrase still appears word by word. Formulas, table headers and fence lines
/// stay whole. Markup carries no reading weight and a formula weighs about as much as the symbols it shows,
/// so a reveal at a constant weight per second reads at one steady pace whatever the source looks like.
/// </summary>
internal sealed class NativeRevealPlan
{
    /// <summary>
    /// A heavier unit (a formula, a table header, a long word) appears once the playhead has passed this much of
    /// its weight; the rest of its reading time follows while it fades in. So every unit appears on the beat.
    /// </summary>
    internal const double MaximumLeadWeight = 8;
    private readonly int[] _cuts;
    private readonly double[] _weights;
    private readonly double[] _thresholds;
    private readonly float[] _prefix;
    private readonly NativeRevealClosable[] _closables;

    internal NativeRevealPlan(string text, int[] cuts, double[] weights, float[] prefix, NativeRevealClosable[] closables,
        double receivedWeight, IReadOnlyList<NativeRevealFormula> formulas, double releaseAfterQuietMs)
    {
        Text = text;
        _prefix = prefix;
        _cuts = cuts;
        _weights = weights;
        _closables = closables;
        ReceivedWeight = receivedWeight;
        Formulas = formulas;
        ReleaseAfterQuietMs = releaseAfterQuietMs;
        Ceiling = cuts.Length == 0 ? 0 : cuts[^1];
        CeilingWeight = weights.Length == 0 ? 0 : weights[^1];
        _thresholds = new double[weights.Length];
        for (var index = 0; index < weights.Length; index++)
            _thresholds[index] = Math.Min(weights[index], (index == 0 ? 0 : weights[index - 1]) + MaximumLeadWeight);
    }

    internal string Text { get; }

    /// <summary>The furthest position the reveal may currently reach (the last cut).</summary>
    internal int Ceiling { get; }

    /// <summary>Reading weight up to <see cref="Ceiling"/>.</summary>
    internal double CeilingWeight { get; }

    /// <summary>Reading weight of the whole received text, including parts that are still held.</summary>
    internal double ReceivedWeight { get; }

    internal IReadOnlyList<NativeRevealFormula> Formulas { get; }

    /// <summary>Quiet time (ms since the last text change) after which a current hold is released; ∞ without holds.</summary>
    internal double ReleaseAfterQuietMs { get; }

    internal int CutCount => _cuts.Length;

    /// <summary>The largest cut at or before <paramref name="position"/> (0 is always safe).</summary>
    internal int SafeCut(int position)
    {
        var index = IndexAtOrBefore(position);
        return index < 0 ? 0 : _cuts[index];
    }

    /// <summary>Reading weight of everything before <paramref name="position"/>.</summary>
    internal double WeightAt(int position) => _prefix[Math.Clamp(position, 0, _prefix.Length - 1)];

    /// <summary>The playhead weight at which the cut at or before <paramref name="position"/> appears.</summary>
    internal double ThresholdAt(int position)
    {
        var index = IndexAtOrBefore(position);
        return index < 0 ? 0 : _thresholds[index];
    }

    /// <summary>The first cut after <paramref name="position"/>, or -1.</summary>
    internal int NextCut(int position)
    {
        var index = IndexAtOrBefore(position) + 1;
        return index < _cuts.Length ? _cuts[index] : -1;
    }

    /// <summary>The furthest cut that a playhead at <paramref name="weight"/> has reached.</summary>
    internal int CutForWeight(double weight)
    {
        var low = 0;
        var high = _thresholds.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (_thresholds[middle] <= weight + 1e-9) { found = middle; low = middle + 1; }
            else high = middle - 1;
        }
        return found < 0 ? 0 : _cuts[found];
    }

    /// <summary>What a cut must append so the shown prefix renders like the finished text ("**", "`" or "](url)").</summary>
    internal string CloserAt(int position)
    {
        var low = 0;
        var high = _closables.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var closable = _closables[middle];
            if (position <= closable.ContentStart) high = middle - 1;
            else if (position > closable.ContentEnd) low = middle + 1;
            else return closable.Closer;
        }
        return string.Empty;
    }

    /// <summary>The text to display for a cut: its prefix plus the closer of a construct it ends inside.</summary>
    internal string DisplayText(int cut)
    {
        cut = Math.Clamp(cut, 0, Text.Length);
        var closer = CloserAt(cut);
        if (closer.Length == 0) return cut == Text.Length ? Text : Text[..cut];
        return string.Concat(Text.AsSpan(0, cut), closer);
    }

    private int IndexAtOrBefore(int position)
    {
        var low = 0;
        var high = _cuts.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (_cuts[middle] <= position) { found = middle; low = middle + 1; }
            else high = middle - 1;
        }
        return found;
    }
}

/// <summary>Markdown-aware cut rules and reading weights for paced streaming, consistent with the native renderer.</summary>
internal static partial class NativeRevealSyntax
{
    internal const double WordHoldMs = 600;
    internal const double MarkerHoldMs = 500;
    internal const double TableHoldMs = 800;
    internal const double InlineHoldMs = 1200;
    internal const double DisplayHoldMs = 3000;
    internal const int InlineHoldCharacters = 200;
    internal const int DisplayHoldCharacters = 4000;
    internal const int TableRowHoldCharacters = 600;
    /// <summary>A formula reads like the symbols it shows, but never stalls the pace for longer than this many characters.</summary>
    internal const int InlineFormulaMaximumWeight = 12;
    internal const int DisplayFormulaMaximumWeight = 24;
    /// <summary>Words longer than this (URLs, scripts without spaces) may be cut inside, every <see cref="LongWordStep"/> characters.</summary>
    private const int LongWord = 24;
    private const int LongWordStep = 12;
    private static readonly System.Buffers.SearchValues<char> LabelMarkup = System.Buffers.SearchValues.Create("`*$[\\");
    private static readonly System.Buffers.SearchValues<char> MarkupCharacters = System.Buffers.SearchValues.Create(@"$*`[]|\<");

    /// <param name="live">While the model still writes, unfinished constructs at the end are held back.</param>
    /// <param name="quietMs">Time since the received text last changed; long pauses release the holds.</param>
    internal static NativeRevealPlan Analyze(string text, bool live, double quietMs)
    {
        ArgumentNullException.ThrowIfNull(text);
        var length = text.Length;
        var blocked = new bool[length + 1];
        var silent = new bool[length];
        var closables = new List<NativeRevealClosable>();
        var formulas = new List<NativeRevealFormula>();
        var formulaWeights = new List<(int End, int Weight)>();
        var ceiling = length;
        var release = double.PositiveInfinity;

        void Hold(int position, double thresholdMs)
        {
            if (!live || position >= length || quietMs >= thresholdMs) return;
            ceiling = Math.Min(ceiling, position);
            release = Math.Min(release, thresholdMs);
        }

        // No cut strictly inside [start, end).
        void Atomic(int start, int end)
        {
            for (var position = Math.Max(0, start + 1); position < Math.Min(end, length + 1); position++) blocked[position] = true;
        }

        void Silent(int start, int end)
        {
            for (var index = Math.Max(0, start); index < Math.Min(end, length); index++) silent[index] = true;
        }

        var offset = 0;
        foreach (var segment in NativeMathSyntax.SplitForRendering(text))
        {
            if (segment.IsMath)
            {
                var end = offset + segment.Text.Length;
                Atomic(offset, end);
                Silent(offset, end);
                formulas.Add(new(offset, end, segment.Text, segment.Display, segment.RenderLatex));
                formulaWeights.Add((end, FormulaWeight(segment.Text, segment.Display)));
            }
            offset += segment.Text.Length;
        }

        bool OverlapsFormula(int start, int end)
        {
            foreach (var formula in formulas)
            {
                if (formula.Start >= end) break;
                if (formula.End > start && (start > formula.Start || end < formula.End)) return true;
            }
            return false;
        }

        var openMath = NativeMathSyntax.FindOpenDelimiter(text);
        var fence = '\0';
        var fenceLength = 0;
        var previousTable = false;
        var lines = Lines(text);
        for (var index = 0; index < lines.Count; index++)
        {
            var (start, end, complete) = lines[index];
            var line = text.AsSpan(start, end - start);
            if (fence != '\0')
            {
                if (IsFenceClose(line, fence, fenceLength)) { fence = '\0'; Silent(start, end); continue; }
                // A half-typed closing fence would briefly appear as code text.
                if (!complete && line.TrimStart(' ').Length > 0 && line.TrimStart(' ')[0] == fence
                    && line.Trim().ToString().All(character => character == fence)) Hold(start, MarkerHoldMs);
                continue;
            }
            if (IsFenceOpen(line, out var marker, out var run))
            {
                if (!complete) Hold(start, MarkerHoldMs);
                else { Atomic(start, end); Silent(start, end); }
                fence = marker;
                fenceLength = run;
                previousTable = false;
                continue;
            }
            if (!complete && PartialFencePattern().IsMatch(line.ToString())) { Hold(start, MarkerHoldMs); continue; }
            if (line.Trim() is "<!-- MISSUM_PUBLICATION_BEGIN -->" or "<!-- MISSUM_PUBLICATION_END -->") { Silent(start, end); continue; }

            var trimmed = line.TrimStart(" \t");
            if (trimmed.Length > 0 && trimmed[0] == '|')
            {
                if (!previousTable)
                {
                    previousTable = true;
                    if (!complete)
                    {
                        // Possibly a header: it renders as prose until its delimiter row arrives.
                        if (line.Length <= TableRowHoldCharacters) Hold(start, TableHoldMs);
                        continue;
                    }
                    var next = index + 1;
                    while (next < lines.Count && lines[next].Complete && IsBlank(text, lines[next])) next++;
                    if (next >= lines.Count || !lines[next].Complete) Hold(start, TableHoldMs);
                    else if (IsDelimiterRow(text.AsSpan(lines[next].Start, lines[next].End - lines[next].Start)))
                    {
                        // Header and delimiter appear together; the header's words count, its pipes do not.
                        Atomic(start, lines[next].End);
                        SilentPipes(text, start, end, silent);
                        Silent(end, lines[next].End);
                    }
                    continue;
                }
                // A body row appears cell by cell: the renderer fills a short last row with empty cells.
                SilentPipes(text, start, end, silent);
            }
            else if (trimmed.Length > 0) previousTable = false;
            if (!complete && line.Length > 0 && IsMarkerOnly(line)) Hold(start, MarkerHoldMs);

            var source = line.ToString();
            var markerMatch = LineMarkerPattern().Match(source);
            if (markerMatch.Length > 0) Silent(start, start + markerMatch.Length);
            var lastMatchEnd = 0;
            foreach (Match match in InlinePattern().Matches(source))
            {
                var matchStart = start + match.Index;
                var matchEnd = matchStart + match.Length;
                lastMatchEnd = match.Index + match.Length;
                if (OverlapsFormula(matchStart, matchEnd)) continue;
                var bold = match.Groups["bold"];
                var code = match.Groups["code"];
                var label = match.Groups["label"];
                var content = bold.Success ? bold : code.Success ? code : label;
                var contentStart = start + content.Index;
                var contentEnd = contentStart + content.Length;
                Silent(matchStart, contentStart);
                Silent(contentEnd, matchEnd);
                var nested = bold.Success ? content.Value.AsSpan().IndexOfAny('`', '[') >= 0
                    : label.Success && content.Value.AsSpan().IndexOfAny('`', '*') >= 0;
                if (nested) { Atomic(matchStart, matchEnd); continue; }
                Atomic(matchStart, contentStart + 1);
                Atomic(contentEnd, matchEnd);
                closables.Add(new(contentStart, contentEnd,
                    bold.Success ? "**" : code.Success ? "`" : "](" + match.Groups["uri"].Value + ")"));
            }
            // A finished text that ends inside a construct renders it literally; only a live stream closes it provisionally.
            if (complete || !live) continue;
            var (open, openKind, openCount) = OpenInline(source, lastMatchEnd);
            if (open < 0 || length - (start + open) > InlineHoldCharacters) continue;
            // Inside a formula that is still open, brackets and stars are TeX, not Markdown.
            if (openMath >= 0 && start + open > openMath) { Hold(start + open, InlineHoldMs); continue; }
            if (openKind == InlineOpen.Link)
            {
                // A link label streams word by word as a link whose address is still pending, once it is clearly
                // a link: several words before its ']', or its address has begun. A citation like "[1]" stays held.
                var close = source.IndexOf(']', open + 1);
                var labelEnd = close < 0 ? source.Length : close;
                var label = source.AsSpan(open + 1, labelEnd - open - 1);
                var addressStarted = close >= 0 && close + 1 < source.Length && source[close + 1] == '(';
                if (openCount == 1 && !label.IsWhiteSpace() && label.IndexOfAny(LabelMarkup) < 0
                    && (addressStarted || close < 0 && label.Trim().Contains(' ')))
                {
                    Atomic(start + open, start + open + 2);
                    Silent(start + open, start + open + 1);
                    if (close >= 0) { Atomic(start + close, length + 1); Silent(start + close, length); }
                    closables.Add(new(start + open + 1, start + labelEnd, "](" + NativeStreamingMarkdown.PendingLinkAddress + ")"));
                }
                else Hold(start + open, InlineHoldMs);
                continue;
            }
            var markerLength = openKind == InlineOpen.Bold ? 2 : 1;
            var contentFrom = start + open + markerLength;
            // A left-flanking '**' or '`' at the end of the stream is closed provisionally, so the phrase streams word by word.
            if (openCount == 1 && contentFrom < length && !char.IsWhiteSpace(text[contentFrom]))
            {
                Atomic(start + open, contentFrom + 1);
                Silent(start + open, contentFrom);
                closables.Add(new(contentFrom, length, openKind == InlineOpen.Bold ? "**" : "`"));
            }
            else Hold(start + open, InlineHoldMs);
        }

        if (openMath >= 0)
        {
            var display = text.AsSpan(openMath).StartsWith("$$", StringComparison.Ordinal)
                || text.AsSpan(openMath).StartsWith(@"\[", StringComparison.Ordinal);
            if (length - openMath <= (display ? DisplayHoldCharacters : InlineHoldCharacters))
                Hold(openMath, display ? DisplayHoldMs : InlineHoldMs);
        }

        if (length > 0 && !char.IsWhiteSpace(text[^1]))
        {
            var word = WordStart(text, length);
            // A provisional link label may end inside the last word ("Doku](https://exa"): its end is safe.
            foreach (var closable in closables)
                if (closable.ContentEnd > word && closable.ContentEnd < length && closable.ContentStart < closable.ContentEnd)
                    word = closable.ContentEnd;
            // A word that may still become markup ("$5" or "$x", "**", "`") waits as long as an open formula.
            if (word < length) Hold(word, text.AsSpan(word).IndexOfAny(MarkupCharacters) >= 0 ? InlineHoldMs : WordHoldMs);
        }

        closables.Sort(static (first, second) => first.ContentStart.CompareTo(second.ContentStart));
        return Sweep(text, live, ceiling, blocked, silent, closables, formulas, formulaWeights, release);
    }

    /// <summary>Collects every cut up to the ceiling with the reading weight before it.</summary>
    private static NativeRevealPlan Sweep(string text, bool live, int ceiling, bool[] blocked, bool[] silent,
        List<NativeRevealClosable> closables, List<NativeRevealFormula> formulas, List<(int End, int Weight)> formulaWeights, double release)
    {
        var length = text.Length;
        var cuts = new List<int>(Math.Min(4096, length / 4 + 4));
        var weights = new List<double>(cuts.Capacity);
        var prefix = new float[length + 1];
        var weight = 0d;
        var formula = 0;
        var lineStart = 0;
        var tableRow = IsTableLine(text, 0);
        var rowHasContent = false;
        var runStart = 0;
        var closable = 0;
        for (var position = 1; position <= length; position++)
        {
            var character = text[position - 1];
            var whitespace = char.IsWhiteSpace(character);
            if (!silent[position - 1])
            {
                if (whitespace) { if (position == 1 || !char.IsWhiteSpace(text[position - 2])) weight += 1; }
                else if (!char.IsLowSurrogate(character)) weight += 1;
            }
            var formulaEnds = false;
            while (formula < formulaWeights.Count && formulaWeights[formula].End <= position)
            {
                weight += formulaWeights[formula++].Weight;
                formulaEnds = true;
            }
            prefix[position] = (float)weight;
            if (character == '\n')
            {
                lineStart = position;
                tableRow = IsTableLine(text, position);
                // A table header and its delimiter row form one unit: the header's words count for both lines.
                if (position == length || !blocked[position]) rowHasContent = false;
            }
            else if (formulaEnds || !whitespace && !silent[position - 1]) rowHasContent = true;
            if (whitespace) { runStart = position; continue; }
            if (position > ceiling || blocked[position]) continue;
            var finalEnd = position == length && !live;
            while (closable < closables.Count && closables[closable].ContentEnd < position) closable++;
            // The end of a label or bold phrase is a cut even where punctuation or the address follows directly.
            var wordEnd = position == length || char.IsWhiteSpace(text[position])
                || closable < closables.Count && closables[closable].ContentEnd == position && closables[closable].ContentStart < position;
            var run = position - runStart;
            var inside = !wordEnd && !char.IsHighSurrogate(character)
                && (IsWideScript(character) || run >= LongWord && (run - LongWord) % LongWordStep == 0);
            if (!finalEnd && !wordEnd && !inside) continue;
            if (!finalEnd)
            {
                if (position - lineStart <= 24 && IsMarkerOnly(text.AsSpan(lineStart, position - lineStart))) continue;
                if (tableRow && !rowHasContent) continue;
            }
            cuts.Add(position);
            weights.Add(weight);
        }
        // The end is a cut when the text is finished, or when it ends in whitespace with nothing held: then the block
        // counts as completely shown while the model is still writing.
        if (length > 0 && (cuts.Count == 0 || cuts[^1] != length)
            && (!live || char.IsWhiteSpace(text[^1]) && ceiling >= length && !blocked[length]
                && !closables.Any(closable => closable.ContentStart < length && length <= closable.ContentEnd)))
        {
            cuts.Add(length);
            weights.Add(weight);
        }
        return new NativeRevealPlan(text, [.. cuts], [.. weights], prefix, [.. closables], weight, formulas, release);
    }

    /// <summary>About the number of symbols a formula shows, bounded so that a long formula never stalls the pace.</summary>
    internal static int FormulaWeight(string source, bool display)
    {
        var weight = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var character = source[index];
            if (character == '\\')
            {
                var name = index + 1;
                while (name < source.Length && char.IsAsciiLetter(source[name])) name++;
                // \alpha, \sum: one symbol. \( \[ \, \{: delimiters and spacing.
                if (name > index + 1) weight++;
                index = name > index + 1 ? name - 1 : index + 1;
                continue;
            }
            if (character is '$' or '{' or '}' or '^' or '_' or '&' || char.IsWhiteSpace(character)) continue;
            weight++;
        }
        return Math.Clamp(weight, 1, display ? DisplayFormulaMaximumWeight : InlineFormulaMaximumWeight);
    }

    /// <summary>A line prefix that renders as nothing but a list, quote or heading marker.</summary>
    internal static bool IsMarkerOnly(ReadOnlySpan<char> line) => MarkerOnlyPattern().IsMatch(line);

    /// <summary>The start of the word that contains <paramref name="position"/>, looking back at most 32 characters.</summary>
    internal static int WordStart(string text, int position)
    {
        var limit = Math.Max(0, position - 32);
        for (var index = position - 1; index >= limit; index--)
            if (char.IsWhiteSpace(text[index])) return index + 1;
        return limit == 0 ? 0 : position;
    }

    /// <summary>Scripts written without spaces between words: every character is a possible cut.</summary>
    private static bool IsWideScript(char character) =>
        character is >= '぀' and <= 'ヿ' or >= '㐀' and <= '鿿' or >= '가' and <= '힯' or >= '豈' and <= '﫿';

    private static bool IsTableLine(string text, int lineStart)
    {
        var index = lineStart;
        while (index < text.Length && text[index] is ' ' or '\t') index++;
        return index < text.Length && text[index] == '|';
    }

    private static void SilentPipes(string text, int start, int end, bool[] silent)
    {
        for (var index = start; index < end; index++)
            if (text[index] == '|' && (index == 0 || text[index - 1] != '\\')) silent[index] = true;
    }

    private static List<(int Start, int End, bool Complete)> Lines(string text)
    {
        var lines = new List<(int Start, int End, bool Complete)>();
        var start = 0;
        while (start <= text.Length)
        {
            var newline = text.IndexOf('\n', start);
            if (newline < 0)
            {
                if (start < text.Length) lines.Add((start, text.Length, false));
                break;
            }
            var end = newline > start && text[newline - 1] == '\r' ? newline - 1 : newline;
            lines.Add((start, end, true));
            start = newline + 1;
        }
        return lines;
    }

    private static bool IsBlank(string text, (int Start, int End, bool Complete) line) =>
        text.AsSpan(line.Start, line.End - line.Start).IsWhiteSpace();

    private static bool IsFenceOpen(ReadOnlySpan<char> line, out char marker, out int length)
    {
        marker = '\0';
        length = 0;
        var indent = 0;
        while (indent < line.Length && line[indent] == ' ') indent++;
        if (indent > 3 || indent >= line.Length || line[indent] is not ('`' or '~')) return false;
        var run = indent;
        while (run < line.Length && line[run] == line[indent]) run++;
        if (run - indent < 3) return false;
        if (line[indent] == '`' && line[run..].Contains('`')) return false;
        marker = line[indent];
        length = run - indent;
        return true;
    }

    private static bool IsFenceClose(ReadOnlySpan<char> line, char marker, int length)
    {
        var indent = 0;
        while (indent < line.Length && line[indent] == ' ') indent++;
        if (indent > 3) return false;
        var run = indent;
        while (run < line.Length && line[run] == marker) run++;
        return run - indent >= length && line[run..].IsWhiteSpace();
    }

    private static bool IsDelimiterRow(ReadOnlySpan<char> line)
    {
        var cells = NativeStreamingMarkdown.SplitTableCells(line.ToString());
        return cells.Count > 0 && cells.All(cell => DelimiterCellPattern().IsMatch(cell));
    }

    private enum InlineOpen { None, Bold, Code, Link }

    /// <summary>The first unfinished '**', code span or link on an unfinished line, after its last complete construct.</summary>
    private static (int Position, InlineOpen Kind, int Count) OpenInline(string line, int from)
    {
        var bold = -1;
        var code = -1;
        for (var index = from; index < line.Length; index++)
        {
            if (line[index] == '`')
            {
                code = code < 0 ? index : -1;
                continue;
            }
            if (code >= 0) continue;
            if (line[index] == '*' && index + 1 < line.Length && line[index + 1] == '*')
            {
                bold = bold < 0 ? index : -1;
                index++;
            }
        }
        var link = OpenLinkPattern().Match(line, from);
        var linkPosition = link.Success ? link.Index : -1;
        var count = (bold >= 0 ? 1 : 0) + (code >= 0 ? 1 : 0) + (linkPosition >= 0 ? 1 : 0);
        if (count == 0) return (-1, InlineOpen.None, 0);
        var position = new[] { bold, code, linkPosition }.Where(static value => value >= 0).Min();
        var kind = position == linkPosition ? InlineOpen.Link : position == code ? InlineOpen.Code : InlineOpen.Bold;
        return (position, kind, count);
    }

    // Same inline syntax as the native renderer: bold, code spans and web links render as one element.
    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`|\[(?<label>[^\]]+)\]\((?<uri>https?://[^)]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex InlinePattern();

    [GeneratedRegex(@"\[[^\]\n]*(?:\](?:\([^)\n]*)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex OpenLinkPattern();

    [GeneratedRegex(@"^[ \t]*(?:>[ \t]*)*(?:#{1,6}|[-*+]|\d{1,9}[.)])?[ \t]*$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkerOnlyPattern();

    /// <summary>Heading, list and quote markers at a line start: rendered as structure, not read as text.</summary>
    [GeneratedRegex(@"^[ \t]*(?:>[ \t]*)*(?:#{1,6}[ \t]+|[-*+][ \t]+|\d{1,9}[.)][ \t]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex LineMarkerPattern();

    [GeneratedRegex(@"^ {0,3}(?:`{1,2}|~{1,2})$", RegexOptions.CultureInvariant)]
    private static partial Regex PartialFencePattern();

    [GeneratedRegex(@"^:?-{3,}:?$", RegexOptions.CultureInvariant)]
    private static partial Regex DelimiterCellPattern();
}
