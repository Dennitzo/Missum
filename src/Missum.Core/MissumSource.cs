namespace Missum.Core;

/// <summary>Finds the Missum source (the repository or a copy of it) around a program folder.</summary>
public static class MissumSource
{
    // Files only a copy of the Missum source has; any one of them marks the folder.
    private static readonly string[] Markers =
    [
        Path.Combine("windows", "build-ai-stack.ps1"),
        Path.Combine("src", "Missum.App", "Missum.App.csproj"),
        Path.Combine("src", "Missum.Ai.Server.Core", "Missum.Ai.Server.Core.csproj"),
    ];

    /// <summary>
    /// The nearest folder at or above <paramref name="start"/> that holds the Missum source. A build folder on the
    /// way is passed: it is a copy too, but the repository around it is what counts.
    /// </summary>
    public static string? FindUpwards(string start)
    {
        try
        {
            for (var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(start)); current is not null; current = Path.GetDirectoryName(current))
                if (Markers.Any(marker => File.Exists(Path.Combine(current, marker)))) return current;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException) { }
        return null;
    }
}
