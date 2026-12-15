using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Missum.Core.Coding;

/// <summary>Persistent per-run Git trees, using an isolated repository/index outside the workspace.</summary>
public sealed class CodingGitChangeTracker : IDisposable
{
    public const int MaximumFileDiffCharacters = 64 * 1024;
    public const int MaximumTotalDiffCharacters = 240 * 1024;
    public const int MaximumDiffLineCharacters = 4096;
    private const int MaximumCommandOutputCharacters = 16 * 1024 * 1024;
    private const int MaximumErrorCharacters = 64 * 1024;
    private const int MaximumNestedRepositoryFiles = 20_000;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RepositoryGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string _workspace;
    private readonly string _storage;
    private readonly string _repository;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _repositoryGate;
    private string? _baseline;
    private string? _lastTree;
    private CodingWorkspaceChangesSnapshot? _last;
    private CodingGeneratedArtifactFilter _generated = CodingGeneratedArtifactFilter.Empty;
    private CodingBinaryAssetFilter _assets = CodingBinaryAssetFilter.Empty;
    private long _assetsDiscovered = long.MinValue;
    // The overview is refreshed every few seconds; the folders are walked for bulk files far less often.
    private static readonly TimeSpan AssetDiscoveryInterval = TimeSpan.FromSeconds(30);

    private bool IsLeftOut(string path) => _generated.IsExcluded(path) || _assets.IsExcluded(path);

