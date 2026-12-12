using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Missum.Core.Security;

/// <summary>
/// The hard lock around Missum itself for everything a company starts (its orchestrator and its company sessions).
/// Blocked are the Missum repository, every working copy with the same git identity (worktrees included), every
/// folder with Missum's marker files (source or built program) and the program and data folders of the app. Paths
/// are compared after links, junctions, short names and "." / ".." are resolved. Fail closed: a path that cannot be
/// resolved counts as blocked. A denial reveals nothing: it only says that the path is not available.
/// </summary>
public sealed partial class HarnessGuard
{
    public const string DeniedMessage = "Pfad nicht verfügbar.";

    /// <summary>
    /// Folders inside a project that hold parts of Missum: the Claude Science renderer copy (with Missum.Core.dll).
    /// Missum runs them on the host; a company never reads, lists or changes them.
    /// </summary>
    public static readonly IReadOnlyList<string> HiddenFolderNames = [".publication-renderer"];

    /// <summary>Whether a full path runs through one of the <see cref="HiddenFolderNames"/>.</summary>
    public static bool IsHidden(string fullPath) =>
        !string.IsNullOrEmpty(fullPath) && fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(static segment => HiddenFolderNames.Contains(segment, StringComparer.OrdinalIgnoreCase));

    // Stands for a mentioned path that could not even be formed; IsBlocked denies it (fail closed).
    private const string UnresolvablePath = "\0";

    // Files only a copy of the Missum source has; any one of them marks the folder.
    private static readonly string[] SourceMarkers =
    [
        Path.Combine("windows", "build-ai-stack.ps1"),
        Path.Combine("src", "Missum.App", "Missum.App.csproj"),
        Path.Combine("src", "Missum.Ai.Server.Core", "Missum.Ai.Server.Core.csproj"),
    ];

    // A built Missum program, each set side by side: an unpacked build or the extraction folder of the single file
    // ("Missum Labs" is the app's assembly name), and the folder of the portable single file.
    private static readonly string[][] BuildMarkers =
    [
        ["Missum Labs.dll", "Missum.Ai.Contracts.dll"],
        ["Missum Labs.exe", Path.Combine("ExtensionHost", "ExtensionHost.exe")],
    ];

