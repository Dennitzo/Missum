using System.Diagnostics;

namespace Missum.Core.Coding;

public static class CodingWorkspaceGit
{
    /// <summary>Initialize an unversioned workspace without staging, committing or replacing an existing repository.</summary>
    public static async Task EnsureRepositoryAsync(string workspace, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(workspace);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Der Coding-Projektordner existiert nicht.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { await EnsureRepositoryCoreAsync(root, timeout.Token).ConfigureAwait(false); }
        // Git not answering in time is a failure of this check, not the caller's cancellation: it must not end a run as "stopped".
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new IOException("Git hat für den Projektordner nicht rechtzeitig geantwortet."); }
    }

    private static async Task EnsureRepositoryCoreAsync(string root, CancellationToken cancellationToken)
    {
        var probe = await GitAsync(root, ["rev-parse", "--is-inside-work-tree"], cancellationToken).ConfigureAwait(false);
        if (probe.ExitCode == 0 && probe.Output.Trim() == "true") return;
        // Linked worktrees and existing repositories must never be reinitialized on a probe error.
        for (string? parent = root; parent is not null; parent = Path.GetDirectoryName(parent))
            if (File.Exists(Path.Combine(parent, ".git")) || Directory.Exists(Path.Combine(parent, ".git")))
                throw new IOException("Das vorhandene Git-Repository ist nicht zugänglich: " + probe.Error.Trim());
        var initialized = await GitAsync(root, ["init", "--quiet"], cancellationToken).ConfigureAwait(false);
        if (initialized.ExitCode != 0) throw new IOException("Der Coding-Projektordner konnte nicht als Git-Repository initialisiert werden: " + initialized.Error.Trim());
    }

    /// <summary>
    /// Makes Git usable again in a project folder that was moved or renamed, and says in one sentence what it found.
    /// A repository that moved along works as it is; what breaks are the absolute paths that link a working tree and
    /// its repository, which Git repairs itself. A folder that left its repository behind gets a new one when
    /// <paramref name="initialize"/> is set. Nothing is staged, committed or replaced, and no Git setting is changed.
    /// </summary>
    public static async Task<string> RepairMovedAsync(string workspace, bool initialize, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(workspace);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Der Projektordner existiert nicht.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var owner = RepositoryFolder(root);
            if (owner is null)
            {
                if (!initialize) return "Der Ordner hat kein Git-Repository.";
                await EnsureRepositoryCoreAsync(root, timeout.Token).ConfigureAwait(false);
                return "Der Ordner hatte kein Git-Repository; ein neues wurde angelegt.";
            }
            // Rewrites the links between a repository and its working trees in both directions, whichever of them moved.
            await GitAsync(root, ["worktree", "repair"], timeout.Token).ConfigureAwait(false);
            var probe = await GitAsync(root, ["rev-parse", "--is-inside-work-tree"], timeout.Token).ConfigureAwait(false);
            if (probe.ExitCode == 0 && probe.Output.Trim() == "true")
            {
                // The index remembers the files by their old place in time; refreshing spares the first status a full comparison.
                await GitAsync(root, ["update-index", "-q", "--refresh"], timeout.Token).ConfigureAwait(false);
                return owner.Equals(root, StringComparison.OrdinalIgnoreCase)
                    ? "Das Git-Repository des Ordners ist wieder verbunden."
                    : "Der Ordner gehört wieder zum Git-Repository in „" + owner + "“.";
            }
            var reason = probe.Error.Trim();
            return reason.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase)
                ? "Git lehnt den Ordner ab, weil er einem anderen Windows-Konto gehört (safe.directory). Das ist eine Git-Einstellung, die Missum nicht selbst ändert."
                : "Das Git-Repository des Ordners ist nicht zugänglich: " + (reason.Length == 0 ? "Git gab keinen Grund an." : reason);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return "Git hat für den Projektordner nicht rechtzeitig geantwortet."; }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return "Git konnte für den Projektordner nicht geprüft werden: " + exception.Message; }
    }

    private static string? RepositoryFolder(string root)
    {
        for (string? parent = root; parent is not null; parent = Path.GetDirectoryName(parent))
            if (File.Exists(Path.Combine(parent, ".git")) || Directory.Exists(Path.Combine(parent, ".git"))) return parent;
        return null;
    }

    /// <summary>
    /// Repositories of their own below the workspace (a folder in which somebody ran <c>git init</c> or cloned), as
    /// relative paths with forward slashes. Git never stages their files into the outer repository: it records one with
    /// commits as a single link and refuses one without a commit, so whoever captures the workspace handles them apart.
    /// </summary>
    public static IReadOnlyList<string> NestedRepositories(string workspace, CancellationToken cancellationToken = default)
    {
        const int maximum = 200;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var found = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (found.Count < maximum && pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] children;
            try { children = Directory.GetDirectories(directory); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (name is ".git" or "node_modules") continue;
                try { if (File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint)) continue; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
                if (Directory.Exists(Path.Combine(child, ".git")) || File.Exists(Path.Combine(child, ".git")))
                    found.Add(Path.GetRelativePath(root, child).Replace('\\', '/'));
                pending.Push(child);
            }
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    private static async Task<(int ExitCode, string Output, string Error)> GitAsync(string root, string[] arguments, CancellationToken cancellationToken)
    {
        var installedGit = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe");
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() && File.Exists(installedGit) ? installedGit : "git")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY" }) start.Environment.Remove(name);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Git konnte nicht gestartet werden.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }
}
