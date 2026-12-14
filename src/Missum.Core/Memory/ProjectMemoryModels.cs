using System.Runtime.InteropServices;

namespace Missum.Core.Memory;

public enum ProjectMemoryKind
{
    Requirement,
    Decision,
    Milestone,
    ErrorResolution,
    Verification,
    /// <summary>An approach an agent run tried and rejected, with its reason; spares later runs the same dead end.</summary>
    RejectedApproach,
    /// <summary>What a session knows about its project: state, results, open points. One living entry per session.</summary>
    ProjectState,
    /// <summary>A mistake of reasoning, proof or formulation that was corrected, as a rule that avoids it.</summary>
    ReasoningError,
    /// <summary>A wrong assumption of the model (its training) that a calculation, a check or the user refuted.</summary>
    Misconception,
}

public sealed record ProjectMemoryScope(string ProjectKey, string? ProjectId)
{
    public static ProjectMemoryScope FromWorkspace(string workspacePath, string? projectId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath.Trim()));
        var comparisonKey = ResolveWorkspaceIdentity(fullPath).Replace(Path.DirectorySeparatorChar, '/');
        if (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar)
        {
            comparisonKey = comparisonKey.Replace(Path.AltDirectorySeparatorChar, '/');
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            comparisonKey = comparisonKey.ToUpperInvariant();
        }

        return new ProjectMemoryScope($"workspace:{comparisonKey}", NormalizeProjectId(projectId));
    }

    /// <summary>
    /// True when a project key names <paramref name="folder"/> or a folder inside it, whichever form the key has
    /// (plain path, repository of the folder, part of a repository). Compared by the stored path only, so a folder
    /// that no longer exists is recognized as well.
    /// </summary>
    public static bool IsKeyUnder(string projectKey, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || FolderOfKey(projectKey) is not { } path) return false;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()))
            .Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The folder a workspace key stands for, with forward slashes, read from the key alone: the plain path, the
    /// folder of a repository, or the part of a repository the key names. Null for keys that are no folder (a project
    /// id, a knowledge room) and for a working tree whose repository lies elsewhere.
    /// </summary>
    public static string? FolderOfKey(string? projectKey)
    {
        const string workspace = "workspace:", repository = "GIT:", gitFolder = "/.GIT";
        if (projectKey is null || !projectKey.StartsWith(workspace, StringComparison.Ordinal)) return null;
        var path = projectKey[workspace.Length..];
        if (!path.StartsWith(repository, StringComparison.OrdinalIgnoreCase)) return path.Length == 0 ? null : path;
        path = path[repository.Length..];
        var part = "";
        if (path.IndexOf('|', StringComparison.Ordinal) is var bar and >= 0) (path, part) = (path[..bar], path[(bar + 1)..]);
        if (!path.EndsWith(gitFolder, StringComparison.OrdinalIgnoreCase)) return null;
        path = path[..^gitFolder.Length];
        return part.Length == 0 ? path : path + "/" + part;
    }

    private static string ResolveWorkspaceIdentity(string fullPath)
    {
        try
        {
            var current = new DirectoryInfo(fullPath);
            while (current is not null)
            {
                var dotGitPath = Path.Combine(current.FullName, ".git");
                string? commonGitDirectory = null;
                if (Directory.Exists(dotGitPath))
                {
                    commonGitDirectory = Path.GetFullPath(dotGitPath);
                }
                else if (File.Exists(dotGitPath))
                {
                    var pointer = File.ReadLines(dotGitPath).FirstOrDefault()?.Trim();
                    const string prefix = "gitdir:";
                    if (pointer?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        var referenced = pointer[prefix.Length..].Trim();
                        var gitDirectory = Path.GetFullPath(
                            Path.IsPathRooted(referenced)
                                ? referenced
                                : Path.Combine(current.FullName, referenced));
                        var commonDirectoryFile = Path.Combine(gitDirectory, "commondir");
                        if (File.Exists(commonDirectoryFile))
                        {
                            var common = File.ReadLines(commonDirectoryFile).FirstOrDefault()?.Trim();
                            if (!string.IsNullOrWhiteSpace(common))
                            {
                                commonGitDirectory = Path.GetFullPath(
                                    Path.IsPathRooted(common)
                                        ? common
                                        : Path.Combine(gitDirectory, common));
                            }
                        }
                        commonGitDirectory ??= gitDirectory;
                    }
                }

                if (commonGitDirectory is not null)
                {
                    var relativeWorkspace = Path.GetRelativePath(current.FullName, fullPath);
                    return string.Equals(relativeWorkspace, ".", StringComparison.Ordinal)
                        ? $"git:{Path.TrimEndingDirectorySeparator(commonGitDirectory)}"
                        : $"git:{Path.TrimEndingDirectorySeparator(commonGitDirectory)}|{relativeWorkspace}";
                }

                current = current.Parent;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Non-Git workspaces and temporarily unavailable metadata retain the durable path identity.
        }

        return fullPath;
    }

    public static ProjectMemoryScope FromProjectId(string projectId)
    {
        var normalized = NormalizeProjectId(projectId)
            ?? throw new ArgumentException("Die Projekt-ID darf nicht leer sein.", nameof(projectId));
        return new ProjectMemoryScope($"project:{normalized.ToUpperInvariant()}", normalized);
    }

    public static ProjectMemoryScope Parse(string projectKey, string? projectId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        var normalizedKey = projectKey.Trim();
        if (normalizedKey.Length > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(projectKey), "Der Projektschlüssel ist zu lang.");
        }

        return new ProjectMemoryScope(normalizedKey, NormalizeProjectId(projectId));
    }

    private static string? NormalizeProjectId(string? projectId)
    {
        var normalized = projectId?.Trim();
        if (string.IsNullOrEmpty(normalized)) return null;
        if (normalized.Length > 512)
        {
            throw new ArgumentOutOfRangeException(nameof(projectId), "Die Projekt-ID ist zu lang.");
        }

        return normalized;
    }
}

