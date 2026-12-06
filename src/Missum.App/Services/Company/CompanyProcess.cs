using System.Diagnostics;
using System.Text;

namespace Missum.App.Services.Company;

public sealed record CompanyProcessResult(int ExitCode, string Output, string Error, bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

/// <summary>Runs the few fixed programs the host itself needs (git, node) without a shell.</summary>
public static class CompanyProcess
{
    public static async Task<CompanyProcessResult> RunAsync(string executable, IEnumerable<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = new Process { StartInfo = start };
        var output = new StringBuilder();
        var error = new StringBuilder();
        process.OutputDataReceived += (_, line) => { if (line.Data is not null && output.Length < 400_000) output.AppendLine(line.Data); };
        process.ErrorDataReceived += (_, line) => { if (line.Data is not null && error.Length < 100_000) error.AppendLine(line.Data); };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            return new CompanyProcessResult(-1, string.Empty, $"{executable} konnte nicht gestartet werden: {exception.Message}", false);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            return new CompanyProcessResult(-1, output.ToString(), error.ToString(), true);
        }
        process.WaitForExit();
        return new CompanyProcessResult(process.ExitCode, output.ToString(), error.ToString(), false);
    }

    /// <summary>A folder that never exists: hooks of a repository the model can write to never run as Missum.</summary>
    private static readonly string NoHooks = Path.Combine(Path.GetTempPath(), "missum-ohne-git-hooks-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Git as the host uses it: no hooks, no file-system monitor, no network transports, no pager. Model-written
    /// repository content (.git is write-protected by the policy) can therefore not make Missum run code.
    /// </summary>
    public static Task<CompanyProcessResult> GitAsync(string repository, CancellationToken cancellationToken, params string[] arguments) =>
        RunAsync("git", ["-c", "core.autocrlf=false", "-c", "core.quotepath=off", "-c", "core.hooksPath=" + NoHooks, "-c", "core.fsmonitor=false",
            "-c", "protocol.allow=never", "--no-pager", .. arguments], repository, TimeSpan.FromMinutes(5), cancellationToken);
}
