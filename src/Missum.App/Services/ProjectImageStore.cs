using System.Globalization;
using Missum.Ai.Contracts;

namespace Missum.App.Services;

/// <summary>
/// Generated images of a run with a project folder are saved in the project, at the path the gateway chose
/// (artifact metadata "projectPath", always below assets/images/). The path must stay inside the project and
/// must be an image; an existing file is never overwritten (a "-2", "-3" … suffix is added instead).
/// </summary>
internal static class ProjectImageStore
{
    public const string MetadataKey = "projectPath";
    public const string Folder = "assets/images";
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".avif"];

    /// <summary>The full target path for <paramref name="projectPath"/>, or null when it is not a safe image path.</summary>
    public static string? Target(string workspace, string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(projectPath)
            || Path.IsPathRooted(projectPath) || projectPath.Contains(':', StringComparison.Ordinal)) return null;
        if (!Extensions.Contains(Path.GetExtension(projectPath), StringComparer.OrdinalIgnoreCase)) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var full = Path.GetFullPath(Path.Combine(root, projectPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        var relative = Path.GetRelativePath(root, full);
        if (relative.Split(Path.DirectorySeparatorChar).Any(static part => part.StartsWith('.'))) return null;
        return Unique(full);
    }

    /// <summary>Copies the downloaded file into the project; returns the project-relative path or null.</summary>
    public static string? Save(string sourceFile, string? workspace, IReadOnlyDictionary<string, string>? metadata)
    {
        if (workspace is null || metadata is null || !metadata.TryGetValue(MetadataKey, out var projectPath)) return null;
        if (!Directory.Exists(workspace) || Target(workspace, projectPath) is not { } target) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(sourceFile, target, overwrite: false);
        return Path.GetRelativePath(workspace, target).Replace('\\', '/');
    }

    /// <summary>The project path for an image from the prompt alone: assets/images/&lt;words&gt;-&lt;time&gt;.png.</summary>
    public static string PathFor(string prompt, DateTimeOffset now, string? extension = ".png")
    {
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return $"{Folder}/{ImageSettings.FileSlug(null, prompt)}-{stamp}{(string.IsNullOrEmpty(extension) ? ".png" : extension.ToLowerInvariant())}";
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var index = 2; ; index++)
        {
            var candidate = Path.Combine(directory, $"{name}-{index}{extension}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