    public CodingGitChangeTracker(string workspace, string storage)
    {
        _workspace = Path.GetFullPath(workspace);
        _storage = Path.GetFullPath(storage);
        _repository = Path.Combine(_storage, "git-comparison");
        _repositoryGate = RepositoryGates.GetOrAdd(_repository, static _ => new SemaphoreSlim(1, 1));
        foreach (var path in new[] { _workspace, _repository })
            for (string? ancestor = path; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                if ((Directory.Exists(ancestor) || File.Exists(ancestor)) && File.GetAttributes(ancestor).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Verknüpfte Vergleichsverzeichnisse werden nicht verfolgt.");
        if (_storage.Equals(_workspace, StringComparison.OrdinalIgnoreCase)
            || _storage.StartsWith(Path.TrimEndingDirectorySeparator(_workspace) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Der Git-Vergleichsspeicher muss außerhalb des Workspaces liegen.");
    }

    public Task<CodingWorkspaceChangesSnapshot> InitializeAsync(CancellationToken cancellationToken = default) => StartAsync(false, cancellationToken);
    /// <summary>The stored baseline of a run, as it is: a finished run's history never gets a new one (throws without it).</summary>
    public Task<CodingWorkspaceChangesSnapshot> LoadExistingAsync(CancellationToken cancellationToken = default) => StartAsync(true, cancellationToken, strict: true);
    /// <summary>A run that goes on: its stored baseline, or one taken now when it has none it can use (see <see cref="LateBaselineNotice"/>).</summary>
    public Task<CodingWorkspaceChangesSnapshot> ContinueAsync(CancellationToken cancellationToken = default) => StartAsync(true, cancellationToken);

    private async Task<CodingWorkspaceChangesSnapshot> StartAsync(bool resume, CancellationToken cancellationToken, bool strict = false)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _repositoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await StartCoreAsync(resume, strict, cancellationToken).ConfigureAwait(false); }
            finally { _repositoryGate.Release(); }
        }
        finally { _gate.Release(); }
    }

    private async Task<CodingWorkspaceChangesSnapshot> StartCoreAsync(bool resume, bool strict, CancellationToken cancellationToken)
    {
        var manifest = Path.Combine(_storage, "git-baseline.json");
        var usable = false;
        if (File.Exists(manifest))
        {
            // A baseline that cannot be read any more (a damaged file, a tree that is gone) is taken again below like a
            // missing one: the overview goes on from now instead of failing for every continuation of the run.
            try
            {
                var saved = JsonSerializer.Deserialize<GitBaseline>(await File.ReadAllTextAsync(manifest, cancellationToken).ConfigureAwait(false));
                if (saved is not null && string.Equals(saved.Workspace, _workspace, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(saved.Tree) && saved.Tree.Length is 40 or 64 && saved.Tree.All(char.IsAsciiHexDigit))
                {
                    await GitAsync(["cat-file", "-e", saved.Tree + "^{tree}"], cancellationToken).ConfigureAwait(false);
                    _baseline = saved.Tree;
                    _late = saved.Late;
                    usable = true;
                }
            }
            catch (Exception exception) when (!strict && exception is IOException or JsonException) { }
            if (!usable && strict) throw new IOException("Ungültiger Git-Ausgangsstand.");
            if (!usable) resume = true;
        }
        else if (strict)
            throw new IOException("Für diesen älteren oder unterbrochenen Lauf fehlt der Git-Ausgangsstand. Ein neuer Lauf erfasst einen vollständigen Git-Vergleich.");
        if (usable) await CodingWorkspaceGit.EnsureRepositoryAsync(_workspace, cancellationToken).ConfigureAwait(false);
        else
        {
            // The run has no baseline although it began before: its first capture was interrupted or failed (the run
            // was stopped while its files were taken, the app closed, an older version could not capture the project).
            // An overview that stays empty for every continuation helps nobody: the baseline is taken now, and the
            // overview says that it shows the changes since then.
            _late = resume || File.Exists(Path.Combine(_storage, "git-capture-started"));
            await CodingWorkspaceGit.EnsureRepositoryAsync(_workspace, cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(_storage);
            if (_late) RemoveUnfinishedCapture();
            await File.WriteAllTextAsync(Path.Combine(_storage, "git-capture-started"), _workspace, cancellationToken).ConfigureAwait(false);
            await GitAsync(["init", "--bare", "--quiet", _repository], cancellationToken, isolated: false).ConfigureAwait(false);
            _baseline = await CaptureTreeAsync(cancellationToken).ConfigureAwait(false);
            // A private ref keeps the original tree reachable, independently of user commits/GC.
            await GitAsync(["update-ref", "refs/missum/baseline", _baseline], cancellationToken).ConfigureAwait(false);
            var temporary = manifest + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new GitBaseline(_workspace, _baseline, _late)), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, manifest, overwrite: true);
            _lastTree = _baseline;
            return _last = new([], false, _late ? LateBaselineNotice : null, 0, DateTimeOffset.UtcNow);
        }
        return await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<CodingWorkspaceChangesSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _repositoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await RefreshCoreAsync(cancellationToken).ConfigureAwait(false); }
            finally { _repositoryGate.Release(); }
        }
        finally { _gate.Release(); }
    }

    private async Task<string> CaptureTreeAsync(CancellationToken cancellationToken)
    {
        // Each capture owns its complete index transaction. An index.lock left
        // by an old process in the bare repository is neither reused nor deleted.
        var index = Path.Combine(_storage, $".git-index-{Guid.NewGuid():N}");
        var cachedIndex = Path.Combine(_storage, "capture.index");
        try
        {
            _generated = CodingGeneratedArtifactFilter.Discover(_workspace, cancellationToken);
            // Packed assets, build folders and very large files are not copied: a game project carries tens of
            // gigabytes of them, and the run would wait minutes for a copy nobody reads as a difference.
            if (_assetsDiscovered == long.MinValue || Stopwatch.GetElapsedTime(_assetsDiscovered) > AssetDiscoveryInterval)
            {
                _assets = CodingBinaryAssetFilter.Discover(_workspace, cancellationToken);
                _assetsDiscovered = Stopwatch.GetTimestamp();
            }
            if (File.Exists(cachedIndex))
            {
                // Keep Git's file stat cache between refreshes. Rebuilding an empty
                // index every two seconds rehashed all unchanged simulation data.
                // Every operation still uses its own disposable private index.
                File.Copy(cachedIndex, index, overwrite: false);
                try
                {
                    _ = await GitAsync(["ls-files", "-z", "--cached"], cancellationToken, index: index).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // The cache is only an optimization, never the immutable
                    // baseline. A corrupt index is reconstructed from the workspace.
                    File.Delete(index);
                }
            }
            // A repository of its own inside the workspace is captured as the folder of files it is. Left to
            // "git add", one with commits becomes a single link that hides its changes, and one without a commit
            // fails the whole capture.
            var nested = CodingWorkspaceGit.NestedRepositories(_workspace, cancellationToken);
            string[] outside = [.. _generated.ExcludedPaths, .. _assets.ExcludedPaths, .. nested];
            if (File.Exists(index) && outside.Length > 0)
                await GitAsync(["rm", "--cached", "--force", "-r", "--ignore-unmatch", "--pathspec-from-file=-", "--pathspec-file-nul"],
                    cancellationToken, input: string.Join('\0', outside) + "\0", index: index).ConfigureAwait(false);
            // An index kept from before this rule still lists the packed assets.
            if (File.Exists(index))
                await GitAsync(["rm", "--cached", "--force", "-r", "--ignore-unmatch", "--pathspec-from-file=-", "--pathspec-file-nul"],
                    cancellationToken, input: string.Join('\0', CodingBinaryAssetFilter.AssetPathspecs(exclude: false)) + "\0", index: index,
                    literalPathspecs: false).ConfigureAwait(false);
            // Git applies .gitignore; unlike a normal git diff, this also captures new files.
            var capture = new List<string> { "." };
            // "git add" fails when an excluded path is ignored as well (a Lean ".lake" folder, a vendored repository):
            // what the user's ignore rules already leave out is not named again.
            var ignoredOutside = outside.Length == 0 ? [] : (await GitCaptureAsync(["check-ignore", "-z", "--stdin", "--no-index"],
                cancellationToken, input: string.Join('\0', outside) + "\0", index: index, literalPathspecs: false, acceptedExitCode: 1).ConfigureAwait(false))
                .Text.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            capture.AddRange(outside.Where(path => !ignoredOutside.Contains(path)).Select(path => ":(top,exclude,literal)" + path));
            capture.AddRange(CodingBinaryAssetFilter.AssetPathspecs(exclude: true));
            await GitAsync(["add", "--all", "--pathspec-from-file=-", "--pathspec-file-nul"], cancellationToken,
                input: string.Join('\0', capture) + "\0", index: index, literalPathspecs: false).ConfigureAwait(false);
            // A repository the user's rules ignore (the packages of a Lean ".lake" folder) is not hashed either.
            await AddNestedRepositoriesAsync([.. nested.Where(path => !ignoredOutside.Contains(path))], index, cancellationToken).ConfigureAwait(false);
            // Files already tracked by the user remain tracked even if subsequently ignored.
            var tracked = await GitAsync(["ls-files", "-z", "--cached", "--", "."], cancellationToken, isolated: false).ConfigureAwait(false);
            var existing = tracked.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(path => !IsLeftOut(path) && File.Exists(Path.Combine(_workspace, path))).ToArray();
            // A private cached index must not make previously untracked data
            // permanently tracked when the user's ignore rules change later.
            var userTracked = existing.ToHashSet(StringComparer.Ordinal);
            var ignored = (await GitAsync(["ls-files", "-z", "--cached", "--ignored", "--exclude-standard"], cancellationToken,
                index: index).ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(path => !userTracked.Contains(path)).ToArray();
            if (ignored.Length > 0)
                await GitAsync(["rm", "--cached", "--force", "--ignore-unmatch", "--pathspec-from-file=-", "--pathspec-file-nul"], cancellationToken,
                    input: string.Join('\0', ignored) + "\0", index: index).ConfigureAwait(false);
            if (existing.Length > 0)
                await GitAsync(["add", "--force", "--pathspec-from-file=-", "--pathspec-file-nul"], cancellationToken,
                    input: string.Join('\0', existing) + "\0", index: index).ConfigureAwait(false);
            var tree = (await GitAsync(["write-tree"], cancellationToken, index: index).ConfigureAwait(false)).Trim();
            cancellationToken.ThrowIfCancellationRequested();
            // Promote only complete captures while holding the repository gate.
            // Cancellation or errors leave the last good stat cache intact.
            File.Move(index, cachedIndex, overwrite: true);
            return tree;
        }
        finally
        {
            // GitAsync waits for our process to exit before these owned paths
            // can be removed, including cancellation and pipe failures.
            foreach (var owned in new[] { index, index + ".lock" })
                if (File.Exists(owned)) File.Delete(owned);
        }
    }

    /// <summary>
    /// Enters the files of nested repositories into the private index: what each of them tracks or would track under
    /// its own ignore rules. Their content is hashed directly, because Git does not stage across a repository boundary.
    /// </summary>
    private async Task AddNestedRepositoriesAsync(IReadOnlyList<string> nested, string index, CancellationToken cancellationToken)
    {
        var files = new List<string>();
        foreach (var repository in nested)
        {
            string listed;
            try
            {
                listed = await GitAsync(["ls-files", "-z", "--cached", "--others", "--exclude-standard"], cancellationToken, isolated: false,
                    directory: Path.Combine(_workspace, repository)).ConfigureAwait(false);
            }
            catch (IOException) { continue; } // A broken inner repository does not take the overview of the rest with it.
            foreach (var entry in listed.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                // A deeper repository shows up here as a folder or link; its files come from its own turn.
                var path = repository + "/" + entry;
                if (entry.EndsWith('/') || path.Contains('\n', StringComparison.Ordinal) || IsLeftOut(path)
                    || !File.Exists(Path.Combine(_workspace, path))) continue;
                if (files.Count >= MaximumNestedRepositoryFiles) break;
                files.Add(path);
            }
        }
        if (files.Count == 0) return;
        var hashes = (await GitAsync(["hash-object", "-w", "--no-filters", "--stdin-paths"], cancellationToken,
            input: string.Join('\n', files) + "\n", index: index).ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hashes.Length != files.Count) throw new IOException("Git hat die Dateien eines eingebetteten Repositorys nicht vollständig erfasst.");
        var entries = new StringBuilder();
        for (var position = 0; position < files.Count; position++)
            entries.Append("100644 ").Append(hashes[position]).Append('\t').Append(files[position]).Append('\0');
        await GitAsync(["update-index", "-z", "--add", "--index-info"], cancellationToken, input: entries.ToString(), index: index).ConfigureAwait(false);
    }

    private async Task<CodingWorkspaceChangesSnapshot> RefreshCoreAsync(CancellationToken cancellationToken)
    {
        if (_baseline is null) throw new IOException("Der Git-Ausgangsstand fehlt.");
        var tree = await CaptureTreeAsync(cancellationToken).ConfigureAwait(false);
        if (_last is not null && tree == _lastTree) return _last;
        var stats = await GitAsync(["diff", "--no-renames", "--numstat", "-z", _baseline, tree, "--"], cancellationToken).ConfigureAwait(false);
        var states = await GitAsync(["diff", "--no-renames", "--name-status", "-z", _baseline, tree, "--"], cancellationToken).ConfigureAwait(false);
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        var tokens = states.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index + 1 < tokens.Length; index += 2)
            kinds[tokens[index + 1]] = tokens[index] switch { "A" => "added", "D" => "deleted", _ => "modified" };
        var files = new List<CodingWorkspaceFileChange>();
        var remainingDiffCharacters = MaximumTotalDiffCharacters;
        var pathCharacters = 0;
        var partial = false;
        var notices = new HashSet<string>(StringComparer.Ordinal);
        if (_late) notices.Add(LateBaselineNotice);
        foreach (var stat in stats.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var columns = stat.Split('\t', 3);
            if (columns.Length != 3) throw new IOException("Git hat eine ungültige Änderungsstatistik geliefert.");
            var binary = columns[0] == "-";
            var added = binary ? 0 : int.Parse(columns[0], System.Globalization.CultureInfo.InvariantCulture);
            var removed = binary ? 0 : int.Parse(columns[1], System.Globalization.CultureInfo.InvariantCulture);
            var path = columns[2];
            // Old baselines may contain generated revisions or packed assets. Omit both sides of that
            // comparison rather than reporting their exclusion as authored deletions.
            if (IsLeftOut(path)) continue;
            if (files.Count >= CodingWorkspaceChangeTracker.MaximumFiles
                || path.Length > CodingWorkspaceChangeTracker.MaximumRelativePathCharacters
                || pathCharacters + path.Length > CodingWorkspaceChangeTracker.MaximumPathCharacters)
            {
                partial = true;
                notices.Add("Die Änderungsliste erreicht ihr Datei- oder Pfadlimit; weitere Dateien werden nicht vollständig angezeigt.");
                continue;
            }
            pathCharacters += path.Length;
            var diff = remainingDiffCharacters == 0
                ? new CapturedOutput(string.Empty, true)
                : await GitCaptureAsync(["diff", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", "--unified=3", _baseline, tree, "--", path],
                    cancellationToken, maximumOutputCharacters: Math.Min(MaximumFileDiffCharacters, remainingDiffCharacters),
                    maximumLineCharacters: MaximumDiffLineCharacters, allowTruncated: true).ConfigureAwait(false);
            remainingDiffCharacters -= diff.Text.Length;
            if (diff.Truncated)
            {
                partial = true;
                notices.Add("Große Textdiffs oder überlange Datenzeilen werden nur begrenzt angezeigt. Die erfassten Dateien und ihre Git-Zeilenzahlen bleiben vollständig; Originaldateien und Vergleichsstände bleiben erhalten.");
            }
            files.Add(new(path, added, removed, diff.Text, diff.Truncated, kinds.GetValueOrDefault(path, "modified"), binary));
        }
        _lastTree = tree;
        return _last = new(files, partial, notices.Count == 0 ? null : string.Join(" ", notices), files.Count, DateTimeOffset.UtcNow);
    }

    private async Task<string> GitAsync(string[] arguments, CancellationToken cancellationToken, bool isolated = true, string? input = null, string? index = null,
        bool literalPathspecs = true, string? directory = null) =>
        (await GitCaptureAsync(arguments, cancellationToken, isolated, input, index, literalPathspecs, directory: directory).ConfigureAwait(false)).Text;

    private async Task<CapturedOutput> GitCaptureAsync(string[] arguments, CancellationToken cancellationToken, bool isolated = true,
        string? input = null, string? index = null, bool literalPathspecs = true,
        int maximumOutputCharacters = MaximumCommandOutputCharacters, int? maximumLineCharacters = null, bool allowTruncated = false,
        string? directory = null, int acceptedExitCode = 0)
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe");
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() && File.Exists(installed) ? installed : "git")
        {
            WorkingDirectory = directory ?? _workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input is not null,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY",
            "GIT_LITERAL_PATHSPECS", "GIT_GLOB_PATHSPECS", "GIT_NOGLOB_PATHSPECS" }) start.Environment.Remove(name);
        if (index is not null) start.Environment["GIT_INDEX_FILE"] = index;
        if (literalPathspecs) start.ArgumentList.Add("--literal-pathspecs");
        if (isolated)
        {
            start.ArgumentList.Add("--git-dir=" + _repository);
            start.ArgumentList.Add("--work-tree=" + _workspace);
        }
        foreach (var setting in new[] { "core.longpaths=true", "core.autocrlf=false", "core.quotePath=false", "core.fsmonitor=false", "core.attributesFile=", "core.splitIndex=false", "gc.auto=0" })
        { start.ArgumentList.Add("-c"); start.ArgumentList.Add(setting); }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var processJob = OperatingSystem.IsWindows() ? WindowsProcessJob.Create() : null;
        using var process = Process.Start(start) ?? throw new IOException("Git konnte nicht gestartet werden.");
        try { processJob?.Assign(process); }
        catch
        {
            // Assignment failure must not leave an unowned Git/filter process.
            processJob?.Dispose();
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            throw;
        }
        // Stop our Git process as soon as a preview limit is reached. Draining a
        // multi-gigabyte JSON patch just to discard it still wastes CPU and I/O.
        // The process/job is reaped before private-index cleanup, also on Stop.
        using var outputLimit = new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, outputLimit.Token);
        var stdout = ReadBoundedAsync(process.StandardOutput, maximumOutputCharacters, maximumLineCharacters, outputLimit);
        var stderr = ReadBoundedAsync(process.StandardError, MaximumErrorCharacters, null, outputLimit);
        var stoppedForLimit = false;
        try
        {
            if (input is not null) { await process.StandardInput.WriteAsync(input.AsMemory(), lifetime.Token).ConfigureAwait(false); process.StandardInput.Close(); }
            await process.WaitForExitAsync(lifetime.Token).ConfigureAwait(false);
            // A filter can spawn after a process-tree snapshot. Job membership
            // tracks those descendants and closes any remaining inherited pipes.
            processJob?.Dispose();
        }
        catch (Exception exception) when ((exception is OperationCanceledException or IOException)
            && outputLimit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { stoppedForLimit = !process.HasExited; await StopProcessAsync().ConfigureAwait(false); }
        catch
        {
            await StopProcessAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            throw;
        }
        var error = await stderr.ConfigureAwait(false);
        var result = await stdout.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (error.Truncated) throw new IOException("Git-Dateivergleich lieferte eine zu große Fehlerausgabe: " + error.Text.Trim());
        var failed = process.ExitCode != 0 && process.ExitCode != acceptedExitCode;
        if (failed && !stoppedForLimit) throw new IOException("Git-Dateivergleich fehlgeschlagen: " + error.Text.Trim());
        if (result.Truncated && allowTruncated) return result;
        if (result.Truncated) throw new IOException("Die Git-Ausgabe überschreitet das sichere Verarbeitungslimit; die Änderungsübersicht ist unvollständig.");
        if (failed) throw new IOException("Git-Dateivergleich fehlgeschlagen: " + error.Text.Trim());
        return result;

        async Task StopProcessAsync()
        {
            processJob?.Dispose();
            if (!process.HasExited)
            {
                if (processJob is null)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private sealed record CapturedOutput(string Text, bool Truncated);

    private static async Task<CapturedOutput> ReadBoundedAsync(StreamReader reader, int maximumCharacters,
        int? maximumLineCharacters, CancellationTokenSource outputLimit)
    {
        var text = new StringBuilder(Math.Min(maximumCharacters, 8192));
        var buffer = new char[8192];
        var lineStart = 0;
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
            if (count == 0) return new(text.ToString(), false);
            for (var index = 0; index < count; index++)
            {
                if (text.Length == maximumCharacters
                    || maximumLineCharacters is { } lineLimit && text.Length - lineStart >= lineLimit && buffer[index] != '\n')
                {
                    // A partial megabyte-long JSON line is not a useful preview.
                    // Keep complete diff lines only, without splitting UTF-16 pairs.
                    if (maximumLineCharacters.HasValue) text.Length = lineStart;
                    else if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text.Length--;
                    outputLimit.Cancel();
                    return new(text.ToString(), true);
                }
                text.Append(buffer[index]);
                if (buffer[index] == '\n') lineStart = text.Length;
            }
        }
    }

    public void Dispose() => _gate.Dispose();
    private sealed record GitBaseline(string Workspace, string Tree, bool Late = false);

    /// <summary>Shown with an overview whose baseline could only be taken when the run was continued.</summary>
    public const string LateBaselineNotice =
        "Der Ausgangsstand dieses Laufs konnte erst beim Fortsetzen erfasst werden. Angezeigt werden die Änderungen seit diesem Zeitpunkt.";

    private bool _late;

    /// <summary>What an interrupted first capture left: its half-written comparison repository and index files.</summary>
    private void RemoveUnfinishedCapture()
    {
        if (Directory.Exists(_repository))
        {
            foreach (var file in Directory.EnumerateFiles(_repository, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(_repository, recursive: true);
        }
        foreach (var file in Directory.EnumerateFiles(_storage, "*.index").Concat(Directory.EnumerateFiles(_storage, ".git-index-*"))
            .Concat(Directory.EnumerateFiles(_storage, "git-baseline.json.tmp")))
            File.Delete(file);
    }
}
