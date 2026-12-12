using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Missum.Ai.Contracts;
using Missum.Core.Security;

namespace Missum.Core.Coding;

/// <summary>
/// The lock of company sessions for the coding tools: <see cref="Guard"/> checks every path a tool call names (files,
/// the program, paths in its arguments). Commands run in the normal environment, like in Codex and Claude Science;
/// that they leave Missum alone beyond these checks is the session's instruction, not a technical barrier.
/// </summary>
public sealed record CodingIsolation(HarnessGuard Guard);

/// <summary>Automatically executed file and process tools with validated arguments and a user-selected project.</summary>
public sealed class LocalCodingToolExecutor
{
    public const int MaximumOutputCharacters = 12_000;
    public const int MaximumWriteContentCharacters = 64_000;
    private const int MaximumFileBytes = 2 * 1024 * 1024;
    private const int MaximumReadFileBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".venv", "venv", "node_modules", "bin", "obj", "__pycache__", ".next", "dist",
        ".pytest_cache", ".mypy_cache", ".ruff_cache", ".tox", ".nox", ".cache", "htmlcov", "unsloth-tmp", ".publication-renderer",
        "Binaries", "DerivedDataCache", "Intermediate", "Saved",
    };
    private static readonly string[] IgnoredDirectoryPatterns = ["*.egg-info", "pytest-of-*", "pytest-<digits>"];
    private readonly string _root;
    private readonly string _rootPrefix;
    private readonly Func<CodingCommandProgress, Task>? _commandProgress;
    private readonly CodingRunEvidenceStore.CodingEvidenceCapture? _evidence;
    private readonly CodingProcessLimits? _processLimits;
    private readonly CodingIsolation? _isolation;
    private readonly StringComparison _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public LocalCodingToolExecutor(string workspaceRoot, Func<CodingCommandProgress, Task>? commandProgress = null,
        CodingRunEvidenceStore.CodingEvidenceCapture? evidence = null, CodingProcessLimits? processLimits = null,
        CodingIsolation? isolation = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        _rootPrefix = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;
        _commandProgress = commandProgress;
        _evidence = evidence;
        _processLimits = processLimits;
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException("Der Coding-Projektordner existiert nicht.");
        RejectReparsePoints(_root);
        _isolation = isolation;
        if (isolation is not null && !isolation.Guard.IsUsableFolder(_root)) throw new UnauthorizedAccessException(HarnessGuard.DeniedMessage);
    }

    public async Task<JsonElement> ExecuteAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (arguments.ValueKind != JsonValueKind.Object) throw new ArgumentException("Werkzeugargumente müssen ein JSON-Objekt sein.");
        var result = toolName switch
        {
            "coding.list" => List(arguments, cancellationToken),
            "coding.search" => await SearchAsync(arguments, cancellationToken).ConfigureAwait(false),
            "coding.read" => await ReadAsync(arguments, cancellationToken).ConfigureAwait(false),
            "coding.write" => await WriteAsync(arguments, edit: false, cancellationToken).ConfigureAwait(false),
            "coding.edit" => await WriteAsync(arguments, edit: true, cancellationToken).ConfigureAwait(false),
            "coding.command" => await CommandAsync(arguments, cancellationToken).ConfigureAwait(false),
            "coding.gitDiff" => await GitDiffAsync(arguments, cancellationToken).ConfigureAwait(false),
            "coding.undo" => await UndoAsync(arguments, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unbekanntes Coding-Werkzeug: {toolName}."),
        };
        _evidence?.SetResult(result);
        // Command output is never cut: the complete stdout/stderr belong to the receipt for the UI and the model.
        if (toolName is "coding.read" or "coding.command" || result.GetRawText().Length <= MaximumOutputCharacters) return result;
        var raw = result.GetRawText();
        return Serialize(new
        {
            success = !result.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.False,
            truncated = true,
            originalCharacters = raw.Length,
            preview = raw[..1_200],
            message = "Ausgabe am JSON-Größenlimit gekürzt. Fordere einen kleineren Ausschnitt an.",
        });
    }

    private JsonElement List(JsonElement args, CancellationToken cancellationToken)
    {
        var directory = ResolveReadPath(OptionalString(args, "path") ?? ".");
        var maximum = Integer(args, "maximumEntries", 100, 1, 200);
        var entries = new List<object>();
        var totalCharacters = 0;
        var truncated = false;
        var includeGenerated = IsExplicitGeneratedPath(directory);
        foreach (var path in EnumerateFiles(directory, cancellationToken, includeGenerated, _isolation?.Guard))
        {
            var relative = Relative(path);
            if (entries.Count == maximum || totalCharacters + relative.Length > 8_000) { truncated = true; break; }
            entries.Add(new { path = relative, bytes = new FileInfo(path).Length });
            totalCharacters += relative.Length;
        }
        var environment = DescribeEnvironment();
        JsonElement Result() => Serialize(new
        {
            entries, truncated, ordering = "source-first", includedGeneratedPath = includeGenerated,
            ignoredDirectories = includeGenerated ? Array.Empty<string>() : IgnoredDirectories.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            ignoredDirectoryPatterns = includeGenerated ? Array.Empty<string>() : IgnoredDirectoryPatterns,
            environment,
        });
        var result = Result();
        // Preserve the usable structured list when entry metadata exceeds the wire budget.
        while (entries.Count > 0 && result.GetRawText().Length > MaximumOutputCharacters)
        {
            entries.RemoveAt(entries.Count - 1);
            truncated = true;
            result = Result();
        }
        return result;
    }

    private async Task<JsonElement> SearchAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var query = RequiredString(args, "query", 1, 512);
        var root = ResolveReadPath(OptionalString(args, "path") ?? ".");
        var maximum = Integer(args, "maximumResults", 25, 1, 50);
        var matches = new List<object>();
        var outputSize = 0;
        var searchedFiles = 0;
        var truncated = false;
        var includeGenerated = IsExplicitGeneratedPath(root);
        foreach (var path in EnumerateFiles(root, cancellationToken, includeGenerated, _isolation?.Guard))
        {
            if (++searchedFiles > 5_000) { truncated = true; break; }
            var bytes = await TryReadTextFileAsync(path, cancellationToken).ConfigureAwait(false);
            if (bytes is null) continue;
            string text;
            try { text = Decode(bytes); }
            catch (InvalidDataException) { continue; }
            var lines = text.Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = lines[index];
                if (index < lines.Length - 1 && line.EndsWith('\r')) line = line[..^1];
                var matchIndex = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (matchIndex < 0) continue;
                var start = Math.Max(0, matchIndex - 120);
                var end = Math.Min(line.Length, Math.Max(start + 300, matchIndex + query.Length + 120));
                // Never cut a Unicode scalar or the matched phrase itself in half.
                if (start > 0 && char.IsLowSurrogate(line[start]) && char.IsHighSurrogate(line[start - 1])) start--;
                if (end < line.Length && char.IsHighSurrogate(line[end - 1]) && char.IsLowSurrogate(line[end])) end++;
                var preview = line[start..end];
                var relative = Relative(path);
                if (matches.Count == maximum || outputSize + preview.Length + relative.Length > 7_000) { truncated = true; break; }
                matches.Add(new { path = relative, line = index + 1, text = preview,
                    startColumn = start + 1, endColumn = end + 1, matchColumn = matchIndex + 1,
                    lineLength = line.Length, textTruncatedBefore = start > 0, textTruncatedAfter = end < line.Length });
                outputSize += preview.Length + relative.Length;
            }
            if (truncated) break;
        }
        JsonElement Result() => Serialize(new { query, matches, searchedFiles, truncated, contentFormat = "source", includedGeneratedPath = includeGenerated,
            ignoredDirectories = includeGenerated ? Array.Empty<string>() : IgnoredDirectories.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            ignoredDirectoryPatterns = includeGenerated ? Array.Empty<string>() : IgnoredDirectoryPatterns });
        var result = Result();
        // Keep source fields structured even when escaping/metadata reaches the wire
        // budget; a serialized-JSON preview would introduce another escaping layer.
        while (matches.Count > 0 && result.GetRawText().Length > MaximumOutputCharacters)
        {
            matches.RemoveAt(matches.Count - 1);
            truncated = true;
            result = Result();
        }
        return result;
    }

    private async Task<JsonElement> ReadAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var path = ResolveReadPath(RequiredString(args, "path", 1, 1_024));
        if (new FileInfo(path).Length > MaximumReadFileBytes)
            throw new InvalidDataException("Die Textdatei überschreitet das direkte Leselimit von 8 MiB. "
                + "Große JSON-/Array-Ergebnisse mit einem gezielten Auswertungsskript lesen und nur Schema, Status, Parameter und benötigte Messwerte ausgeben; "
                + "nicht den vollständigen Datensatz in den Modellkontext übertragen.");
        // Without an explicit range a read returns at most DefaultReadLines lines: every
        // returned token has to be evaluated by the local model once, and whole large
        // files cost minutes at deep context. truncated/nextLine say where to continue;
        // an explicit maximumLines can still cover the whole file.
        var bytes = await ReadSharedAsync(path, cancellationToken).ConfigureAwait(false);
        if (bytes.Length > MaximumReadFileBytes)
            throw new InvalidDataException("Die Datei ist während des Lesens über das direkte Leselimit von 8 MiB gewachsen.");
        if (IsBinary(bytes)) throw new InvalidDataException("Die Datei ist binär und kann nicht als Text gelesen werden.");
        var text = Decode(bytes);
        var lineStarts = new List<int> { 0 };
        for (var offset = 0; (offset = text.IndexOf('\n', offset)) >= 0; offset++) lineStarts.Add(offset + 1);
        var start = Integer(args, "startLine", 1, 1, int.MaxValue);
        var explicitLength = args.TryGetProperty("maximumLines", out var requested) && requested.ValueKind == JsonValueKind.Number;
        var maximum = Integer(args, "maximumLines", DefaultReadLines, 1, int.MaxValue);
        var first = Math.Min(start - 1, lineStarts.Count);
        var next = (int)Math.Min((long)lineStarts.Count, (long)first + maximum);
        var startOffset = first < lineStarts.Count ? lineStarts[first] : text.Length;
        var endOffset = next < lineStarts.Count ? lineStarts[next] : text.Length;
        var content = text[startOffset..endOffset];
        return Serialize(new
        {
            path = Relative(path), totalLines = lineStarts.Count, contentFormat = "source",
            startLine = start, endLine = next > first ? (int?)next : null,
            nextLine = next < lineStarts.Count ? (int?)next + 1 : null,
            truncated = next < lineStarts.Count,
            hint = next < lineStarts.Count && !explicitLength
                ? $"Erste {next - first} von {lineStarts.Count} Zeilen. Weiterlesen mit startLine={next + 1}; maximumLines legt die Länge fest. Gezielte Stellen findet coding.search."
                : null,
            content,
        });
    }

    /// <summary>Lines returned by coding.read when no maximumLines is given.</summary>
    public const int DefaultReadLines = 1000;

    private async Task<JsonElement> WriteAsync(JsonElement args, bool edit, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var path = ResolvePath(RequiredString(args, "path", 1, 1_024), mutation: true);
        var exists = File.Exists(path);
        var original = exists ? await ReadTextFileAsync(path, cancellationToken).ConfigureAwait(false) : null;
        if (!exists && edit)
            throw new FileNotFoundException("Die erwartete vorhandene Datei existiert nicht.", path);
        var text = edit ? ApplyEdits(Decode(original!), args) : RequiredString(args, "content", 0, MaximumWriteContentCharacters);
        var bytes = Encode(text, original);
        if (bytes.Length > MaximumFileBytes) throw new InvalidDataException("Die Änderung überschreitet das Dateigrößenlimit.");
        var relative = Relative(path);
        var diff = CodingUnifiedDiff.Create(relative, original, bytes, cancellationToken);
        JsonElement Receipt(string phase, string diffText, bool diffTruncated, string? progressError = null) => Serialize(new
        {
            success = phase == "applied", phase, path = relative,
            bytes = bytes.Length, created = !exists, applied = phase == "applied", diff = diffText,
            diffTruncated, addedLines = diff.AddedLines, removedLines = diff.RemovedLines, progressError,
        });
        if (_commandProgress is not null)
            await _commandProgress(new(string.Empty, string.Empty, diff.Truncated, (int)started.Elapsed.TotalMilliseconds,
                Receipt("preview", diff.Text, diff.Truncated).GetRawText())).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        _ = ResolvePath(Relative(path), mutation: true);
        var temporary = Path.Combine(parent, $".missum-coding-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _ = ResolvePath(relative, mutation: true);
            File.Move(temporary, path, overwrite: exists);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        string? progressError = null;
        if (_commandProgress is not null)
        {
            try
            {
                await _commandProgress(new(string.Empty, string.Empty, diff.Truncated, (int)started.Elapsed.TotalMilliseconds,
                    Receipt("applied", diff.Text, diff.Truncated).GetRawText())).ConfigureAwait(false);
            }
            // The atomic write has committed. Reporting it as failed could cause a duplicate
            // mutation on retry; preserve the successful receipt and surface the delivery error.
            catch (Exception exception) when (exception is InvalidOperationException or IOException or OperationCanceledException
                or System.Data.Common.DbException or JsonException)
            {
                progressError = exception.Message[..Math.Min(exception.Message.Length, 512)];
            }
        }
        var receipt = Receipt("applied", diff.Text, diff.Truncated, progressError);
        _evidence?.SetResult(receipt);
        // Full bounded UI output was delivered above. Keep the model receipt within its existing
        // JSON budget, with applied state intact, and explicitly mark omitted diff data.
        return receipt.GetRawText().Length <= MaximumOutputCharacters ? receipt
            : Receipt("applied", string.Empty, true, progressError);
    }

    private static string ApplyEdits(string original, JsonElement args)
    {
        var hasBatch = args.TryGetProperty("edits", out var batch);
        if (hasBatch && (args.TryGetProperty("oldText", out _) || args.TryGetProperty("newText", out _)))
            throw new ArgumentException("Verwende entweder edits oder oldText/newText, niemals beide Formen.");
        if (hasBatch && (batch.ValueKind != JsonValueKind.Array || batch.GetArrayLength() is < 1 or > 100))
            throw new ArgumentException("edits muss ein Array mit 1 bis 100 Ersetzungen sein.");
        JsonElement[] operations = hasBatch ? batch.EnumerateArray().ToArray() : [args];
        var replacements = new List<(int Start, int Length, string NewText)>(operations.Length);
        var totalCharacters = 0;
        // Match LF/CRLF equivalently even in mixed
        // files, then map back to original offsets without rewriting untouched bytes.
        var normalized = original.Replace("\r\n", "\n", StringComparison.Ordinal);
        var offsets = new List<int>(normalized.Length + 1);
        for (var position = 0; position < original.Length; position++)
        {
            offsets.Add(position);
            if (original[position] == '\r' && position + 1 < original.Length && original[position + 1] == '\n') position++;
        }
        offsets.Add(original.Length);
        foreach (var operation in operations)
        {
            if (operation.ValueKind != JsonValueKind.Object
                || (hasBatch && (operation.EnumerateObject().Count() != 2
                    || operation.EnumerateObject().Any(property => property.Name is not ("oldText" or "newText")))))
                throw new ArgumentException("Jede Ersetzung muss ausschließlich oldText und newText enthalten.");
            var oldText = RequiredString(operation, "oldText", 1, 16_000);
            var newText = RequiredString(operation, "newText", 0, 16_000);
            totalCharacters += oldText.Length + newText.Length;
            if (totalCharacters > 32_000)
                throw new ArgumentException("Alle oldText/newText-Werte dürfen zusammen höchstens 32000 Zeichen enthalten.");
            oldText = NormalizeNewlines(oldText, "\n");
            var index = normalized.IndexOf(oldText, StringComparison.Ordinal);
            if (index < 0)
                throw new InvalidOperationException($"coding.edit.text_not_found: Ersetzung {replacements.Count + 1}: oldText wurde nicht gefunden. Es wurde nichts geändert. Suche mit coding.search nach einer kurzen eindeutigen Textstelle oder lies den betroffenen Bereich mit coding.read. Verwende kleinere Ersetzungen. Wiederhole nicht dieselben Argumente.");
            var duplicate = normalized.IndexOf(oldText, index + 1, StringComparison.Ordinal);
            if (duplicate >= 0)
                throw new InvalidOperationException($"coding.edit.ambiguous_match: Ersetzung {replacements.Count + 1}: oldText kommt mehrfach vor (Zeilen {1 + normalized.AsSpan(0, index).Count('\n')} und {1 + normalized.AsSpan(0, duplicate).Count('\n')}). Es wurde nichts geändert. Lies diese Bereiche und ergänze eindeutige benachbarte Zeilen in oldText.");
            var start = offsets[index];
            var length = offsets[index + oldText.Length] - start;
            var matched = original.Substring(start, length);
            var firstLf = matched.IndexOf('\n');
            var newline = firstLf >= 0 ? (firstLf > 0 && matched[firstLf - 1] == '\r' ? "\r\n" : "\n")
                : DetectUniformNewline(original);
            newText = NormalizeNewlines(newText, newline);
            replacements.Add((start, length, newText));
        }
        replacements.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        for (var index = 1; index < replacements.Count; index++)
            if (replacements[index].Start < replacements[index - 1].Start + replacements[index - 1].Length)
                throw new InvalidOperationException("Die Ersetzungen überlappen sich im ursprünglichen Dateiinhalt. Es wurde nichts geändert.");
        var result = new StringBuilder(original);
        // Apply from the end so replacement lengths cannot shift an earlier match.
        for (var index = replacements.Count - 1; index >= 0; index--)
        {
            var replacement = replacements[index];
            result.Remove(replacement.Start, replacement.Length).Insert(replacement.Start, replacement.NewText);
        }
        return result.ToString();
    }

    private async Task<JsonElement> CommandAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var executable = RequiredString(args, "executable", 1, 1_024);
        if (executable.Any(char.IsControl)) throw new ArgumentException("Der Programmname enthält ungültige Zeichen.");
        if (!args.TryGetProperty("arguments", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > 64)
            throw new ArgumentException("arguments muss ein Array mit höchstens 64 Argumenten sein.");
        var arguments = values.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 4_000
            ? value.GetString()! : throw new ArgumentException("Ungültiges Programmargument.")).ToArray();
        var directory = ResolveCommandWorkingDirectory(OptionalString(args, "workingDirectory") ?? ".");
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException($"Der Arbeitsordner existiert nicht: {directory}");
        var resolvedExecutable = ResolveExecutable(executable, directory);
        if (_isolation is { } isolation)
        {
            if (Path.IsPathFullyQualified(resolvedExecutable)) isolation.Guard.Demand(resolvedExecutable);
            foreach (var argument in arguments)
                if (HarnessGuard.MentionedPaths(JsonSerializer.SerializeToElement(argument), directory).Any(isolation.Guard.IsBlocked))
                    throw new UnauthorizedAccessException(HarnessGuard.DeniedMessage);
        }
        var seconds = ClientProcessLimits.EffectiveSeconds(Integer(args, "timeoutSeconds", 0, 0, int.MaxValue));
        var result = await RunProcessAsync(resolvedExecutable, arguments, directory, seconds, cancellationToken, _commandProgress,
            completeOutput: true).ConfigureAwait(false);
        return Serialize(new { result.Success, result.ExitCode, result.TimedOut, result.Stdout, result.Stderr, result.Truncated,
            result.ElapsedMilliseconds, timeoutSeconds = seconds,
            message = result.TimedOut ? $"Zeitlimit von {seconds} Sekunden erreicht; Missum hat den Prozess mit allen Kindprozessen beendet."
                : null,
            executable = resolvedExecutable, workingDirectory = directory,
            executableResolution = Path.IsPathFullyQualified(resolvedExecutable) ? "absolute-path" : "native-PATH" });
    }

    private async Task<JsonElement> GitDiffAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var directory = ResolvePath(OptionalString(args, "path") ?? ".");
        var pathspec = ".";
        if (File.Exists(directory))
        {
            pathspec = Path.GetFileName(directory);
            directory = Path.GetDirectoryName(directory)!;
        }
        Func<CodingCommandProgress, Task>? GitProgress(string phase) => _commandProgress is null ? null : progress => _commandProgress(progress with
        {
            OutputJson = Serialize(new { phase, path = Relative(directory), diff = phase == "git-status" ? null : progress.Stdout,
                stdout = progress.Stdout, stderr = progress.Stderr, diffTruncated = progress.Truncated }).GetRawText(),
        });
        var status = await RunProcessAsync("git", ["-c", "core.fsmonitor=false", "--literal-pathspecs", "--no-optional-locks", "status", "--short", "--untracked-files=normal", "--ignore-submodules=all", "--", pathspec], directory, 30, cancellationToken, GitProgress("git-status")).ConfigureAwait(false);
        if (status.ExitCode != 0)
        {
            var notRepository = status.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase);
            return Serialize(new { status.Success, status.ExitCode, status.TimedOut, status.Stdout, status.Stderr,
                status.Truncated, status.ElapsedMilliseconds,
                errorCode = notRepository ? "coding.git_not_repository" : "coding.git_status_failed",
                message = notRepository ? "Im Zielordner ist kein Git-Repository verfügbar. Dateiwerkzeuge und die tatsächlichen Änderungs-Diffs von coding.write/edit bleiben nutzbar."
                    : "Git-Status fehlgeschlagen; die ursprüngliche Fehlerausgabe und der Exitcode sind enthalten." });
        }
        var diff = await RunProcessAsync("git", ["-c", "core.fsmonitor=false", "--literal-pathspecs", "--no-pager", "diff", "--no-ext-diff", "--no-textconv", "--ignore-submodules=all", "HEAD", "--", pathspec], directory, 30, cancellationToken, GitProgress("git-diff")).ConfigureAwait(false);
        CodingCommandResult? stagedDiff = null;
        // Before the first commit, HEAD does not exist. Report both staged additions
        // and subsequent working-tree edits instead of silently omitting the index.
        if (diff.ExitCode != 0)
        {
            stagedDiff = await RunProcessAsync("git", ["-c", "core.fsmonitor=false", "--literal-pathspecs", "--no-pager", "diff", "--cached", "--no-ext-diff", "--no-textconv", "--ignore-submodules=all", "--", pathspec], directory, 30, cancellationToken, GitProgress("git-diff-staged")).ConfigureAwait(false);
            diff = await RunProcessAsync("git", ["-c", "core.fsmonitor=false", "--literal-pathspecs", "--no-pager", "diff", "--no-ext-diff", "--no-textconv", "--ignore-submodules=all", "--", pathspec], directory, 30, cancellationToken, GitProgress("git-diff-working")).ConfigureAwait(false);
        }
        return Serialize(new { success = status.Success && diff.Success && stagedDiff?.Success != false, status, diff, stagedDiff, note = "Unversionierte Dateien erscheinen im Status; ihr Inhalt ist nicht Bestandteil von git diff." });
    }

    private async Task<JsonElement> UndoAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var directory = ResolvePath(OptionalString(args, "path") ?? ".");
        var pathspec = ".";
        if (File.Exists(directory))
        {
            pathspec = Path.GetFileName(directory);
            directory = Path.GetDirectoryName(directory)!;
        }
        var result = await RunProcessAsync("git", ["-c", "core.fsmonitor=false", "--literal-pathspecs", "--no-optional-locks",
            "restore", "--staged", "--worktree", "--", pathspec], directory, 30, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var notRepository = result.Stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase);
            return Serialize(new { result.Success, result.ExitCode, result.TimedOut, result.Stdout, result.Stderr,
                result.Truncated, result.ElapsedMilliseconds,
                errorCode = notRepository ? "coding.git_not_repository" : "coding.git_restore_failed",
                message = notRepository ? "Im Zielordner ist kein Git-Repository verfügbar. Dateiwerkzeuge und die tatsächlichen Änderungs-Diffs von coding.write/edit bleiben nutzbar."
                    : "Git-Restore fehlgeschlagen; die ursprüngliche Fehlerausgabe und der Exitcode sind enthalten." });
        }
        return Serialize(new { success = result.Success, result,
            note = "Getätigte Änderungen wurden zurückgesetzt; git diff zeigt den bereinigten Stand. Neu erstellte (untracked) Dateien bleiben bestehen." });
    }

    private async Task<CodingCommandResult> RunProcessAsync(string executable, string[] arguments, string directory, int seconds,
        CancellationToken cancellationToken, Func<CodingCommandProgress, Task>? commandProgress = null, bool completeOutput = false)
    {
        // Company sessions: a bare program name is resolved here, so it is never found in Missum's own program folder
        // (Windows searches the folder of the starting application first) or in a blocked folder.
        if (_isolation is { } isolation && !Path.IsPathFullyQualified(executable))
            executable = FindOnPath(executable, directory, isolation.Guard) ?? executable;
        var startInfo = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        var commandName = Path.GetFileNameWithoutExtension(executable);
        if (commandName.Equals("powershell", StringComparison.OrdinalIgnoreCase) || commandName.Equals("pwsh", StringComparison.OrdinalIgnoreCase))
        {
            // PowerShell scripts used by Coding should explicitly emit UTF-8 (Console.OutputEncoding).
            // Match that contract without changing decoding for arbitrary native executables.
            startInfo.StandardOutputEncoding = Encoding.UTF8;
            startInfo.StandardErrorEncoding = Encoding.UTF8;
        }
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["CI"] = "true";
        startInfo.Environment["NO_COLOR"] = "1";
        // Python otherwise buffers redirected stdout until exit or a full pipe
        // buffer, hiding real intermediate findings from process supervision.
        // Inherit this in Python children too (py.exe, shell scripts, build tools).
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        if (_isolation is { } locked)
        {
            // Nothing in the environment of a company's command points at Missum: its own variables and every
            // variable that names a blocked place are left out, and so are blocked PATH entries.
            foreach (var key in startInfo.Environment.Keys.ToArray())
            {
                if (key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                {
                    startInfo.Environment[key] = string.Join(Path.PathSeparator, (startInfo.Environment[key] ?? "")
                        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                        .Where(entry => !Path.IsPathFullyQualified(entry.Trim('"')) || !locked.Guard.IsBlocked(entry.Trim('"'))));
                    continue;
                }
                if (HiddenVariables.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    || HarnessGuard.MentionedPaths(JsonSerializer.SerializeToElement(startInfo.Environment[key] ?? ""), null).Any(locked.Guard.IsBlocked))
                    startInfo.Environment.Remove(key);
            }
        }
        using var process = new Process { StartInfo = startInfo };
        using var processJob = OperatingSystem.IsWindows() ? WindowsProcessJob.Create(_processLimits) : null;
        var started = Stopwatch.StartNew();
        process.Start();
        try { processJob?.Assign(process); }
        catch
        {
            processJob?.Dispose();
            await StopProcessAsync(process).ConfigureAwait(false);
            throw;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Commands keep their complete streams; internal Git helpers keep their bounded head and tail.
        var outputBuffer = completeOutput ? CommandOutputBuffer.Complete() : CommandOutputBuffer.HeadAndTail(4_000);
        var errorBuffer = completeOutput ? CommandOutputBuffer.Complete() : CommandOutputBuffer.HeadAndTail(2_000);
        var stdout = DrainAsync(process.StandardOutput, outputBuffer, "stdout", timeout.Token);
        var stderr = DrainAsync(process.StandardError, errorBuffer, "stderr", timeout.Token);
        using var progressCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var deadline = seconds == 0 ? Task.CompletedTask
            : CancelCommandAfterAsync(timeout, seconds, progressCancellation.Token);
        var progress = commandProgress is null ? Task.CompletedTask
            : PublishCommandProgressAsync(commandProgress, outputBuffer, errorBuffer, started, process.Id, () =>
            {
                process.Refresh();
                return (processJob?.CpuMilliseconds() ?? process.TotalProcessorTime.TotalMilliseconds, process.WorkingSet64);
            }, progressCancellation.Token);
        var timedOut = false;
        try
        {
            var completion = process.WaitForExitAsync(timeout.Token);
            if (commandProgress is not null)
            {
                // A failed awaited callback must stop the command immediately, not after its timeout.
                if (await Task.WhenAny(completion, progress).ConfigureAwait(false) == progress)
                    await progress.ConfigureAwait(false);
            }
            await completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
        }
        finally
        {
            await progressCancellation.CancelAsync().ConfigureAwait(false);
            if (processJob is not null)
            {
                // Closing the job terminates the parent and children, including on callback failure.
                processJob.Dispose();
                await WaitForStoppedProcessAsync(process).ConfigureAwait(false);
            }
            else await StopProcessAsync(process).ConfigureAwait(false);
            try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); }
            finally
            {
                try { await progress.ConfigureAwait(false); }
                catch (OperationCanceledException) when (progressCancellation.IsCancellationRequested) { }
                finally
                {
                    try { await deadline.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (progressCancellation.IsCancellationRequested) { }
                }
            }
        }
        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new CodingCommandResult(!timedOut && process.ExitCode == 0, process.ExitCode, timedOut, output.Text, error.Text,
            output.Truncated || error.Truncated, started.ElapsedMilliseconds);
    }

    /// <summary>
    /// A bare program name as Windows would find it (working folder, system folders, PATH), never in Missum's own
    /// program folder and never in a blocked folder. Without an extension ".exe" is assumed, as for a normal command.
    /// </summary>
    private static readonly string[] HiddenVariables = ["ASSISTANT_", "MISSUM_", "DOTNET_HOST_PATH"];

    private static string? FindOnPath(string name, string workingDirectory, HarnessGuard guard)
    {
        if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar)) return null;
        var file = Path.HasExtension(name) ? name : name + ".exe";
        var folders = new List<string> { workingDirectory, Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) };
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static entry => entry.Trim('"')));
        foreach (var folder in folders)
        {
            if (!Path.IsPathFullyQualified(folder)) continue;
            var candidate = Path.Combine(folder, file);
            if (File.Exists(candidate) && !guard.IsBlocked(candidate)) return candidate;
        }
        return null;
    }

    private static async Task CancelCommandAfterAsync(CancellationTokenSource commandCancellation, int seconds, CancellationToken cancellationToken)
    {
        // Task.Delay and CancelAfter have a finite timer range. Chunk explicit
        // long deadlines while keeping elapsed time monotonic across clock changes.
        var budget = TimeSpan.FromSeconds(seconds);
        var started = Stopwatch.StartNew();
        var remaining = budget;
        while (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining < TimeSpan.FromDays(1) ? remaining : TimeSpan.FromDays(1), cancellationToken).ConfigureAwait(false);
            remaining = budget - started.Elapsed;
        }
        await commandCancellation.CancelAsync().ConfigureAwait(false);
    }

    private static async Task StopProcessAsync(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        await WaitForStoppedProcessAsync(process).ConfigureAwait(false);
    }

    private static Task WaitForStoppedProcessAsync(Process process) =>
        process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task PublishCommandProgressAsync(Func<CodingCommandProgress, Task> publish,
        CommandOutputBuffer outputBuffer, CommandOutputBuffer errorBuffer, Stopwatch elapsed, int processId,
        Func<(double? Cpu, long? Memory)> sample, CancellationToken cancellationToken)
    {
        long previousCharacters = -1;
        long lastOutput = 0;
        long lastPublication = -5_000;
        while (true)
        {
            // Delay after each awaited publication: even a slow callback cannot cause catch-up bursts.
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            var output = outputBuffer.Live();
            var error = errorBuffer.Live();
            var count = outputBuffer.TotalCharacters + errorBuffer.TotalCharacters;
            var changed = count != previousCharacters;
            if (changed && count > 0) lastOutput = elapsed.ElapsedMilliseconds;
            previousCharacters = count;
            if (!changed && elapsed.ElapsedMilliseconds - lastPublication < 5_000) continue;
            cancellationToken.ThrowIfCancellationRequested();
            double? cpu = null;
            long? memory = null;
            try
            {
                (cpu, memory) = sample();
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            { /* A process can exit between the sample and its final receipt. */ }
            await publish(new(output.Text, error.Text, output.Truncated || error.Truncated,
                elapsed.ElapsedMilliseconds, ProcessId: processId, CpuMilliseconds: cpu, WorkingSetBytes: memory,
                LastOutputElapsedMilliseconds: lastOutput, OutputCharacters: count)).ConfigureAwait(false);
            lastPublication = elapsed.ElapsedMilliseconds;
        }
    }

    private async Task<(string Text, bool Truncated)> DrainAsync(StreamReader reader, CommandOutputBuffer output, string stream, CancellationToken cancellationToken)
    {
        var buffer = new char[2_048];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                output.Append(buffer.AsSpan(0, count));
                _evidence?.Append(stream, new string(buffer, 0, count));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        return output.Final();
    }

    private static string ResolveExecutable(string executable, string workingDirectory)
    {
        var fullyQualified = Path.IsPathFullyQualified(executable);
        if (!fullyQualified && (Path.IsPathRooted(executable) || executable.Contains(':')))
            throw new ArgumentException("Programmdateipfade müssen vollständig absolut oder relativ zum Arbeitsordner sein.");
        if (!fullyQualified && !executable.Contains(Path.DirectorySeparatorChar) && !executable.Contains(Path.AltDirectorySeparatorChar)) return executable;
        // Programs may reside outside the project, just like absolute executables.
        // Keep file-tool boundaries separate from native process path resolution.
        var path = Path.GetFullPath(executable, workingDirectory);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Die Programmdatei '{executable}' fehlt im Arbeitsordner '{workingDirectory}'. Geprüfter absoluter Pfad: '{path}'. Ein vorhandener .venv-Ordner allein bestätigt keinen installierten Interpreter.", path);
        return path;
    }

    private object DescribeEnvironment()
    {
        var pythonPath = OperatingSystem.IsWindows() ? ".venv/Scripts/python.exe" : ".venv/bin/python";
        return new
        {
            operatingSystem = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "unknown",
            commandExecution = "direct executable plus argument array; no implicit shell",
            relativeExecutableBase = "workingDirectory (defaults to the selected project)",
            virtualEnvironmentDirectoryExists = Directory.Exists(Path.Combine(_root, ".venv")),
            virtualEnvironmentPython = pythonPath,
            virtualEnvironmentPythonExists = File.Exists(Path.Combine(_root, pythonPath)),
            gitMetadataAtProjectRoot = Directory.Exists(Path.Combine(_root, ".git")) || File.Exists(Path.Combine(_root, ".git")),
        };
    }

    private bool IsExplicitGeneratedPath(string path) => Path.GetRelativePath(_root, path)
        .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(IsIgnoredDirectory);

    private static bool IsIgnoredDirectory(string name) => IgnoredDirectories.Contains(name)
        || name.EndsWith(".egg-info", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("pytest-of-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("pytest-", StringComparison.OrdinalIgnoreCase) && name.Length > 7 && name.AsSpan(7).IndexOfAnyExceptInRange('0', '9') < 0;

    private static int DirectoryPriority(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Equals("src", StringComparison.OrdinalIgnoreCase) || name.Equals("source", StringComparison.OrdinalIgnoreCase)
            || name.Equals("app", StringComparison.OrdinalIgnoreCase) || name.Equals("lib", StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(path, "__init__.py"))) return 0;
        if (name.Equals("tests", StringComparison.OrdinalIgnoreCase) || name.Equals("test", StringComparison.OrdinalIgnoreCase)
            || name.Equals("docs", StringComparison.OrdinalIgnoreCase) || name.Equals("scripts", StringComparison.OrdinalIgnoreCase)
            || name.Equals("experiments", StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private static IEnumerable<string> EnumerateFiles(string root, CancellationToken cancellationToken, bool includeGenerated = false, HarnessGuard? guard = null)
    {
        if (File.Exists(root)) { yield return root; yield break; }
        var pending = new Stack<string>();
        pending.Push(root);
        var visited = 0;
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++visited > 10_000) throw new InvalidDataException("Die Suche überschreitet 10.000 Verzeichnisse. Grenze path auf ein Unterverzeichnis ein.");
            var children = new List<string>();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    // A company session's walk passes blocked folders by as if they were not there.
                    if (guard is not null && guard.IsBlockedEntry(entry)) continue;
                    if (includeGenerated || !IsIgnoredDirectory(Path.GetFileName(entry))) children.Add(entry);
                }
                else yield return entry;
            }
            // Stack traversal reverses insertion order. Push later/noisier folders
            // first so source packages and their nested modules are visited first.
            foreach (var child in children.OrderByDescending(DirectoryPriority).ThenByDescending(static path => path, StringComparer.OrdinalIgnoreCase))
                pending.Push(child);
        }
    }

    private string ResolveCommandWorkingDirectory(string directory)
    {
        if (directory.Length > 1_024 || directory.Any(char.IsControl))
            throw new UnauthorizedAccessException("Der Arbeitsordner enthält ungültige Zeichen oder ist zu lang.");
        // Models may repeat the selected absolute workspace. Convert only a fully
        // qualified command cwd; the existing file-path containment and link guards
        // still reject siblings, parent paths, drive-relative paths and junctions.
        return ResolvePath(Path.IsPathFullyQualified(directory) ? Path.GetRelativePath(_root, directory) : directory);
    }

    private string ResolveReadPath(string path)
    {
        if (path.Length > 1_024 || path.Any(char.IsControl))
            throw new UnauthorizedAccessException("Der Pfad enthält ungültige Zeichen oder ist zu lang.");
        var full = Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(_root, path));
        _isolation?.Guard.Demand(full);
        return full;
    }

    private string ResolvePath(string relative, bool mutation = false)
    {
        if (relative.Length > 1_024 || Path.IsPathRooted(relative) || relative.Any(char.IsControl) || relative.Contains(':'))
            throw new UnauthorizedAccessException("Coding-Dateipfade müssen relativ zum ausgewählten Projektordner sein.");
        var path = Path.GetFullPath(Path.Combine(_root, relative));
        if (!string.Equals(path, _root, _pathComparison) && !path.StartsWith(_rootPrefix, _pathComparison))
            throw new UnauthorizedAccessException("Der Pfad verlässt den ausgewählten Coding-Projektordner.");
        if (mutation && Path.GetRelativePath(_root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(static part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("Coding-Dateitools dürfen .git-Interna nicht verändern.");
        RejectReparsePoints(path);
        _isolation?.Guard.Demand(path);
        return path;
    }

    private static void RejectReparsePoints(string path)
    {
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("Symlinks und Verzeichnisverknüpfungen sind in Coding-Dateitools nicht erlaubt.");
        }
    }

    /// <summary>
    /// Reads a file other programs may still hold open for writing, such as the log of a running
    /// Unreal editor. File.ReadAllBytes refuses those with a sharing violation.
    /// </summary>
    internal static async Task<byte[]> ReadSharedAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static async Task<byte[]?> TryReadTextFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (new FileInfo(path).Length > MaximumFileBytes) return null;
            var bytes = await ReadSharedAsync(path, cancellationToken).ConfigureAwait(false);
            if (bytes.Length > MaximumFileBytes || IsBinary(bytes)) return null;
            return bytes;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static async Task<byte[]> ReadTextFileAsync(string path, CancellationToken cancellationToken) =>
        await TryReadTextFileAsync(path, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidDataException("Die Datei ist nicht lesbar, binär oder größer als 2 MiB.");

    private static bool IsBinary(byte[] bytes) => bytes.AsSpan(0, Math.Min(bytes.Length, 8_192)).Contains((byte)0);
    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0)); }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Die Datei enthält kein gültiges UTF-8. Konvertiere die Zeichencodierung vor einer Coding-Dateibearbeitung.", exception);
        }
    }
    private static byte[] Encode(string text, byte[]? original) => original is not null && original.AsSpan().StartsWith(Encoding.UTF8.Preamble)
        ? [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)] : Encoding.UTF8.GetBytes(text);
    private static string? DetectUniformNewline(string text)
    {
        if (!text.Contains('\n')) return null;
        var withoutCrLf = text.Replace("\r\n", string.Empty, StringComparison.Ordinal);
        if (withoutCrLf.Contains('\r')) return null;
        if (!text.Contains('\r')) return "\n";
        return withoutCrLf.Contains('\n') ? null : "\r\n";
    }
    private static string NormalizeNewlines(string text, string? newline) => newline is null ? text
        : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
    private static JsonElement Serialize<T>(T value) => JsonSerializer.SerializeToElement(value, JsonOptions);
    private string Relative(string path) => string.Equals(path, _root, _pathComparison) || path.StartsWith(_rootPrefix, _pathComparison)
        ? Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/')
        : path.Replace(Path.DirectorySeparatorChar, '/');
    private static string? OptionalString(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string RequiredString(JsonElement args, string name, int minimum, int maximum) =>
        OptionalString(args, name) is { } text && text.Length >= minimum && text.Length <= maximum
            ? text : throw new ArgumentException($"{name} muss zwischen {minimum} und {maximum} Zeichen enthalten.");
    private static int Integer(JsonElement args, string name, int fallback, int minimum, int maximum) =>
        !args.TryGetProperty(name, out var value) ? fallback
            : value.TryGetInt32(out var number) && number >= minimum && number <= maximum ? number
            : throw new ArgumentException($"{name} muss zwischen {minimum} und {maximum} liegen.");

    public sealed record CodingCommandResult(bool Success, int ExitCode, bool TimedOut, string Stdout, string Stderr, bool Truncated, long ElapsedMilliseconds);
}

public sealed record CodingCommandProgress(string Stdout, string Stderr, bool Truncated, long ElapsedMilliseconds, string? OutputJson = null,
    int? ProcessId = null, double? CpuMilliseconds = null, long? WorkingSetBytes = null,
    long? LastOutputElapsedMilliseconds = null, long? OutputCharacters = null);
