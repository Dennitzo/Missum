namespace Missum.Core.Company;

/// <summary>
/// One file of a process entry. Kind is added, deleted, renamed or modified. Diff holds the ---/+++ lines and the
/// hunks of the file; git's further header lines (diff --git, index, file mode) say what path and kind already do.
/// </summary>
public sealed record CompanyFileChange(string Path, string Kind, int Added, int Removed, string Diff);

/// <summary>Reads the stored git output of a process entry, so the Datenbank tab can show one card per file.</summary>
public static class CompanyDiff
{
    private const string FileHeader = "diff --git ";

    /// <summary>
    /// The files of an entry in the order of its diff, followed by files that are only listed (binary or untracked
    /// files have no text diff).
    /// </summary>
    public static IReadOnlyList<CompanyFileChange> Files(string changedFiles, string diff)
    {
        var result = new List<CompanyFileChange>(Split(diff));
        var known = new HashSet<string>(result.Select(static change => change.Path), StringComparer.Ordinal);
        foreach (var (kind, path) in Names(changedFiles))
            if (known.Add(path)) result.Add(new(path, kind, 0, 0, ""));
        return result;
    }

    /// <summary>Splits a unified git diff into its files.</summary>
    public static IReadOnlyList<CompanyFileChange> Split(string diff)
    {
        var result = new List<CompanyFileChange>();
        if (string.IsNullOrEmpty(diff)) return result;
        var text = diff.Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = text.StartsWith(FileHeader, StringComparison.Ordinal) ? 0 : Next(text, 0);
        while (start >= 0)
        {
            var end = Next(text, start);
            result.Add(Read(end < 0 ? text[start..] : text[start..end]));
            start = end;
        }
        return result;
    }

    private static int Next(string text, int from)
    {
        var index = text.IndexOf("\n" + FileHeader, from, StringComparison.Ordinal);
        return index < 0 ? -1 : index + 1;
    }

    private static CompanyFileChange Read(string section)
    {
        string kind = "modified", oldPath = "", newPath = "";
        int added = 0, removed = 0;
        var inHunk = false;
        var lines = section.Split('\n');
        var shown = new System.Text.StringBuilder(section.Length);
        foreach (var line in lines)
        {
            if (inHunk)
            {
                if (line.StartsWith('+')) added++;
                else if (line.StartsWith('-')) removed++;
                shown.Append(line).Append('\n');
                continue;
            }
            if (line.StartsWith("@@", StringComparison.Ordinal) || line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal))
                shown.Append(line).Append('\n');
            if (line.StartsWith("@@", StringComparison.Ordinal)) inHunk = true;
            else if (line.StartsWith("new file mode", StringComparison.Ordinal)) kind = "added";
            else if (line.StartsWith("deleted file mode", StringComparison.Ordinal)) kind = "deleted";
            else if (line.StartsWith("rename from ", StringComparison.Ordinal)) kind = "renamed";
            else if (line.StartsWith("rename to ", StringComparison.Ordinal)) newPath = Unquote(line["rename to ".Length..]);
            else if (line.StartsWith("--- ", StringComparison.Ordinal)) oldPath = SidePath(line[4..]);
            else if (line.StartsWith("+++ ", StringComparison.Ordinal) && SidePath(line[4..]) is { Length: > 0 } path) newPath = path;
        }
        var name = newPath.Length > 0 ? newPath : oldPath;
        if (name.Length == 0)
        {
            // Binary files and pure mode changes have no ---/+++ lines; the header names the file twice.
            var header = lines[0];
            var separator = header.LastIndexOf(" b/", StringComparison.Ordinal);
            name = separator < 0 ? header[FileHeader.Length..] : Unquote(header[(separator + 3)..]);
        }
        return new(name, kind, added, removed, inHunk ? shown.ToString().TrimEnd('\n') : "");
    }

    /// <summary>"a/path", "b/path" or /dev/null of a ---/+++ line; git appends a tab to names with spaces.</summary>
    private static string SidePath(string value)
    {
        var path = Unquote(value.TrimEnd('\t', ' '));
        if (path == "/dev/null") return "";
        return path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal) : value;
    }

    /// <summary>Lines of "git diff --name-status" (A&lt;tab&gt;path) or "git status --short" (?? path).</summary>
    private static IEnumerable<(string Kind, string Path)> Names(string changedFiles)
    {
        foreach (var raw in changedFiles.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            string status, path;
            if (line.Contains('\t', StringComparison.Ordinal))
            {
                var parts = line.Split('\t');
                status = parts[0];
                path = parts[^1];
            }
            else if (line.Length > 3)
            {
                status = line[..2];
                path = line[3..];
                if (path.LastIndexOf(" -> ", StringComparison.Ordinal) is var arrow and >= 0) path = path[(arrow + 4)..];
            }
            else continue;
            path = Unquote(path);
            if (path.Length == 0) continue;
            yield return (status.Trim() switch
            {
                var value when value.StartsWith('A') || value == "??" => "added",
                var value when value.StartsWith('D') => "deleted",
                var value when value.StartsWith('R') => "renamed",
                _ => "modified",
            }, path);
        }
    }
}