    // Heavy folders a scan for nested copies skips.
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", ".venv", "venv", "__pycache__", ".next", ".cache", ".publication-renderer", ".pytest_cache",
    };

    private readonly string[] _roots;
    private readonly string[] _gitIdentities;
    private readonly ConcurrentDictionary<string, (bool Blocked, long At)> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (bool Blocked, long At)> _contents = new(StringComparer.OrdinalIgnoreCase);

    public HarnessGuard(IEnumerable<string?> protectedRoots)
    {
        var roots = new List<string>();
        var identities = new List<string>();
        foreach (var candidate in protectedRoots)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string? full;
            try { full = Resolve(candidate.Trim()); }
            catch (Exception exception) when (IsPathException(exception)) { continue; }
            if (full is null || full.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase)) roots.Add(full);
            if (CommonGitDirectory(full) is { } identity && !identities.Contains(identity, StringComparer.OrdinalIgnoreCase))
                identities.Add(identity);
        }
        _roots = [.. roots];
        _gitIdentities = [.. identities];
    }

    /// <summary>The protected folders as resolved paths (program, repository, data).</summary>
    public IReadOnlyList<string> Roots => _roots;

    /// <summary>The common git directories of the protected repositories; a working copy that shares one is blocked.</summary>
    public IReadOnlyList<string> GitIdentities => _gitIdentities;

    /// <summary>
    /// The guard of this app. Until <see cref="Configure"/> runs at startup it protects the program folder, the
    /// repository around it and the self-improvement repository.
    /// </summary>
    public static HarnessGuard Default { get; private set; } = new(DefaultRoots([]));

    /// <summary>Sets <see cref="Default"/> with the app's data folders added to the default roots.</summary>
    public static void Configure(params string?[] dataFolders) => Default = new(DefaultRoots(dataFolders));

    /// <summary>
    /// Program folder (for the single file also the folder of its executable), the Missum repository found upwards
    /// from each (the portable build lives inside the repository), the self-improvement repository setting, and the
    /// given data folders.
    /// </summary>
    public static IEnumerable<string?> DefaultRoots(IEnumerable<string?> dataFolders)
    {
        var program = AppContext.BaseDirectory;
        yield return program;
        if (FindSourceUpwards(program) is { } repository) yield return repository;
        // The portable build is a single file that runs from its extraction folder; the folder of the executable
        // itself (in the repository for a portable build) is the program folder as well. A test or tool host that
        // only loads the app (dotnet.exe) is not.
        if (ExecutableFolder() is { } executable && !PathEqualsLoose(executable, program))
        {
            yield return executable;
            if (FindSourceUpwards(executable) is { } around) yield return around;
        }
        var configured = Environment.GetEnvironmentVariable("ASSISTANT_SELF_IMPROVEMENT_REPOSITORY");
        yield return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GitHub", "Missum")
            : configured;
        foreach (var folder in dataFolders) yield return folder;
    }

    private static string? ExecutableFolder()
    {
        try
        {
            if (Environment.ProcessPath is not { Length: > 0 } process
                || System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name is not { Length: > 0 } entry
                || !string.Equals(Path.GetFileNameWithoutExtension(process), entry, StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetDirectoryName(Path.GetFullPath(process));
        }
        catch (Exception exception) when (IsPathException(exception)) { return null; }
    }

    private static bool PathEqualsLoose(string left, string right)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (IsPathException(exception)) { return false; }
    }

    /// <summary>
    /// The nearest folder at or above <paramref name="start"/> that holds the Missum source (the repository or a copy
    /// of it). A build folder on the way is passed: it is a copy too, but the repository around it is what counts.
    /// </summary>
    public static string? FindSourceUpwards(string start)
    {
        try
        {
            for (var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(start)); current is not null; current = Path.GetDirectoryName(current))
                if (HasSourceMarkers(current)) return current;
        }
        catch (Exception exception) when (IsPathException(exception)) { }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is blocked: an absolute path or file URI inside a protected folder, inside a
    /// copy of Missum, or not resolvable. Relative paths are blocked too; callers resolve them against their folder.
    /// </summary>
    public bool IsBlocked(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string? full;
        try
        {
            var text = path.Trim();
            if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc) return true;
                text = uri.LocalPath;
            }
            if (!Path.IsPathFullyQualified(text)) return true;
            full = Resolve(text);
        }
        catch (Exception exception) when (IsPathException(exception) || exception is UriFormatException) { return true; }
        if (full is null || full.StartsWith(@"\\", StringComparison.Ordinal) || IsHidden(full)) return true;
        foreach (var root in _roots)
            if (IsSameOrInside(full, root)) return true;
        foreach (var identity in _gitIdentities)
            if (IsSameOrInside(full, identity)) return true;
        for (var current = full; current is not null; current = Path.GetDirectoryName(current))
            if (IsMissumFolder(current)) return true;
        return false;
    }

    /// <summary>
    /// For walks below a folder that already passed <see cref="IsBlocked"/>: whether one entry of it is blocked,
    /// checking only the entry itself (not its parents again). Links are resolved in full.
    /// </summary>
    public bool IsBlockedEntry(string path)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (HiddenFolderNames.Contains(Path.GetFileName(full), StringComparer.OrdinalIgnoreCase)) return true;
            var attributes = File.GetAttributes(full);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) return IsBlocked(full);
            foreach (var root in _roots)
                if (IsSameOrInside(full, root)) return true;
            return attributes.HasFlag(FileAttributes.Directory) && IsMissumFolder(full);
        }
        catch (Exception exception) when (IsPathException(exception)) { return true; }
    }

    /// <summary>
    /// Whether a folder holds something blocked: a protected folder or Missum's git directory below it, a copy of
    /// Missum in its first levels, or a link to a blocked place. Too large to check means yes (fail closed).
    /// </summary>
    public bool ContainsBlocked(string folder)
    {
        string? full;
        try { full = Resolve(folder); }
        catch (Exception exception) when (IsPathException(exception)) { return true; }
        if (full is null || full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        var now = Environment.TickCount64;
        if (_contents.TryGetValue(full, out var cached) && now - cached.At < 60_000) return cached.Blocked;
        var blocked = _roots.Concat(_gitIdentities).Any(root => IsSameOrInside(root, full)) || ScanForCopies(full);
        if (_contents.Count > 2_000) _contents.Clear();
        _contents[full] = (blocked, now);
        return blocked;
    }

    /// <summary>Whether a protected folder or Missum's git directory lies at or below <paramref name="folder"/> (no scan).</summary>
    public bool ContainsProtected(string folder)
    {
        string? full;
        try { full = Resolve(folder); }
        catch (Exception exception) when (IsPathException(exception)) { return true; }
        return full is null || full.StartsWith(@"\\", StringComparison.Ordinal) || _roots.Concat(_gitIdentities).Any(root => IsSameOrInside(root, full));
    }

    /// <summary>A folder a company may work in: neither blocked nor holding anything blocked.</summary>
    public bool IsUsableFolder(string? folder) =>
        !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) && !IsBlocked(folder) && !ContainsBlocked(folder);

    /// <summary>Throws the neutral denial when <paramref name="path"/> is blocked.</summary>
    public void Demand(string? path)
    {
        if (IsBlocked(path)) throw new UnauthorizedAccessException(DeniedMessage);
    }

    /// <summary>
    /// The paths a tool argument mentions: string values that are absolute paths, file URIs, UNC paths, paths
    /// starting with ~ or an environment variable, relative paths (resolved against <paramref name="workspace"/>),
    /// and absolute paths written inside longer text. Properties named in <paramref name="skipped"/> (file content
    /// to write, for example) are not read.
    /// </summary>
    public static IEnumerable<string> MentionedPaths(JsonElement arguments, string? workspace, IReadOnlySet<string>? skipped = null)
    {
        var found = new List<string>();
        Collect(arguments, workspace, skipped, found, 0);
        return found.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The first mentioned path that is blocked, or null.</summary>
    public string? FirstBlocked(JsonElement arguments, string? workspace, IReadOnlySet<string>? skipped = null) =>
        MentionedPaths(arguments, workspace, skipped).FirstOrDefault(IsBlocked);

    private static void Collect(JsonElement value, string? workspace, IReadOnlySet<string>? skipped, List<string> found, int depth)
    {
        if (depth > 32 || found.Count > 512) return;
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                    if (skipped is null || !skipped.Contains(property.Name)) Collect(property.Value, workspace, skipped, found, depth + 1);
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) Collect(item, workspace, skipped, found, depth + 1);
                break;
            case JsonValueKind.String:
                AddPaths(value.GetString()!, workspace, found);
                break;
        }
    }

    [GeneratedRegex(@"(?:file:/{2,3}[^\s""'<>|]+|\\\\[^\s""'<>|\\/]+[\\/][^\s""'<>|]*|(?<![A-Za-z0-9])[A-Za-z]:[\\/][^\s""'<>|*?]*|%[A-Za-z_][A-Za-z0-9_]*%[\\/][^\s""'<>|*?]*|(?<![A-Za-z0-9])~[\\/][^\s""'<>|*?]*)",
        RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedPath();

    private static void AddPaths(string text, string? workspace, List<string> found)
    {
        if (text.Length == 0) return;
        var trimmed = text.Trim().Trim('"', '\'');
        if (Expand(trimmed) is { } whole) found.Add(whole);
        else if (workspace is not null && LooksRelative(trimmed))
        {
            try { found.Add(Path.GetFullPath(Path.Combine(workspace, trimmed))); }
            catch (Exception exception) when (IsPathException(exception)) { found.Add(UnresolvablePath); }
        }
        foreach (Match match in EmbeddedPath().Matches(text))
            if (Expand(match.Value.TrimEnd('.', ',', ';', ':', ')', ']', '}')) is { } embedded) found.Add(embedded);
    }

    /// <summary>An absolute form of a path-like text (file URI, UNC, ~, environment variable, drive path), else null.</summary>
    private static string? Expand(string text)
    {
        if (text.Length is 0 or > 4_096) return null;
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return text;
        if (text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal)) return text.Replace('/', '\\');
        if (text.StartsWith('~') && text.Length > 1 && text[1] is '\\' or '/')
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), text[2..]);
        if (text.StartsWith('%'))
        {
            var expanded = Environment.ExpandEnvironmentVariables(text);
            return expanded.StartsWith('%') ? null : expanded;
        }
        // Drive-relative paths ("C:folder") count as absolute: they would resolve against an unknown current folder.
        if (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':') return text.Length == 2 || text[2] is not ('\\' or '/') ? text[..2] + "\\" + text[2..] : text;
        return null;
    }

    private static bool LooksRelative(string text) =>
        text.Length is > 0 and <= 1_024 && !text.Contains('\n') && (text.Contains('\\') || text.Contains('/') || text is "." or "..")
        && !text.Contains("://", StringComparison.Ordinal) && text.IndexOfAny(Path.GetInvalidPathChars()) < 0;

    /// <summary>
    /// The path as the file system sees it: links, junctions, short names and "." / ".." resolved. The part that does
    /// not exist yet is appended to the resolved nearest existing folder. Null when the existing part cannot be opened.
    /// </summary>
    public static string? Resolve(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) && full.Length >= 7 && full[5] == ':') full = full[4..];
        else if (full.StartsWith(@"\\", StringComparison.Ordinal)) return full;
        var missing = new Stack<string>();
        var current = Path.TrimEndingDirectorySeparator(full);
        while (!Path.Exists(current) && !IsLink(current))
        {
            var parent = Path.GetDirectoryName(current);
            if (parent is null) return null;
            missing.Push(Path.GetFileName(current));
            current = parent;
        }
        var resolved = FinalPath(current);
        if (resolved is null) return null;
        foreach (var part in missing) resolved = Path.Combine(resolved, part);
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static bool IsLink(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception exception) when (IsPathException(exception)) { return false; }
    }

    private static string? FinalPath(string existing)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var info = new FileInfo(existing);
                var target = info.LinkTarget is not null ? info.ResolveLinkTarget(true)?.FullName : null;
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(target ?? existing));
            }
            catch (Exception exception) when (IsPathException(exception)) { return null; }
        }
        using var handle = CreateFileW(existing, 0, FileShareAll, 0, OpenExisting, BackupSemantics, 0);
        if (handle.IsInvalid) return null;
        var buffer = new char[1_024];
        var length = FinalPathName(handle, buffer);
        if (length > buffer.Length)
        {
            buffer = new char[length];
            length = FinalPathName(handle, buffer);
        }
        if (length == 0 || length > buffer.Length) return null;
        var text = new string(buffer, 0, (int)length);
        if (text.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + text[8..];
        if (text.StartsWith(@"\\?\", StringComparison.Ordinal)) text = text[4..];
        return Path.TrimEndingDirectorySeparator(text);
    }

    private bool IsMissumFolder(string directory)
    {
        var now = Environment.TickCount64;
        if (_directories.TryGetValue(directory, out var cached) && now - cached.At < 30_000) return cached.Blocked;
        var blocked = HasMarkers(directory)
            || (CommonGitDirectory(directory) is { } identity && _gitIdentities.Contains(identity, StringComparer.OrdinalIgnoreCase));
        if (_directories.Count > 20_000) _directories.Clear();
        _directories[directory] = (blocked, now);
        return blocked;
    }

    private static bool HasMarkers(string directory)
    {
        try { return HasSourceMarkers(directory) || BuildMarkers.Any(set => set.All(marker => File.Exists(Path.Combine(directory, marker)))); }
        catch (Exception exception) when (IsPathException(exception)) { return false; }
    }

    private static bool HasSourceMarkers(string directory)
    {
        try { return SourceMarkers.Any(marker => File.Exists(Path.Combine(directory, marker))); }
        catch (Exception exception) when (IsPathException(exception)) { return false; }
    }

    private bool ScanForCopies(string root)
    {
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));
        var visited = 0;
        while (pending.TryDequeue(out var item))
        {
            if (++visited > 50_000) return true;
            if (item.Depth > 0 && IsMissumFolder(item.Path)) return true;
            if (item.Depth >= 6) continue;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(item.Path); }
            catch (Exception exception) when (IsPathException(exception)) { continue; }
            foreach (var child in children)
            {
                if (SkippedFolders.Contains(Path.GetFileName(child)))
                {
                    // A nested repository's .git may be a pointer into Missum's history (a worktree).
                    if (Path.GetFileName(child).Equals(".git", StringComparison.OrdinalIgnoreCase) && IsMissumFolder(item.Path)) return true;
                    continue;
                }
                if (IsLink(child))
                {
                    if (IsBlocked(child)) return true;
                    continue;
                }
                pending.Enqueue((child, item.Depth + 1));
            }
        }
        return false;
    }

    /// <summary>The common git directory of the repository whose top is <paramref name="directory"/>, or null.</summary>
    internal static string? CommonGitDirectory(string directory)
    {
        try
        {
            var dotGit = Path.Combine(directory, ".git");
            if (Directory.Exists(dotGit)) return Normalize(dotGit);
            if (!File.Exists(dotGit)) return null;
            var pointer = File.ReadLines(dotGit).FirstOrDefault()?.Trim();
            const string prefix = "gitdir:";
            if (pointer?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) != true) return null;
            var referenced = pointer[prefix.Length..].Trim();
            var gitDirectory = Path.GetFullPath(Path.IsPathRooted(referenced) ? referenced : Path.Combine(directory, referenced));
            var commonFile = Path.Combine(gitDirectory, "commondir");
            if (File.Exists(commonFile) && File.ReadLines(commonFile).FirstOrDefault()?.Trim() is { Length: > 0 } common)
                return Normalize(Path.IsPathRooted(common) ? common : Path.Combine(gitDirectory, common));
            return Normalize(gitDirectory);
        }
        catch (Exception exception) when (IsPathException(exception)) { return null; }
    }

    private static string Normalize(string path) =>
        (Path.Exists(path) ? FinalPath(path) : null) ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool IsSameOrInside(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || (path.Length > root.Length && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && (path[root.Length] is '\\' or '/' || root.EndsWith('\\') || root.EndsWith('/')));

    private static bool IsPathException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    private const uint FileShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    private static unsafe uint FinalPathName(SafeFileHandle handle, char[] buffer)
    {
        fixed (char* text = buffer) return GetFinalPathNameByHandleW(handle, text, (uint)buffer.Length, 0);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* filePath, uint length, uint flags);
}
