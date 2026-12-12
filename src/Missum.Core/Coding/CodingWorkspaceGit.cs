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
