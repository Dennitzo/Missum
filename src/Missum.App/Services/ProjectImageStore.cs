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

    /// <summary>
    /// The project file for a window capture: assets/images/&lt;window title&gt;-&lt;time&gt;.png, or null without a project folder.
    /// </summary>
    public static string? CaptureTarget(string? workspace, string? windowTitle, DateTimeOffset now, string extension = ".png")
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return null;
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var slug = ImageSettings.FileSlug(null, string.IsNullOrWhiteSpace(windowTitle) ? "fensteraufnahme" : windowTitle);
        return Target(workspace, $"{Folder}/{slug}-{stamp}{extension}");
    }

    /// <summary>
    /// Copies an image from outside the project into assets/images/ under its own name and returns the copy's full path;
    /// null when there is no project folder or the image already lies in it. An identical copy from earlier is reused.
    /// </summary>
    public static string? CopyIntoProject(string sourceFile, string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var source = Path.GetFullPath(sourceFile);
        if (source.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        var name = Path.GetFileName(source);
        var existing = Path.Combine(root, Folder.Replace('/', Path.DirectorySeparatorChar), name);
        if (File.Exists(existing) && SameContent(existing, source)) return existing;
        var target = Target(root, $"{Folder}/{name}") ?? Target(root, $"{Folder}/{ImageSettings.FileSlug(null, Path.GetFileNameWithoutExtension(name))}{Path.GetExtension(name).ToLowerInvariant()}");
        if (target is null) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: false);
        return target;
    }

    private static bool SameContent(string first, string second)
    {
        if (new FileInfo(first).Length != new FileInfo(second).Length) return false;
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        return System.Security.Cryptography.SHA256.HashData(a).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(b));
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
