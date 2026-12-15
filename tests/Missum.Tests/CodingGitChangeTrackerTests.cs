using Missum.Core.Coding;
using System.Diagnostics;

namespace Missum.Tests;

public sealed class CodingGitChangeTrackerTests
{
    [Fact]
    public async Task ScienceWorkspaceTracksPublicationBinaryAndPythonSourceInTheSameOverview()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "science-workspace")).FullName;
        await CodingWorkspaceGit.EnsureRepositoryAsync(workspace);
        using var tracker = new CodingGitChangeTracker(workspace, Path.Combine(environment.Directory, "receipt"));
        Assert.Empty((await tracker.InitializeAsync()).Files);
        var science = Directory.CreateDirectory(Path.Combine(workspace, "Science", "research-test")).FullName;
        await File.WriteAllTextAsync(Path.Combine(science, "simulation.py"), "import math\nprint(math.pi)\n");
        await File.WriteAllBytesAsync(Path.Combine(science, "Publikation.pdf"), [37, 80, 68, 70, 45, 0, 255]);
        var snapshot = await tracker.RefreshAsync();
        Assert.False(snapshot.IsPartial);
        var python = Assert.Single(snapshot.Files, file => file.Path.EndsWith("simulation.py", StringComparison.Ordinal));
        Assert.Contains("+import math", python.Diff, StringComparison.Ordinal); Assert.Equal(2, python.AddedLines);
        var pdf = Assert.Single(snapshot.Files, file => file.Path.EndsWith("Publikation.pdf", StringComparison.Ordinal));
        Assert.True(pdf.IsBinary); Assert.Contains("Binary files", pdf.Diff, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackedAssetsBuildFoldersAndVeryLargeFilesOfAGameProjectAreNotCopiedIntoTheComparison()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "game")).FullName;
        async Task WriteAsync(string relative, string text)
        {
            var path = Path.Combine(workspace, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text);
        }
        void Large(string relative)
        {
            // Sparse on disk: the comparison must leave it out by its size without reading it.
            using var stream = new FileStream(Path.Combine(workspace, relative), FileMode.Create, FileAccess.Write);
            stream.SetLength(CodingBinaryAssetFilter.LargeFileBytes + 1);
        }
        await WriteAsync("Spiel.uproject", "{}");
        await WriteAsync("Config/DefaultGame.ini", "[Spiel]\nName=Alt\n");
        await WriteAsync("NOTIZ.md", "Plan\n");
        await WriteAsync("Content/Wald/Baum.uasset", "asset");
        await WriteAsync("Content/Karte.UMAP", "map");
        await WriteAsync("Content/Wald/Hinweis.txt", "Text neben den Assets\n");
        await WriteAsync("Intermediate/Build/x.obj", "obj");
        await WriteAsync("Saved/Logs/Spiel.log", "log");
        await WriteAsync("DerivedDataCache/a.bin", "ddc");
        // The same folder names outside an Unreal project are ordinary folders.
        await WriteAsync("Werkzeuge/Saved/liste.txt", "bleibt\n");
        await WriteAsync(".gitignore", "Ignoriert.bin\n");
        Large("Film.bin");
        Large("Ignoriert.bin");
        await CodingWorkspaceGit.EnsureRepositoryAsync(workspace);
        // An asset the user's own repository tracks is left out all the same.
        await GitAsync(workspace, ["add", "--force", "Content/Wald/Baum.uasset"]);

        var storage = Path.Combine(environment.Directory, "run");
        using var tracker = new CodingGitChangeTracker(workspace, storage);
        Assert.Empty((await tracker.InitializeAsync()).Files);
        var captured = (await GitTextAsync(workspace, ["--git-dir=" + Path.Combine(storage, "git-comparison"), "ls-tree", "-r", "--name-only", "refs/missum/baseline"]))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([".gitignore", "Config/DefaultGame.ini", "Content/Wald/Hinweis.txt", "NOTIZ.md", "Spiel.uproject", "Werkzeuge/Saved/liste.txt"], captured);
        Assert.True(new DirectoryInfo(storage).EnumerateFiles("*", SearchOption.AllDirectories).Sum(static file => file.Length) < 1024 * 1024);

        // Work on assets and build output does not show up; text beside them does.
        await WriteAsync("Content/Wald/Baum.uasset", "asset geändert");
        await WriteAsync("Content/Wald/Neu.uasset", "neu");
        await WriteAsync("Saved/Logs/Zweites.log", "log");
        await WriteAsync("Config/DefaultGame.ini", "[Spiel]\nName=Neu\n");
        await WriteAsync("Content/Wald/Hinweis.txt", "Text geändert\n");
        var changes = await tracker.RefreshAsync();
        Assert.Equal(["Config/DefaultGame.ini", "Content/Wald/Hinweis.txt"], changes.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));
        Assert.Equal("asset geändert", await File.ReadAllTextAsync(Path.Combine(workspace, "Content", "Wald", "Baum.uasset")));
    }

    [Fact]
    public async Task GitDiffTracksNewEditedDeletedAndRevertedFilesWithoutChangingUserIndex()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, "source.txt"), "before\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "deleted.txt"), "deleted\n");
        await CodingWorkspaceGit.EnsureRepositoryAsync(workspace);
        await GitAsync(workspace, ["add", "source.txt"]);
        var index = await File.ReadAllBytesAsync(Path.Combine(workspace, ".git", "index"));
        using var tracker = new CodingGitChangeTracker(workspace, Path.Combine(environment.Directory, "run"));
        Assert.Empty((await tracker.InitializeAsync()).Files);
        await File.WriteAllTextAsync(Path.Combine(workspace, "source.txt"), "after\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "new file.txt"), "new\n");
        File.Delete(Path.Combine(workspace, "deleted.txt"));
        var changes = await tracker.RefreshAsync();
        Assert.False(changes.IsPartial);
        Assert.Equal(3, changes.Files.Count);
        var edit = Assert.Single(changes.Files, file => file.Path == "source.txt");
        Assert.Equal(1, edit.AddedLines);
        Assert.Equal(1, edit.RemovedLines);
        Assert.Contains("diff --git", edit.Diff);
        Assert.Contains("-before", edit.Diff);
        Assert.Contains("+after", edit.Diff);
        Assert.Equal(index, await File.ReadAllBytesAsync(Path.Combine(workspace, ".git", "index")));
        await File.WriteAllTextAsync(Path.Combine(workspace, "source.txt"), "before\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "deleted.txt"), "deleted\n");
        File.Delete(Path.Combine(workspace, "new file.txt"));
        Assert.Empty((await tracker.RefreshAsync()).Files);
    }

    [Fact]
    public async Task RepositoriesInsideTheWorkspaceAreTrackedAsOrdinaryFolders()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        await CodingWorkspaceGit.EnsureRepositoryAsync(workspace);
        // One project with a commit, one in which "git init" ran and nothing was committed yet.
        var committed = Directory.CreateDirectory(Path.Combine(workspace, "Forschung", "Mit Commit")).FullName;
        var unborn = Directory.CreateDirectory(Path.Combine(workspace, "Forschung", "Ohne Commit")).FullName;
        foreach (var repository in new[] { committed, unborn }) await GitAsync(repository, ["init", "--quiet"]);
        await File.WriteAllTextAsync(Path.Combine(committed, "notes.md"), "alt\n");
        await File.WriteAllTextAsync(Path.Combine(committed, ".gitignore"), "*.log\n");
        await GitAsync(committed, ["add", "."]);
        await GitAsync(committed, ["-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "start"]);
        await File.WriteAllTextAsync(Path.Combine(unborn, "plan.md"), "plan\n");
        Assert.Equal(["Forschung/Mit Commit", "Forschung/Ohne Commit"], CodingWorkspaceGit.NestedRepositories(workspace));

        var storage = Path.Combine(environment.Directory, "run");
        using var tracker = new CodingGitChangeTracker(workspace, storage);
        Assert.Empty((await tracker.InitializeAsync()).Files);
        await File.WriteAllTextAsync(Path.Combine(committed, "notes.md"), "alt\nneu\n");
        await File.WriteAllTextAsync(Path.Combine(committed, "debug.log"), "ignored\n");
        await File.WriteAllTextAsync(Path.Combine(unborn, "plan.md"), "plan\nschritt\n");
        await File.WriteAllTextAsync(Path.Combine(unborn, "new.txt"), "new\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "top.txt"), "top\n");
        var changes = await tracker.RefreshAsync();
        Assert.False(changes.IsPartial);
        Assert.Equal(["Forschung/Mit Commit/notes.md", "Forschung/Ohne Commit/new.txt", "Forschung/Ohne Commit/plan.md", "top.txt"],
            changes.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));
        Assert.Contains("+neu", changes.Files.Single(static file => file.Path.EndsWith("notes.md", StringComparison.Ordinal)).Diff, StringComparison.Ordinal);
        Assert.Equal("added", changes.Files.Single(static file => file.Path.EndsWith("new.txt", StringComparison.Ordinal)).Kind);
        // A file removed inside a nested repository is a deletion, and a resumed run keeps the same baseline.
        File.Delete(Path.Combine(unborn, "plan.md"));
        using var resumed = new CodingGitChangeTracker(workspace, storage);
        var later = await resumed.LoadExistingAsync();
        Assert.Equal("deleted", later.Files.Single(static file => file.Path.EndsWith("plan.md", StringComparison.Ordinal)).Kind);
        Assert.Equal(4, later.Files.Count);
    }

    [Fact]
    public async Task AnIgnoredRepositoryInsideTheWorkspaceDoesNotBreakTheOverview()
    {
        // A Lean project: ".lake/packages" holds cloned repositories and the project's .gitignore leaves ".lake" out.
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        await CodingWorkspaceGit.EnsureRepositoryAsync(workspace);
        await File.WriteAllTextAsync(Path.Combine(workspace, ".gitignore"), ".lake\n");
        var package = Directory.CreateDirectory(Path.Combine(workspace, "work", "lean", ".lake", "packages", "mathlib")).FullName;
        await GitAsync(package, ["init", "--quiet"]);
        await File.WriteAllTextAsync(Path.Combine(package, "Basic.lean"), "alt\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "work", "lean", "Satz.lean"), "theorem a : True := trivial\n");
        Assert.Equal(["work/lean/.lake/packages/mathlib"], CodingWorkspaceGit.NestedRepositories(workspace));

        using var tracker = new CodingGitChangeTracker(workspace, Path.Combine(environment.Directory, "run"));
        var start = await tracker.InitializeAsync();
        Assert.False(start.IsPartial);
        Assert.Empty(start.Files);
        await File.WriteAllTextAsync(Path.Combine(package, "Basic.lean"), "alt\nneu\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "work", "lean", "Satz.lean"), "theorem a : True := trivial\ntheorem b : True := trivial\n");
        var changes = await tracker.RefreshAsync();
        Assert.False(changes.IsPartial);
        Assert.Null(changes.Notice);
        // The ignored package stays out, the project's own file is listed with its lines.
        var file = Assert.Single(changes.Files);
        Assert.Equal("work/lean/Satz.lean", file.Path);
        Assert.Equal(1, file.AddedLines);
    }

    [Fact]
    public async Task RestartPreservesRunStartAndNextRunStartsEmpty()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        var storage = Path.Combine(environment.Directory, "run");
        var path = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(path, "original\n");
        using (var initial = new CodingGitChangeTracker(workspace, storage)) await initial.InitializeAsync();
        await File.WriteAllTextAsync(path, "changed\n");
        using (var resumed = new CodingGitChangeTracker(workspace, storage))
            Assert.Contains("-original", Assert.Single((await resumed.LoadExistingAsync()).Files).Diff);
        using var next = new CodingGitChangeTracker(workspace, Path.Combine(environment.Directory, "next"));
        Assert.Empty((await next.InitializeAsync()).Files);
    }

    [Fact]
    public async Task LargeWorkspaceAndTextFilesHaveNoOldSnapshotLimits()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        await using (var large = File.Create(Path.Combine(workspace, "data.bin"))) large.SetLength(65L * 1024 * 1024);
        var path = Path.Combine(workspace, "large.txt");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("content line\n", 200_000)));
        using var tracker = new CodingGitChangeTracker(workspace, Path.Combine(environment.Directory, "run"));
        Assert.False((await tracker.InitializeAsync()).IsPartial);
        await File.AppendAllTextAsync(path, "new final line\n");
        var changes = await tracker.RefreshAsync();
        Assert.False(changes.IsPartial);
        var file = Assert.Single(changes.Files);
        Assert.Equal(1, file.AddedLines);
        Assert.Contains("+new final line", file.Diff);
    }

    [Fact]
    public async Task CorruptReusableIndexIsRebuiltWithoutChangingBaselineOrMissingEdits()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        var storage = Path.Combine(environment.Directory, "run");
        var source = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(source, "original\n");
        using (var tracker = new CodingGitChangeTracker(workspace, storage))
        {
            await tracker.InitializeAsync();
            Assert.Empty((await tracker.RefreshAsync()).Files);
            Assert.True(File.Exists(Path.Combine(storage, "capture.index")));
        }
        var baseline = await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json"));
        await File.WriteAllTextAsync(Path.Combine(storage, "capture.index"), "corrupt cache");
        await File.WriteAllTextAsync(source, "changed\n");
        using var resumed = new CodingGitChangeTracker(workspace, storage);
        var snapshot = await resumed.LoadExistingAsync();
        Assert.Contains("-original", Assert.Single(snapshot.Files).Diff);
        Assert.Contains("+changed", snapshot.Files[0].Diff);
        Assert.Equal(baseline, await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json")));
        Assert.Equal("DIRC", System.Text.Encoding.ASCII.GetString((await File.ReadAllBytesAsync(Path.Combine(storage, "capture.index")))[..4]));
        Assert.Empty(Directory.EnumerateFiles(storage, ".git-index-*"));
    }

    [Fact]
    public async Task LargeGeneratedJsonKeepsExactCountsWithoutMaterializingAnUnboundedDiff()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        using var tracker = new CodingGitChangeTracker(workspace, Path.Combine(environment.Directory, "run"));
        await tracker.InitializeAsync();
        var data = "{\"samples\":\"" + new string('1', 2 * 1024 * 1024) + "\"}\n";
        await File.WriteAllTextAsync(Path.Combine(workspace, "large.json"), data);
        await File.WriteAllTextAsync(Path.Combine(workspace, "source.py"), "print('control')\n");
        var snapshot = await tracker.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(snapshot.IsPartial);
        var large = Assert.Single(snapshot.Files, file => file.Path == "large.json");
        Assert.True(large.DiffTruncated);
        Assert.Equal(1, large.AddedLines);
        Assert.Equal(0, large.RemovedLines);
        Assert.True(large.Diff.Length <= CodingGitChangeTracker.MaximumFileDiffCharacters);
        Assert.DoesNotContain(new string('1', CodingGitChangeTracker.MaximumDiffLineCharacters), large.Diff);
        Assert.Contains("+print('control')", Assert.Single(snapshot.Files, file => file.Path == "source.py").Diff);
        Assert.Equal(data, await File.ReadAllTextAsync(Path.Combine(workspace, "large.json")));
        Assert.NotNull(snapshot.Notice);
    }

    [Fact]
    public async Task AggregatePreviewBudgetRetainsAllFileAndLineCounts()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        using var tracker = new CodingGitChangeTracker(workspace, Path.Combine(environment.Directory, "run"));
        await tracker.InitializeAsync();
        var content = string.Concat(Enumerable.Repeat("scientific sample value\n", 4000));
        for (var index = 0; index < 8; index++)
            await File.WriteAllTextAsync(Path.Combine(workspace, $"samples-{index}.txt"), content);
        var snapshot = await tracker.RefreshAsync();
        Assert.True(snapshot.IsPartial);
        Assert.Equal(8, snapshot.Files.Count);
        Assert.All(snapshot.Files, file =>
        {
            Assert.Equal(4000, file.AddedLines);
            Assert.True(file.Diff.Length <= CodingGitChangeTracker.MaximumFileDiffCharacters);
        });
        Assert.True(snapshot.Files.Sum(file => file.Diff.Length) <= CodingGitChangeTracker.MaximumTotalDiffCharacters);
        Assert.Contains(snapshot.Files, file => file.DiffTruncated);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tracker.RefreshAsync(cancellation.Token));
    }

    [Fact]
    public async Task ConcurrentTrackerInstancesKeepOneBaselineAndUsePrivateIndicesWithoutDeletingAnExistingLock()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var storage = Path.Combine(environment.Directory, "receipt");
        var source = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(source, "original\n");
        var trackers = Enumerable.Range(0, 8).Select(_ => new CodingGitChangeTracker(workspace, storage)).ToArray();
        try
        {
            var initial = await Task.WhenAll(trackers.Select(tracker => tracker.InitializeAsync()));
            Assert.All(initial, snapshot => Assert.Empty(snapshot.Files));
            var manifest = await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json"));
            var stale = Path.Combine(storage, "git-comparison", "index.lock");
            await File.WriteAllTextAsync(stale, "existing lock must stay intact");
            await File.WriteAllTextAsync(source, "changed\n");
            var results = await Task.WhenAll(trackers.Select(tracker => tracker.RefreshAsync()));
            Assert.All(results, snapshot =>
            {
                Assert.False(snapshot.IsPartial);
                var change = Assert.Single(snapshot.Files);
                Assert.Contains("-original", change.Diff, StringComparison.Ordinal);
                Assert.Contains("+changed", change.Diff, StringComparison.Ordinal);
            });
            Assert.Equal(manifest, await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json")));
            Assert.Equal("existing lock must stay intact", await File.ReadAllTextAsync(stale));
            Assert.Empty(Directory.EnumerateFiles(storage, ".git-index-*"));
        }
        finally { foreach (var tracker in trackers) tracker.Dispose(); }
    }

    [Fact]
    public async Task RestartIgnoresTheOldComparisonIndexLockAndRetainsTheOriginalTree()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var storage = Path.Combine(environment.Directory, "receipt");
        var source = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(source, "original\n");
        using (var initial = new CodingGitChangeTracker(workspace, storage)) await initial.InitializeAsync();
        var manifest = await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json"));
        var stale = Path.Combine(storage, "git-comparison", "index.lock");
        await File.WriteAllBytesAsync(stale, []);
        await File.WriteAllTextAsync(source, "after restart\n");
        using var resumed = new CodingGitChangeTracker(workspace, storage);
        var snapshot = await resumed.LoadExistingAsync();
        Assert.Contains("-original", Assert.Single(snapshot.Files).Diff, StringComparison.Ordinal);
        Assert.Contains("+after restart", snapshot.Files[0].Diff, StringComparison.Ordinal);
        Assert.True(File.Exists(stale));
        Assert.Equal(manifest, await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json")));
        Assert.Empty(Directory.EnumerateFiles(storage, ".git-index-*"));
    }

    [Fact]
    public async Task CancellingAnActiveGitFilterWaitsForItsExitAndCleansOnlyItsPrivateIndex()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "project")).FullName;
        var storage = Path.Combine(environment.Directory, "receipt");
        var source = Path.Combine(workspace, "source.txt");
        await File.WriteAllTextAsync(source, "original\n");
        using var tracker = new CodingGitChangeTracker(workspace, storage);
        await tracker.InitializeAsync();
        var manifest = await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json"));
        var retainedIndex = await File.ReadAllBytesAsync(Path.Combine(storage, "capture.index"));
        var filterReady = Path.Combine(storage, "filter-ready");
        // Signal only after the slow filter child has been spawned. An index
        // lock alone precedes the filter and can race a later process fork.
        await File.AppendAllTextAsync(Path.Combine(storage, "git-comparison", "config"),
            "\n[filter \"missum-cancel-test\"]\n clean = \"sleep 20 & child=$!; printf %s $child > ../receipt/filter-ready; wait $child; cat\"\n required = true\n");
        var attributes = Path.Combine(workspace, ".gitattributes");
        await File.WriteAllTextAsync(attributes, "*.txt filter=missum-cancel-test\n");
        await File.WriteAllTextAsync(source, "cancelled capture\n");
        using var cancellation = new CancellationTokenSource();
        var refresh = tracker.RefreshAsync(cancellation.Token);
        try
        {
            var deadline = Stopwatch.StartNew();
            while ((!File.Exists(filterReady) || new FileInfo(filterReady).Length == 0
                    || !Directory.EnumerateFiles(storage, ".git-index-*.lock").Any())
                   && deadline.Elapsed < TimeSpan.FromSeconds(30))
                await Task.Delay(20);
            Assert.True(File.Exists(filterReady), "The filter must spawn its slow child before cancellation.");
            Assert.Matches("^[0-9]+$", await File.ReadAllTextAsync(filterReady));
            Assert.NotEmpty(Directory.EnumerateFiles(storage, ".git-index-*.lock"));
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await cancellation.CancelAsync();
            try { await refresh.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
        }
        Assert.Empty(Directory.EnumerateFiles(storage, ".git-index-*"));
        Assert.Equal(manifest, await File.ReadAllBytesAsync(Path.Combine(storage, "git-baseline.json")));
        Assert.Equal(retainedIndex, await File.ReadAllBytesAsync(Path.Combine(storage, "capture.index")));
        File.Delete(filterReady);
        File.Delete(attributes);
        var recovered = await tracker.RefreshAsync();
        Assert.Contains("-original", Assert.Single(recovered.Files).Diff, StringComparison.Ordinal);
        Assert.Contains("+cancelled capture", recovered.Files[0].Diff, StringComparison.Ordinal);
    }

    private static async Task<string> GitTextAsync(string workspace, string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.quotePath=false");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    private static async Task GitAsync(string workspace, string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }
}
