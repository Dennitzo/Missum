using System.Diagnostics;
using System.Text.Json;
using Missum.Core.Coding;
using Missum.Core.Security;

namespace Missum.Tests;

/// <summary>
/// The hard lock around Missum for everything a company starts: copies by marker files and git identity, links,
/// file URIs and walks are blocked for every path a tool call names; commands run in the normal environment.
/// </summary>
public sealed class HarnessGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "missum-guard-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _missum;
    private readonly string _firma;

    public HarnessGuardTests()
    {
        _missum = Path.Combine(_root, "Missum");
        _firma = Path.Combine(_root, "Firma");
        Directory.CreateDirectory(Path.Combine(_missum, "windows"));
        Directory.CreateDirectory(Path.Combine(_missum, "src"));
        File.WriteAllText(Path.Combine(_missum, "windows", "build-ai-stack.ps1"), "# marker");
        File.WriteAllText(Path.Combine(_missum, "README.md"), "geheim");
        Directory.CreateDirectory(Path.Combine(_missum, ".git", "worktrees", "wt"));
        File.WriteAllText(Path.Combine(_missum, ".git", "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(_firma);
        File.WriteAllText(Path.Combine(_firma, "notiz.txt"), "frei");
    }

    public void Dispose()
    {
        try
        {
            foreach (var link in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories)
                .Where(static directory => File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)).ToArray())
                Directory.Delete(link);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static readonly string[] Echo = ["/d", "/c", "echo hi"];
    private static readonly string[] WriteAndRead = ["/d", "/c", "echo isoliert> ergebnis.txt && type ergebnis.txt"];

    private HarnessGuard Guard() => new([_missum]);

    [Fact]
    public void BlocksTheRepositoryAndFileUrisButNotOtherFolders()
    {
        var guard = Guard();
        Assert.True(guard.IsBlocked(Path.Combine(_missum, "README.md")));
        Assert.True(guard.IsBlocked(Path.Combine(_missum, "src", "neu", "datei.cs")));
        Assert.True(guard.IsBlocked(new Uri(Path.Combine(_missum, "README.md")).AbsoluteUri));
        Assert.True(guard.IsBlocked(Path.Combine(_firma, "..", "Missum", "README.md")));
        Assert.True(guard.IsBlocked("relativ\\pfad.txt"));
        Assert.False(guard.IsBlocked(Path.Combine(_firma, "notiz.txt")));
        Assert.False(guard.IsBlocked(Path.Combine(_firma, "neu", "datei.txt")));
        Assert.True(guard.IsUsableFolder(_firma));
        Assert.False(guard.IsUsableFolder(_root));
        Assert.Throws<UnauthorizedAccessException>(() => guard.Demand(Path.Combine(_missum, "README.md")));
    }

    [Fact]
    public void BlocksCopiesWithMarkerFilesAndWorktreesWithTheSameGitIdentity()
    {
        var copy = Path.Combine(_root, "Kopie");
        Directory.CreateDirectory(Path.Combine(copy, "src", "Missum.App"));
        File.WriteAllText(Path.Combine(copy, "src", "Missum.App", "Missum.App.csproj"), "<Project />");
        var worktree = Path.Combine(_root, "Arbeitskopie");
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: " + Path.Combine(_missum, ".git", "worktrees", "wt") + "\n");
        File.WriteAllText(Path.Combine(_missum, ".git", "worktrees", "wt", "commondir"), "../..\n");
        var build = Path.Combine(_root, "Build");
        Directory.CreateDirectory(build);
        File.WriteAllText(Path.Combine(build, "Missum Labs.dll"), "");
        File.WriteAllText(Path.Combine(build, "Missum.Ai.Contracts.dll"), "");
        var portable = Path.Combine(_root, "Portable");
        Directory.CreateDirectory(Path.Combine(portable, "ExtensionHost"));
        File.WriteAllText(Path.Combine(portable, "Missum Labs.exe"), "");
        File.WriteAllText(Path.Combine(portable, "ExtensionHost", "ExtensionHost.exe"), "");
        var lookalike = Path.Combine(_firma, "Nur Verträge");
        Directory.CreateDirectory(lookalike);
        File.WriteAllText(Path.Combine(lookalike, "Missum.Ai.Contracts.dll"), "");

        var guard = Guard();
        Assert.True(guard.IsBlocked(Path.Combine(copy, "README.md")));
        Assert.True(guard.IsBlocked(Path.Combine(worktree, "src", "x.cs")));
        Assert.True(guard.IsBlocked(Path.Combine(build, "Missum.exe")));
        Assert.True(guard.IsBlocked(Path.Combine(portable, "Assets", "PublicationTool")));
        Assert.False(guard.IsBlocked(Path.Combine(lookalike, "Missum.Ai.Contracts.dll")));
        Assert.True(guard.ContainsBlocked(_root));
        Assert.False(guard.ContainsBlocked(_firma));
    }

    [Fact]
    public void TheRepositoryAroundABuildIsFoundPastTheBuildFolder()
    {
        // A build folder is a copy by its own files; the default roots must still reach the repository above it,
        // from an unpacked build as from the folder of the portable single file.
        var bin = Path.Combine(_missum, "src", "Missum.App", "bin", "x64", "Release", "win-x64");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "Missum Labs.dll"), "");
        File.WriteAllText(Path.Combine(bin, "Missum.Ai.Contracts.dll"), "");
        var portable = Path.Combine(_missum, "artifacts", "portable", "win-x64");
        Directory.CreateDirectory(Path.Combine(portable, "ExtensionHost"));
        File.WriteAllText(Path.Combine(portable, "Missum Labs.exe"), "");
        File.WriteAllText(Path.Combine(portable, "ExtensionHost", "ExtensionHost.exe"), "");

        Assert.Equal(_missum, HarnessGuard.FindSourceUpwards(bin));
        Assert.Equal(_missum, HarnessGuard.FindSourceUpwards(portable));
        Assert.Null(HarnessGuard.FindSourceUpwards(_firma));
        // This test runs from a build inside the repository: the default roots hold the repository, not only the build.
        var repository = HarnessGuard.FindSourceUpwards(AppContext.BaseDirectory);
        Assert.NotNull(repository);
        Assert.True(File.Exists(Path.Combine(repository, "windows", "build-ai-stack.ps1")));
        Assert.True(new HarnessGuard(HarnessGuard.DefaultRoots([])).IsBlocked(Path.Combine(repository, "README.md")));
    }

    [Fact]
    public void ResolvesJunctionsBeforeChecking()
    {
        var link = Path.Combine(_firma, "verknuepfung");
        CreateJunction(link, _missum);
        var guard = Guard();
        Assert.True(guard.IsBlocked(Path.Combine(link, "README.md")));
        Assert.True(guard.IsBlockedEntry(link));
        Assert.True(guard.ContainsBlocked(_firma));
    }

    [Fact]
    public void FindsPathsInToolArguments()
    {
        var arguments = JsonSerializer.SerializeToElement(new
        {
            path = @"..\Missum\README.md",
            items = new[] { "file:///" + _missum.Replace('\\', '/') + "/src" },
            code = "open(r'" + Path.Combine(_missum, "README.md") + "').read()",
            content = Path.Combine(_missum, "README.md"),
            harmless = "image/png",
        });
        var guard = Guard();
        var found = HarnessGuard.MentionedPaths(arguments, _firma, new HashSet<string> { "content" }).ToArray();
        Assert.Contains(found, path => path.EndsWith(@"Missum\README.md", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(path));
        Assert.Contains(found, path => path.StartsWith("file:", StringComparison.OrdinalIgnoreCase));
        // The path and the one written inside the code are the same file: listed once.
        Assert.True(found.Count(guard.IsBlocked) == 2, string.Join(" | ", found.Select(path => path + "=" + guard.IsBlocked(path))));
        Assert.NotNull(guard.FirstBlocked(JsonSerializer.SerializeToElement(new { code = arguments.GetProperty("code").GetString() }), _firma));
        Assert.Null(guard.FirstBlocked(arguments, _firma, new HashSet<string> { "content", "code", "path", "items" }));
        Assert.Null(guard.FirstBlocked(JsonSerializer.SerializeToElement(new { path = "src/app.js", type = "image/png" }), _firma));
    }

    [Fact]
    public async Task CodingToolsOfACompanySessionDenyMissum()
    {
        var guard = Guard();
        var executor = new LocalCodingToolExecutor(_firma, isolation: new CodingIsolation(guard));
        var read = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => executor.ExecuteAsync("coding.read",
            JsonSerializer.SerializeToElement(new { path = Path.Combine(_missum, "README.md") })));
        Assert.Equal(HarnessGuard.DeniedMessage, read.Message);
        var listed = await executor.ExecuteAsync("coding.list", JsonSerializer.SerializeToElement(new { path = _root }));
        Assert.DoesNotContain("Missum", listed.GetProperty("entries").GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("notiz.txt", listed.GetProperty("entries").GetRawText(), StringComparison.Ordinal);
        Assert.Throws<UnauthorizedAccessException>(() => new LocalCodingToolExecutor(_missum, isolation: new CodingIsolation(guard)));
        // The user's own sessions keep working as before: no lock.
        var own = await new LocalCodingToolExecutor(_missum).ExecuteAsync("coding.read",
            JsonSerializer.SerializeToElement(new { path = "README.md" }));
        Assert.Contains("geheim", own.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void AManuscriptIsCheckedByItsLinksNotByItsFormulas()
    {
        var guard = Guard();
        var blocked = Path.Combine(_missum, "README.md");
        var text = "Sei $a:\\mathbb{R}\\to\\mathbb{R}$ und $q:\\qquad U:\\Sigma$.\n![Bild](figures/a.png) [Quelle](https://example.org/x) [Anker](#kapitel)\n"
            + "[Datei](<" + blocked + ">)\n<img src=\"figures/b.png\">\n[ref]: figures/c.png\n";
        var targets = Missum.App.Services.LocalToolBroker.ManuscriptTargets(text);
        Assert.Equal(["figures/a.png", "https://example.org/x", blocked, "figures/b.png", "figures/c.png"], targets);
        // The formulas alone refer to nothing; the link into Missum is what the check finds.
        Assert.Empty(Missum.App.Services.LocalToolBroker.ManuscriptTargets("Sei $a:\\mathbb{R}\\to\\mathbb{R}$, $F:\\mathbb{C}$."));
        Assert.Null(guard.FirstBlocked(JsonSerializer.SerializeToElement(targets.Where(target => target != blocked)), _firma));
        Assert.NotNull(guard.FirstBlocked(JsonSerializer.SerializeToElement(targets), _firma));
    }

    [Fact]
    public async Task CommandsOfACompanySessionRunInTheNormalEnvironmentBehindThePathCheck()
    {
        if (!OperatingSystem.IsWindows()) return;
        var guard = Guard();
        var executor = new LocalCodingToolExecutor(_firma, isolation: new CodingIsolation(guard));
        var echo = await executor.ExecuteAsync("coding.command", JsonSerializer.SerializeToElement(new
        {
            executable = "cmd.exe", arguments = WriteAndRead,
        }));
        Assert.True(echo.GetProperty("success").GetBoolean(), echo.GetRawText());
        Assert.Contains("isoliert", echo.GetProperty("stdout").GetString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_firma, "ergebnis.txt")));

        // PowerShell works as in every other session: it stands in the project folder, relative paths resolve and
        // programs it starts answer with output and exit code.
        var shell = await executor.ExecuteAsync("coding.command", JsonSerializer.SerializeToElement(new
        {
            executable = "powershell.exe", arguments = ShellProbe,
        }));
        Assert.True(shell.GetProperty("success").GetBoolean(), shell.GetRawText());
        var answer = shell.GetProperty("stdout").GetString() ?? "";
        Assert.Contains(Path.GetFileName(_firma), answer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("frei", answer, StringComparison.Ordinal);
        Assert.Contains("nativ exit=0", answer, StringComparison.Ordinal);

        // A path in the arguments is denied before anything starts, without naming the place.
        var named = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => executor.ExecuteAsync("coding.command",
            JsonSerializer.SerializeToElement(new { executable = "cmd.exe", arguments = new[] { "/d", "/c", "type", Path.Combine(_missum, "README.md") } })));
        Assert.Equal(HarnessGuard.DeniedMessage, named.Message);
        // So is a program inside Missum.
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(_missum, "werkzeug.exe"));
        var program = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => executor.ExecuteAsync("coding.command",
            JsonSerializer.SerializeToElement(new { executable = Path.Combine(_missum, "werkzeug.exe"), arguments = Echo })));
        Assert.Equal(HarnessGuard.DeniedMessage, program.Message);

        // Nothing in the command's environment points at Missum: its own variables and blocked places are left out.
        var variable = "MISSUM_GUARD_TEST_" + Guid.NewGuid().ToString("N")[..8];
        var pointer = "GUARDTEST_" + Guid.NewGuid().ToString("N")[..8];
        Environment.SetEnvironmentVariable(variable, "sichtbar");
        Environment.SetEnvironmentVariable(pointer, Path.Combine(_missum, "src"));
        try
        {
            var set = await executor.ExecuteAsync("coding.command", JsonSerializer.SerializeToElement(new
            {
                executable = "cmd.exe", arguments = ShowEnvironment,
            }));
            var shown = set.GetProperty("stdout").GetString() ?? "";
            Assert.Contains("SystemRoot=", shown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(variable, shown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(pointer, shown, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(pointer, null);
        }
    }

    private static readonly string[] ShellProbe =
    [
        "-NoProfile", "-Command",
        "(Get-Location).Path; Get-Content .\\notiz.txt; $o = cmd.exe /c echo nativ; \"$o exit=$LASTEXITCODE\"",
    ];
    private static readonly string[] ShowEnvironment = ["/d", "/c", "set"];

    private static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.WaitForExit();
        Assert.True(Directory.Exists(link), "Die Verzeichnisverknüpfung wurde nicht angelegt.");
    }
}