public sealed record ProjectMemoryEntry(
    Guid Id,
    string ProjectKey,
    string? ProjectId,
    ProjectMemoryKind Kind,
    string Content,
    string Source,
    long Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastConfirmedAt,
    bool IsPinned);

public sealed record ProjectMemoryDraft(
    ProjectMemoryScope Scope,
    ProjectMemoryKind Kind,
    string Content,
    string Source,
    DateTimeOffset? LastConfirmedAt = null);

public sealed record ProjectMemoryUpdate(
    ProjectMemoryKind Kind,
    string Content,
    string Source,
    DateTimeOffset? LastConfirmedAt);

/// <summary>The knowledge kinds that are lessons: valid beyond one project unless the model says otherwise.</summary>
public static class ProjectMemoryLessons
{
    /// <summary>The room of lessons that hold in every project and mode.</summary>
    public static readonly ProjectMemoryScope Room = ProjectMemoryScope.Parse("room:lessons");

    public const string RoomLabel = "Gelerntes";

    public static bool IsLesson(ProjectMemoryKind kind) => kind is ProjectMemoryKind.ReasoningError or ProjectMemoryKind.Misconception;

    /// <summary>The source of the living state entry of one session; a later state of the same session replaces it.</summary>
    public static string StateSource(Guid sessionId) => $"Projektstand · Sitzung {sessionId:D}";
}

/// <summary>Outcome of one model note: the stored or the already existing entry.</summary>
public sealed record ProjectMemoryNoteResult(ProjectMemoryEntry? Entry, bool Created, bool CaptureDisabled);

public sealed record ProjectMemorySettings(
    string ProjectKey,
    string? ProjectId,
    bool AutoCaptureEnabled,
    DateTimeOffset UpdatedAt);

public sealed class ProjectMemoryVersionConflictException(Guid id) : InvalidOperationException(
    $"Der Gedächtniseintrag '{id:D}' wurde zwischenzeitlich geändert oder gelöscht.")
{
    public Guid EntryId { get; } = id;
}
