using Missum.Core.Coding;
using Missum.Core.Models;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Missum.App.Services;

public sealed record CodingChangesSummary(
    Guid SessionId,
    Guid MessageId,
    Guid RunId,
    string WorkspacePath,
    long Revision,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<CodingWorkspaceFileChange> Files,
    bool IsPartial,
    string? Notice,
    string? ComparisonKind = null);

public sealed partial class MissumAiAssistantService
{
    private CodingChangesMonitor? _activeFileChanges;

    private async Task StartFileChangesAsync(MissumAiRunRecord run, ChatMessage message, bool resume,
        Func<MissumAiAssistantUpdate, Task> update, CancellationToken cancellationToken)
    {
        // The tracker can initialize Git and write objects into the project.
        if (run.Action == PromptTriggerAction.PlanMode || run.WorkspacePath is not { } workspace) return;
        if (!UsesCodingAgent(run.Action)
            && (await chats.GetSessionAsync(run.SessionId, cancellationToken).ConfigureAwait(false))?.ChatMode != ChatMode.ClaudeScience) return;
        var directory = CodingChangesMonitor.RunStorageDirectory(settings.DataDirectory, run.SessionId, run.AssistantMessageId, run.Id);
        var monitor = new CodingChangesMonitor(workspace, directory, run.SessionId, run.AssistantMessageId, run.Id,
            summary => update(new(MissumAiAssistantUpdateKind.FileChangesChanged, message, ChangesSummary: summary)),
            exception => RunDiagnostic(logger, run.Id.ToString("D"), "file change overview unavailable", exception));
        _activeFileChanges = monitor;
        await monitor.StartAsync(resume, cancellationToken).ConfigureAwait(false);
    }

    private async Task FinishFileChangesAsync()
    {
        var monitor = Interlocked.Exchange(ref _activeFileChanges, null);
        if (monitor is not null) await monitor.DisposeAsync().ConfigureAwait(false);
    }

    internal async Task<CodingChangesSummary?> GetChangesSummaryAsync(Guid sessionId, IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        var message = messages.LastOrDefault(static message => message.Role == ChatRole.Assistant);
        if (message is null) return null;
        var run = await runs.GetByAssistantMessageIdAsync(message.Id, cancellationToken).ConfigureAwait(false);
        if (run is null || run.Action == PromptTriggerAction.PlanMode || run.SessionId != sessionId
            || string.IsNullOrWhiteSpace(run.WorkspacePath)) return null;
        var summary = await CodingChangesMonitor.ReadLatestAsync(
            CodingChangesMonitor.RunStorageDirectory(settings.DataDirectory, sessionId, message.Id, run.Id),
            cancellationToken).ConfigureAwait(false);
        // Never recapture a finished run against today's workspace. Legacy
        // message-wide baselines cannot separate repeated continuation attempts.
        if (summary is null)
        {
            var directory = CodingChangesMonitor.RunStorageDirectory(settings.DataDirectory, sessionId, message.Id, run.Id);
            // A run that never tracked changes (no folder) has no overview. One whose files are being captured right now
            // says so; it is not an old run.
            if (!Directory.Exists(directory)) return null;
            if (File.Exists(Path.Combine(directory, "git-capture-started")) && !File.Exists(Path.Combine(directory, "git-baseline.json")))
                return new(sessionId, message.Id, run.Id, run.WorkspacePath, 0, run.UpdatedAt, [], false,
                    "Die Projektdateien werden für die Änderungsübersicht erfasst.", "git-v1");
        }
        if (summary is null)
            return new(sessionId, message.Id, run.Id, run.WorkspacePath, 0, run.UpdatedAt, [], true,
                "Für diesen älteren Lauf fehlt ein eindeutig laufbezogener Ausgangsstand. Ab dem nächsten AI-Lauf werden ausschließlich dessen Änderungen erfasst.", "git-v1");
        return summary.ComparisonKind == "git-v1" && summary.SessionId == sessionId
            && summary.MessageId == message.Id && summary.RunId == run.Id ? summary : null;
    }
}

