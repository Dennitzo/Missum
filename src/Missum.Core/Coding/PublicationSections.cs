using System.Text.RegularExpressions;

namespace Missum.Core.Coding;

/// <summary>
/// One chapter of Publikation.md: its heading line, the lines up to the next heading of the same or a higher
/// level (0-based, end exclusive), the visible title and the number the publication renderer gives it.
/// </summary>
public sealed record PublicationSection(int StartLine, int EndLine, int Level, string Title, string? Number);

/// <summary>
/// Finds the chapters of a scientific publication and which of them an edit changed, so the changed chapter
/// can be rendered on its own. The numbering mirrors export-document.ps1: numbered headings are counted by
/// their nesting depth; front matter (Zusammenfassung, Abstract, Inhaltsverzeichnis) stays unnumbered.
/// </summary>
public static partial class PublicationSections
{
    /// <summary>At most this many chapters are rendered for one edit.</summary>
    public const int MaximumChangedSections = 3;

    public static IReadOnlyList<PublicationSection> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = Lines(text);
        var headings = new List<(int Line, int Level, string Title)>();
        char? fence = null;
        var fenceLength = 0;
        // Display math: a block opens with $$ (or \[) at the start of a line and closes on the next line that
        // contains $$ (or \]), also when the closing delimiter ends a formula line ("…,$$"). A formula on one
        // line ($$ x $$) opens nothing. Headings inside a formula block are no chapters.
        string? mathCloser = null;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var trimmed = line.Trim();
            if (mathCloser is null && FenceLine().Match(line) is { Success: true } opening)
            {
                var marker = opening.Groups["fence"].Value;
                if (fence is null) { fence = marker[0]; fenceLength = marker.Length; }
                else if (marker[0] == fence && marker.Length >= fenceLength && trimmed.Length == marker.Length) fence = null;
                continue;
            }
            if (fence is not null) continue;
            if (mathCloser is not null)
            {
                if (trimmed.Contains(mathCloser, StringComparison.Ordinal)) mathCloser = null;
                continue;
            }
            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                if (!trimmed[2..].Contains("$$", StringComparison.Ordinal)) mathCloser = "$$";
                continue;
            }
            if (trimmed.StartsWith("\\[", StringComparison.Ordinal))
            {
                if (!trimmed[2..].Contains("\\]", StringComparison.Ordinal)) mathCloser = "\\]";
                continue;
            }
            if (HeadingLine().Match(line) is { Success: true } heading)
                headings.Add((index, heading.Groups["marks"].Value.Length, heading.Groups["title"].Value.Trim()));
        }

        var removed = AuthoredTableOfContents(lines, headings);
        var sections = new List<PublicationSection>();
        var stack = new List<int>();
        var counters = new List<int>();
        var numbered = true;
        for (var position = 0; position < headings.Count; position++)
        {
            var (line, level, rawTitle) = headings[position];
            if (level == 1 || removed.Contains(position)) continue;
            var end = lines.Length;
            for (var next = position + 1; next < headings.Count; next++)
                if (headings[next].Level <= level) { end = headings[next].Line; break; }
            var title = NumberPrefix().Replace(rawTitle, string.Empty).Trim();
            if (title.Length == 0) title = rawTitle;
            while (stack.Count > 0 && stack[^1] >= level) stack.RemoveAt(stack.Count - 1);
            if (level == 2) numbered = !FrontMatter().IsMatch(title);
            string? number = null;
            if (numbered)
            {
                var depth = stack.Count;
                while (counters.Count <= depth) counters.Add(0);
                counters[depth]++;
                counters.RemoveRange(depth + 1, counters.Count - depth - 1);
                stack.Add(level);
                number = string.Join('.', counters);
            }
            sections.Add(new(line, end, level, title, number));
        }
        return sections;
    }

    /// <summary>
    /// The chapters an edit changed, deepest first-level chapters (##/###) preferred. Changes in the title or
    /// before the first chapter are ignored. Large rewrites fall back to the main chapters, at most
    /// <see cref="MaximumChangedSections"/>.
    /// </summary>
    public static IReadOnlyList<PublicationSection> Changed(string before, string after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (string.Equals(Normalize(before), Normalize(after), StringComparison.Ordinal)) return [];
        var old = Lines(before);
        var current = Lines(after);
        var prefix = 0;
        while (prefix < old.Length && prefix < current.Length && old[prefix] == current[prefix]) prefix++;
        var suffix = 0;
        while (suffix < old.Length - prefix && suffix < current.Length - prefix
            && old[old.Length - 1 - suffix] == current[current.Length - 1 - suffix]) suffix++;
        var first = prefix;
        var last = current.Length - suffix; // exclusive
        if (current.Length == 0) return [];
        if (last <= first) { first = Math.Min(first, current.Length - 1); last = first + 1; }

        var sections = Parse(after).Where(static section => section.Level <= 3).ToArray();
        // The deepest chapter (## or ###) owns each line; its parent only owns its own introduction.
        var owner = new int[current.Length];
        Array.Fill(owner, -1);
        for (var index = 0; index < sections.Length; index++)
            for (var line = sections[index].StartLine; line < sections[index].EndLine && line < owner.Length; line++)
                owner[line] = index;
        var changed = new SortedSet<int>();
        for (var line = first; line < last && line < owner.Length; line++)
            if (owner[line] >= 0) changed.Add(owner[line]);
        if (changed.Count <= MaximumChangedSections) return [.. changed.Select(index => sections[index])];

        var main = sections.Where(section => section.Level == 2 && section.StartLine < last && section.EndLine > first).ToArray();
        return main.Length is > 0 and <= MaximumChangedSections ? main : [.. changed.Take(MaximumChangedSections).Select(index => sections[index])];
    }

    /// <summary>
    /// Publikation.md with paragraph markers around one chapter; the renderer numbers the whole document and
    /// keeps only what lies between them.
    /// </summary>
    public static string MarkSection(string text, PublicationSection section)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(section);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        if (section.StartLine < 0 || section.StartLine >= lines.Count || section.EndLine <= section.StartLine)
            throw new ArgumentOutOfRangeException(nameof(section), "Der Kapitelbereich liegt außerhalb der Publikation.");
        var end = Math.Min(section.EndLine, lines.Count);
        lines.Insert(end, string.Empty);
        lines.Insert(end, EndMarker);
        lines.Insert(end, string.Empty);
        lines.Insert(section.StartLine, string.Empty);
        lines.Insert(section.StartLine, StartMarker);
        lines.Insert(section.StartLine, string.Empty);
        return string.Join(newline, lines);
    }

    public const string StartMarker = "MISSUMSECTIONSTART";
    public const string EndMarker = "MISSUMSECTIONEND";

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string[] Lines(string text) => Normalize(text).Split('\n');

    // An authored table of contents (only list items under it) is dropped by the renderer before numbering.
    private static HashSet<int> AuthoredTableOfContents(string[] lines, List<(int Line, int Level, string Title)> headings)
    {
        var removed = new HashSet<int>();
        for (var position = 0; position < headings.Count; position++)
        {
            if (!TableOfContentsTitle().IsMatch(NumberPrefix().Replace(headings[position].Title, string.Empty).Trim())) continue;
            var end = position + 1 < headings.Count ? headings[position + 1].Line : lines.Length;
            var body = lines[(headings[position].Line + 1)..end].Where(static line => line.Trim().Length > 0).ToArray();
            if (body.Length > 0 && body.All(static line => ListItem().IsMatch(line))) removed.Add(position);
        }
        return removed;
    }

    [GeneratedRegex(@"^ {0,3}(?<marks>#{1,6})[ \t]+(?<title>.+?)[ \t]*#*[ \t]*$")]
    private static partial Regex HeadingLine();

    [GeneratedRegex(@"^ {0,3}(?<fence>`{3,}|~{3,})")]
    private static partial Regex FenceLine();

    [GeneratedRegex(@"^\d+[a-z]?(?:\.\d+[a-z]?)*[.)]?\s+")]
    private static partial Regex NumberPrefix();

    [GeneratedRegex(@"^(Zusammenfassung|Abstract|Inhaltsverzeichnis)$", RegexOptions.IgnoreCase)]
    private static partial Regex FrontMatter();

    [GeneratedRegex(@"^(?:Inhaltsverzeichnis|Table of contents|Aufbau dieser Arbeit|Gliederung der Arbeit|Kapitelübersicht)$", RegexOptions.IgnoreCase)]
    private static partial Regex TableOfContentsTitle();

    [GeneratedRegex(@"^\s*(?:[-*+]|\d+[.)])\s+")]
    private static partial Regex ListItem();
}
