namespace Missum.Core.Coding;

/// <summary>A project folder that was moved or renamed: where a path stored for the old place lies now.</summary>
public static class ProjectFolderMove
{
    /// <summary>
    /// <paramref name="path"/> below the new folder when it named the old folder or something inside it, otherwise
    /// null. Compared as Windows compares paths, with either slash.
    /// </summary>
    public static string? Rebase(string? path, string from, string to)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var value = Trim(path);
        var old = Trim(from);
        if (value.Equals(old, StringComparison.OrdinalIgnoreCase)) return Trim(to);
        return value.StartsWith(old + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? Trim(to) + value[old.Length..]
            : null;
    }

    private static string Trim(string path) =>
        Path.TrimEndingDirectorySeparator(path.Trim().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
}