/// <summary>A single run's persistent baseline and independently cancellable UI refresh loop.</summary>
internal sealed class CodingChangesMonitor : IAsyncDisposable
{
    internal const int MaximumSnapshotBytes = 2 * 1024 * 1024;
    private const string LatestFileName = "latest.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PublicationGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly CodingGitChangeTracker? _tracker;
    private readonly Exception? _initializationError;
    private readonly string _directory;
    private readonly Guid _sessionId;
    private readonly Guid _messageId;
    private readonly Guid _runId;
    private readonly string _workspace;
    private readonly Func<CodingChangesSummary, Task> _publish;
    private readonly Action<Exception> _diagnostic;
    private readonly Action? _replacementBlocked;
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenRegistration _runCancellation;
    private Task _loop = Task.CompletedTask;
    private CodingChangesSummary? _latest;
    private CodingChangesSummary? _lastGood;
    private bool _canRefresh;
    // The tracker delivered at least one overview: a later failure keeps it and only adds its notice.
    private bool _delivered;
    private bool _resume;
    private TimeSpan _lastRefresh;
    private FileSystemWatcher? _watcher;
    private long _workspaceRevision;
    private int _disposed;

    internal CodingChangesMonitor(string workspace, string directory, Guid sessionId, Guid messageId, Guid runId,
        Func<CodingChangesSummary, Task> publish, Action<Exception> diagnostic, Action? replacementBlocked = null)
    {
        _workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        _directory = directory;
        _sessionId = sessionId;
        _messageId = messageId;
        _runId = runId;
        _publish = publish;
        _diagnostic = diagnostic;
        _replacementBlocked = replacementBlocked;
        try { _tracker = new CodingGitChangeTracker(_workspace, directory); }
        catch (Exception exception) when (IsStorageError(exception)) { _initializationError = exception; }
    }

    internal static string StorageDirectory(string dataDirectory, Guid sessionId, Guid messageId) =>
        Path.Combine(dataDirectory, "Cache", "CodingChanges", sessionId.ToString("N"), messageId.ToString("N"));

    internal static string RunStorageDirectory(string dataDirectory, Guid sessionId, Guid messageId, Guid runId) =>
        Path.Combine(StorageDirectory(dataDirectory, sessionId, messageId), "runs", runId.ToString("N"));

    internal bool Owns(Guid sessionId, Guid messageId) => _sessionId == sessionId && _messageId == messageId && Volatile.Read(ref _disposed) == 0;

    internal static async Task<CodingChangesSummary> RecoverIndexLockAsync(string directory, CodingChangesSummary expected,
        CancellationToken cancellationToken = default)
    {
        if (!IsIndexLockFailure(expected)) return expected;
        var gate = PublicationGates.GetOrAdd(Path.GetFullPath(directory), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadLatestAsync(directory, cancellationToken).ConfigureAwait(false);
            if (current is null || current.SessionId != expected.SessionId || current.MessageId != expected.MessageId
                || current.RunId != expected.RunId || current.Revision != expected.Revision) return current ?? expected;
            if (!IsIndexLockFailure(current)) return current;
            if (!File.Exists(Path.Combine(directory, "git-baseline.json"))) return current;
            // LoadExisting requires the original manifest and validates its Git
            // tree. This repair never captures a replacement baseline or deletes
            // the repository's old index.lock; captures use a private index.
            using var tracker = new CodingGitChangeTracker(current.WorkspacePath, directory);
            var snapshot = await tracker.LoadExistingAsync(cancellationToken).ConfigureAwait(false);
            var repaired = current with
            {
                Files = snapshot.Files, IsPartial = snapshot.IsPartial, Notice = snapshot.Notice,
                UpdatedAt = snapshot.UpdatedAt,
                Revision = Math.Max(current.Revision + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            };
            repaired = LimitSnapshot(repaired);
            await WriteLatestAsync(directory, repaired, cancellationToken).ConfigureAwait(false);
            return repaired;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (IsStorageError(exception)) { return expected; }
        finally { gate.Release(); }

        static bool IsIndexLockFailure(CodingChangesSummary summary) => summary.ComparisonKind == "git-v1" && summary.IsPartial
            && summary.Notice?.Contains("index.lock", StringComparison.OrdinalIgnoreCase) == true;
    }

    internal static Task DeleteSessionStorageAsync(string dataDirectory, Guid sessionId) => Task.Run(() =>
    {
        var cacheRoot = Path.GetFullPath(Path.Combine(dataDirectory, "Cache", "CodingChanges"));
        var target = Path.GetFullPath(Path.Combine(cacheRoot, sessionId.ToString("N")));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(target), cacheRoot, comparison))
            throw new IOException("Der Sitzungscache liegt außerhalb des vorgesehenen Verzeichnisses.");
        if (!Directory.Exists(target)) return;
        // Refuse redirected roots and entries. Only the exact GUID-owned cache
        // is removed, after the repository has confirmed the session is gone.
        for (var ancestor = new DirectoryInfo(target); ancestor is not null; ancestor = ancestor.Parent)
            if (ancestor.Exists && ancestor.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Ein verknüpfter Sitzungscache wird nicht automatisch gelöscht.");
        var pending = new Stack<string>();
        var files = new List<string>();
        pending.Push(target);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Ein verknüpfter Eintrag im Sitzungscache wird nicht automatisch gelöscht.");
                if (attributes.HasFlag(FileAttributes.Directory)) pending.Push(entry);
                else files.Add(entry);
            }
        }
        // Git object files are read-only on Windows. All paths were validated above.
        foreach (var file in files) File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        Directory.Delete(target, recursive: true);
    });

    internal async Task StartAsync(bool resume, CancellationToken cancellationToken)
    {
        _latest = await ReadLatestAsync(_directory, cancellationToken).ConfigureAwait(false);
        if (_latest is not null && (_latest.ComparisonKind != "git-v1" || _latest.SessionId != _sessionId || _latest.MessageId != _messageId || _latest.RunId != _runId)) _latest = null;
        // The change overview runs beside the AI run and never holds it up: the baseline is taken in the background
        // from the moment the run begins, while the model is still loading and reading the prompt. A project whose
        // capture takes long shows its overview later; it does not start its run later.
        _resume = resume;
        if (_initializationError is not null)
        {
            _diagnostic(_initializationError);
            await PublishUnavailableAsync("Die Änderungsübersicht ist nicht verfügbar, weil der ursprüngliche Dateistand nicht gespeichert oder geladen werden konnte: " + _initializationError.Message,
                cancellationToken).ConfigureAwait(false);
            return;
        }
        try
        {
            _watcher = new FileSystemWatcher(_workspace) { IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            _watcher.Changed += WorkspaceChanged;
            _watcher.Created += WorkspaceChanged;
            _watcher.Deleted += WorkspaceChanged;
            _watcher.Renamed += WorkspaceChanged;
            _watcher.Error += (_, _) => Interlocked.Increment(ref _workspaceRevision);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception exception) when (IsStorageError(exception))
        { _watcher?.Dispose(); _watcher = null; _diagnostic(exception); }
        _runCancellation = cancellationToken.Register(static state => ((CodingChangesMonitor)state!).Cancel(), this);
        Baseline = BeginInBackgroundAsync(_stop.Token);
        _loop = PollAsync(_stop.Token);
    }

    /// <summary>Completes when the first attempt to take or load the baseline has ended, whatever its outcome.</summary>
    internal Task Baseline { get; private set; } = Task.CompletedTask;

    private async Task BeginInBackgroundAsync(CancellationToken cancellationToken)
    {
        try { await BeginAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (IsStorageError(exception))
        {
            _diagnostic(exception);
            // The poll loop tries again (a locked file, Git that was busy): the run must not stay without an overview.
            try
            {
                await PublishUnavailableAsync("Die Änderungsübersicht ist nicht verfügbar, weil der ursprüngliche Dateistand nicht gespeichert oder geladen werden konnte: " + exception.Message,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { _diagnostic(exception); }
    }

    /// <summary>Takes or loads the run's baseline and publishes the first overview.</summary>
    private async Task BeginAsync(CancellationToken cancellationToken)
    {
        if (_initializationError is not null) throw _initializationError;
        var snapshot = await Task.Run(() => _resume
            ? _tracker!.ContinueAsync(cancellationToken)
            : _tracker!.InitializeAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        _canRefresh = true;
        await PublishAsync(snapshot, force: true, cancellationToken).ConfigureAwait(false);
    }

    private void WorkspaceChanged(object sender, FileSystemEventArgs args)
    {
        var relative = Path.GetRelativePath(_workspace, args.FullPath);
        if (relative.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        Interlocked.Increment(ref _workspaceRevision);
    }

    internal void Cancel()
    {
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Baseline.ConfigureAwait(false);
            // Coalesce writes during a tool operation. Idle runs do not rehash
            // the project; a periodic safety scan covers missed watcher events.
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            long observedRevision = -1;
            var lastScan = Stopwatch.StartNew();
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var revision = Interlocked.Read(ref _workspaceRevision);
                if (!_canRefresh)
                {
                    // The baseline failed when the run began: try again instead of leaving the run without an overview.
                    try { await BeginAsync(cancellationToken).ConfigureAwait(false); }
                    catch (Exception exception) when (IsStorageError(exception)) { _diagnostic(exception); }
                    continue;
                }
                if (_watcher is not null && revision == observedRevision && lastScan.Elapsed < TimeSpan.FromMinutes(1)) continue;
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
                observedRevision = revision;
                lastScan.Restart();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { _diagnostic(exception); }
    }

    internal async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!_canRefresh) return;
        try
        {
            var started = Stopwatch.GetTimestamp();
            var snapshot = await Task.Run(() => _tracker!.RefreshAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            _lastRefresh = Stopwatch.GetElapsedTime(started);
            await PublishAsync(snapshot, force: false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _diagnostic(exception);
            await PublishUnavailableAsync("Die Dateiänderungen konnten nicht vollständig aktualisiert werden: " + exception.Message,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PublishAsync(CodingWorkspaceChangesSnapshot snapshot, bool force, CancellationToken cancellationToken)
    {
        if (!force && _latest is { } previous && previous.UpdatedAt == snapshot.UpdatedAt
            && previous.IsPartial == snapshot.IsPartial && previous.Notice == snapshot.Notice) return;
        var revision = Math.Max((_latest?.Revision ?? 0) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var summary = new CodingChangesSummary(_sessionId, _messageId, _runId, _workspace, revision,
            snapshot.UpdatedAt, snapshot.Files, snapshot.IsPartial, snapshot.Notice, "git-v1");
        _delivered = true;
        _lastGood = summary;
        await StoreAndPublishAsync(summary, cancellationToken).ConfigureAwait(false);
    }

    private Task PublishUnavailableAsync(string notice, CancellationToken cancellationToken)
    {
        var summary = new CodingChangesSummary(_sessionId, _messageId, _runId, _workspace,
            Math.Max((_latest?.Revision ?? 0) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            // The last overview the tracker delivered stays as it is (its files and counts); only without one the
            // overview is marked as incomplete, which the sidebar shows without numbers.
            DateTimeOffset.UtcNow, _lastGood?.Files ?? _latest?.Files ?? [], _lastGood?.IsPartial ?? !_delivered, notice, "git-v1");
        return StoreAndPublishAsync(summary, cancellationToken);
    }

    private async Task StoreAndPublishAsync(CodingChangesSummary summary, CancellationToken cancellationToken)
    {
        summary = LimitSnapshot(summary);
        var gate = PublicationGates.GetOrAdd(Path.GetFullPath(_directory), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteLatestAsync(_directory, summary, cancellationToken, _replacementBlocked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _diagnostic(exception);
            summary = summary with { IsPartial = true, Notice = "Die Änderungsübersicht konnte nicht dauerhaft gespeichert werden: " + exception.Message };
        }
        finally { gate.Release(); }
        _latest = summary;
        try { await _publish(summary).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { _diagnostic(exception); }
    }

    private static async Task WriteLatestAsync(string directory, CodingChangesSummary summary, CancellationToken cancellationToken,
        Action? replacementBlocked = null)
    {
        var temporary = Path.Combine(directory, $".latest-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(summary, JsonOptions);
            if (bytes.Length > MaximumSnapshotBytes) throw new IOException("Die Änderungsübersicht überschreitet das sichere Speicherlimit.");
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
            var replacement = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { File.Move(temporary, Path.Combine(directory, LatestFileName), overwrite: true); return; }
                catch (Exception exception) when (OperatingSystem.IsWindows()
                    && (exception is IOException or UnauthorizedAccessException)
                    && (exception.HResult & 0xffff) is 5 or 32 or 33
                    && replacement.Elapsed < TimeSpan.FromSeconds(5))
                {
                    replacementBlocked?.Invoke();
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task<CodingChangesSummary?> ReadLatestAsync(string directory, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(directory, LatestFileName);
        try
        {
            if (!File.Exists(path)) return null;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // Older releases persisted full patches for arbitrarily large datasets.
            // Never materialize that cache on app.ready/session changes or Stop.
            if (stream.Length > MaximumSnapshotBytes) return null;
            var summary = await JsonSerializer.DeserializeAsync<CodingChangesSummary>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            if (summary is null || summary.Files is null || !Path.IsPathFullyQualified(summary.WorkspacePath)
                || !summary.Files.All(static file => file is not null && file.Path is not null && file.Diff is not null)) return null;
            // Older immutable baselines/latest receipts also contain automatic PDF
            // revisions. Filter the read projection only; do not rewrite their journal.
            return await Task.Run(() => FilterGeneratedArtifacts(summary, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }

    internal static CodingChangesSummary FilterGeneratedArtifacts(CodingChangesSummary summary,
        CancellationToken cancellationToken = default)
    {
        var filter = CodingGeneratedArtifactFilter.Discover(summary.WorkspacePath, cancellationToken);
        // Overviews stored before packed assets were left out of the comparison still list them.
        var files = summary.Files.Where(file => !filter.IsExcluded(file.Path) && !CodingBinaryAssetFilter.IsAsset(file.Path)).ToArray();
        return files.Length == summary.Files.Count ? summary : summary with { Files = files };
    }

    internal static CodingChangesSummary LimitSnapshot(CodingChangesSummary summary)
    {
        const string notice = "Die Vorschau erreicht ihr Speicherlimit. Große Diffs oder weitere Dateieinträge werden ausgelassen; die Originaldateien und Vergleichsstände bleiben erhalten.";
        var limited = summary with { Files = [], IsPartial = true,
            Notice = string.IsNullOrEmpty(summary.Notice) ? notice : summary.Notice + " " + notice };
        var remaining = MaximumSnapshotBytes - JsonSerializer.SerializeToUtf8Bytes(limited, JsonOptions).Length;
        if (remaining < 0) throw new IOException("Die Metadaten der Änderungsübersicht überschreiten das sichere Speicherlimit.");
        var files = new List<CodingWorkspaceFileChange>();
        var changed = false;
        foreach (var original in summary.Files)
        {
            var file = original;
            var length = JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions).Length + 1;
            if (length > remaining)
            {
                changed = true;
                file = file with { Diff = string.Empty, DiffTruncated = true };
                length = JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions).Length + 1;
            }
            if (length > remaining) { changed = true; continue; }
            files.Add(file);
            remaining -= length;
        }
        return changed ? limited with { Files = files } : summary;
    }

    private static bool IsStorageError(Exception exception) =>
        // Git startup/job errors belong to this optional overview. They must
        // not prevent submitting or continuing the user's assistant run.
        exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or Win32Exception;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Cancel();
        _watcher?.Dispose();
        await _runCancellation.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
            // An explicit stop still records already completed file writes. This
            // scan has its own bounded cancellation rather than the cancelled run.
            // A large project needs longer than a small one: the budget follows the last scan (at least 15 s, at most 3 min).
            var budget = TimeSpan.FromSeconds(Math.Clamp(_lastRefresh.TotalSeconds * 3, 15, 180));
            using var finalScan = new CancellationTokenSource(budget);
            try { await RefreshAsync(finalScan.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                await PublishUnavailableAsync("Die abschließende Prüfung der Dateiänderungen wurde nicht vollständig beendet.",
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _tracker?.Dispose();
            _stop.Dispose();
        }
    }
}
