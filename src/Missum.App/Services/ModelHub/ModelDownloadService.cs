using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Missum.App.Services.ModelHub;

public enum ModelDownloadState { Queued, Running, Paused, Verifying, Completed, Failed, Canceled }

/// <summary>One quantization being downloaded. Persisted, so a paused or interrupted job resumes after a restart.</summary>
public sealed class ModelDownloadJob
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Repo { get; init; } = "";
    public string Commit { get; init; } = "";
    public string Label { get; init; } = "";
    public string Folder { get; init; } = "";
    public List<HubFile> Files { get; init; } = [];
    public string CatalogId { get; init; } = "";
    /// <summary>Repository path → local file with identical content (an update reuses it instead of downloading).</summary>
    public Dictionary<string, string> Reuse { get; init; } = new(StringComparer.Ordinal);
    public ModelDownloadState State { get; set; } = ModelDownloadState.Queued;
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FailedAt { get; set; }
    /// <summary>null while unknown, true once the gateway lists the model, false when its folder is not scanned.</summary>
    public bool? GatewayReady { get; set; }
    /// <summary>True when this download replaced an older version of the quantization in the same folder.</summary>
    public bool ReplacedOlder { get; set; }
    /// <summary>Disk space the removed older version gave back.</summary>
    public long ReplacedBytes { get; set; }
    /// <summary>Files of the older version that were in use (a loaded model); deleted as soon as they are free.</summary>
    public List<string> PendingRemoval { get; init; } = [];

    public long TotalBytes => Files.Sum(f => f.Size);
    [System.Text.Json.Serialization.JsonIgnore] public long DoneBytes { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public double BytesPerSecond { get; set; }
    /// <summary>While the connection is being restored: "Verbindung unterbrochen – neuer Versuch in 20 s".</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? Notice { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string Name => new HubModel(Repo, default, null, false).Name;
    [System.Text.Json.Serialization.JsonIgnore] public double Progress => TotalBytes == 0 ? 0 : Math.Clamp(DoneBytes / (double)TotalBytes, 0, 1);
    [System.Text.Json.Serialization.JsonIgnore] public bool IsActive => State is ModelDownloadState.Queued or ModelDownloadState.Running or ModelDownloadState.Verifying;
}

/// <summary>
/// Downloads GGUF quantizations into the Hugging Face cache layout the native catalog scans:
/// &lt;folder&gt;\hub\models--unsloth--X\snapshots\&lt;commit&gt;\&lt;path&gt;. Each file is staged as
/// ".download\&lt;path&gt;.part" (never a *.gguf name, so the catalog ignores it), resumed with HTTP
/// Range requests, checked against its SHA-256 and moved into place; the -00001- part comes last
/// and refs/main is written at the very end. One job runs at a time.
/// The service is the app's background download service: Missum starts it at launch and it runs
/// independently of the open mode and page. A dropped or stalled connection does not fail a job:
/// the file resumes at its last byte after a short wait, for as long as the connection keeps
/// coming back. A finished download replaces the older version of its quantization in the folder.
/// </summary>
public sealed class ModelDownloadService : IAsyncDisposable
{
    public const long FreeSpaceMargin = 5L * 1000 * 1000 * 1000;
    /// <summary>Attempts in a row without a single new byte before a job counts as failed (about an hour).</summary>
    public const int MaxAttemptsWithoutProgress = 60;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly ILogger<ModelDownloadService> _logger;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>?>>? _gatewayModels;
    private readonly Func<string, IReadOnlyList<string>, string, CancellationToken, Task>? _versionReplaced;
    private readonly HttpClient _http;
    private readonly string _stateFile;
    private readonly List<ModelDownloadJob> _jobs = [];
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _worker;
    private CancellationTokenSource? _current;
    private string? _currentId;
    private DateTimeOffset _lastNotify;

    /// <param name="versionReplaced">
    /// Called after an update removed older versions: download folder, their gateway ids and the new id,
    /// so settings that named an old version (selected model, context limit) can move to the new one.
    /// </param>
    public ModelDownloadService(ILogger<ModelDownloadService> logger, string dataDirectory,
        Func<string, CancellationToken, Task<IReadOnlyList<string>?>>? gatewayModels = null, HttpMessageHandler? handler = null,
        Func<string, IReadOnlyList<string>, string, CancellationToken, Task>? versionReplaced = null)
    {
        _logger = logger;
        _gatewayModels = gatewayModels;
        _versionReplaced = versionReplaced;
        // New connections after a network change: no pooled socket outlives a few minutes, and a dead
        // address fails within 30 s instead of the system's TCP timeout.
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            })
            : new HttpClient(handler);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Missum", typeof(ModelDownloadService).Assembly.GetName().Version?.ToString(3) ?? "2.0"));
        _stateFile = Path.Combine(dataDirectory, "ModelHub", "downloads.json");
        Load();
        _worker = Task.Run(() => WorkAsync(_lifetime.Token));
    }

    /// <summary>Raised on state changes and, while downloading, a few times per second.</summary>
    public event Action? Changed;

    public IReadOnlyList<ModelDownloadJob> Jobs
    {
        get { lock (_gate) return _jobs.ToList(); }
    }

    /// <summary>Base address for downloads; tests point it at a local server.</summary>
    internal Func<string, string, string, Uri> ResolveUri { get; set; } = HuggingFaceHubClient.ResolveUri;

    /// <summary>No byte for this long (or no answer to a request) counts as a dropped connection.</summary>
    internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Wait before the n-th attempt in a row without progress: 2, 5, 10, 20, 30 s, then every minute.</summary>
    internal Func<int, TimeSpan> RetryDelay { get; set; } = attempt => TimeSpan.FromSeconds(attempt switch { <= 1 => 2, 2 => 5, 3 => 10, 4 => 20, 5 => 30, _ => 60 });

    /// <summary>How often files of a replaced version that were in use are tried again.</summary>
    internal TimeSpan RemovalRetryInterval { get; set; } = TimeSpan.FromMinutes(1);

    public ModelDownloadJob? Find(string repo, string commit, string label)
    {
        lock (_gate)
            return _jobs.LastOrDefault(j => j.Repo == repo && j.Commit == commit && j.Label == label && j.State != ModelDownloadState.Canceled);
    }

    /// <summary>
    /// Bytes a new download still has to write to disk: files already in place, files reused from an
    /// older snapshot (hard link) and partial files that resume are not counted twice.
    /// </summary>
    public static long BytesToDownload(string folder, string repo, string commit, HubQuantization quantization, IReadOnlyDictionary<string, string>? reuse = null)
    {
        long bytes = 0;
        foreach (var file in quantization.AllFiles)
        {
            var target = ModelHubCatalogId.FilePath(folder, repo, commit, file.Path);
            if (File.Exists(target) && new FileInfo(target).Length == file.Size) continue;
            if (reuse is not null && reuse.TryGetValue(file.Path, out var source) && File.Exists(source)) continue;
            var part = Path.Combine(ModelHubCatalogId.SnapshotFolder(folder, repo, commit), ".download", file.Path.Replace('/', Path.DirectorySeparatorChar) + ".part");
            bytes += file.Size - (File.Exists(part) ? Math.Min(file.Size, new FileInfo(part).Length) : 0);
        }
        return bytes;
    }

    /// <summary>What queued and running downloads on the same drive still need.</summary>
    public long PendingBytesOnDrive(string folder)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        lock (_gate)
            return _jobs.Where(j => j.IsActive || j.State == ModelDownloadState.Paused)
                .Where(j => string.Equals(Path.GetPathRoot(j.Folder), root, StringComparison.OrdinalIgnoreCase))
                .Sum(j => Math.Max(0, j.TotalBytes - j.DoneBytes));
    }

    /// <summary>True when every file of the quantization is already in place.</summary>
    public static bool IsInstalled(string folder, string repo, string commit, HubQuantization quantization) =>
        quantization.AllFiles.All(file =>
        {
            var path = ModelHubCatalogId.FilePath(folder, repo, commit, file.Path);
            return File.Exists(path) && new FileInfo(path).Length == file.Size;
        });

    public ModelDownloadJob Enqueue(HubModelDetails details, HubQuantization quantization, string folder, IReadOnlyDictionary<string, string>? reuse = null)
    {
        var full = Path.GetFullPath(folder);
        List<ModelDownloadJob> superseded;
        lock (_gate)
        {
            // An unfinished download of an older version of the same quantization is obsolete: the new one
            // replaces that version anyway, and two versions finishing in either order must not delete each other.
            superseded = _jobs.Where(j => j.Repo == details.Id && j.Label == quantization.Label && j.Commit != details.Commit
                && SameFolder(j.Folder, full) && j.State is not (ModelDownloadState.Canceled or ModelDownloadState.Completed)).ToList();
            foreach (var old in superseded) StopCore(old);
        }
        foreach (var old in superseded) DeleteStagingWhenReleased(old);
        lock (_gate)
        {
            var existing = _jobs.LastOrDefault(j => j.Repo == details.Id && j.Commit == details.Commit && j.Label == quantization.Label
                && j.State is not (ModelDownloadState.Canceled or ModelDownloadState.Completed));
            if (existing is not null)
            {
                if (existing.State is ModelDownloadState.Paused or ModelDownloadState.Failed) { existing.State = ModelDownloadState.Queued; existing.Error = null; existing.FailedAt = null; }
                Save();
                _signal.Release();
                Notify(force: true);
                return existing;
            }
            // Companions first, then the remaining parts, the -00001- part last: the catalog sees the model only when complete.
            var ordered = quantization.Companions.Concat(quantization.Parts.Skip(1)).Append(quantization.Primary).ToList();
            var job = new ModelDownloadJob
            {
                Repo = details.Id,
                Commit = details.Commit,
                Label = quantization.Label,
                Folder = full,
                Files = ordered,
                CatalogId = ModelHubCatalogId.For(details.Id, details.Commit, quantization.Primary.Path),
                Reuse = reuse is null ? new(StringComparer.Ordinal) : new(reuse, StringComparer.Ordinal),
            };
            job.DoneBytes = MeasureDone(job);
            _jobs.Add(job);
            Save();
            _signal.Release();
            Notify(force: true);
            return job;
        }
    }

    public void Pause(string id)
    {
        lock (_gate)
        {
            if (Get(id) is not { IsActive: true } job) return;
            job.State = ModelDownloadState.Paused;
            if (_currentId == id) _current?.Cancel();
            Save();
        }
        Notify(force: true);
    }

    public void Resume(string id)
    {
        lock (_gate)
        {
            if (Get(id) is not { State: ModelDownloadState.Paused or ModelDownloadState.Failed } job) return;
            job.State = ModelDownloadState.Queued;
            job.Error = null;
            job.FailedAt = null;
            Save();
        }
        _signal.Release();
        Notify(force: true);
    }

    /// <summary>Stops the job and deletes its partial files; finished files of other jobs stay.</summary>
    public void Cancel(string id)
    {
        ModelDownloadJob? job;
        lock (_gate)
        {
            job = Get(id);
            if (job is null || job.State == ModelDownloadState.Completed) return;
            StopCore(job);
        }
        DeleteStagingWhenReleased(job);
        Notify(force: true);
    }

    /// <summary>Marks the job canceled and stops it if it runs; the caller holds the lock.</summary>
    private void StopCore(ModelDownloadJob job)
    {
        job.State = ModelDownloadState.Canceled;
        job.Notice = null;
        if (_currentId == job.Id) _current?.Cancel();
        Save();
    }

    /// <summary>The worker may still hold the part file for a moment; delete once it let go.</summary>
    private void DeleteStagingWhenReleased(ModelDownloadJob job) =>
        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                lock (_gate) if (_currentId != job.Id) break;
                await Task.Delay(100).ConfigureAwait(false);
            }
            DeleteStaging(job);
            Notify(force: true);
        });

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes a finished, failed or canceled job from the list.</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            if (Get(id) is not { } job || job.IsActive || job.State == ModelDownloadState.Paused) return;
            _jobs.Remove(job);
            Save();
        }
        Notify(force: true);
    }

    private ModelDownloadJob? Get(string id) => _jobs.FirstOrDefault(j => j.Id == id);

    private async Task WorkAsync(CancellationToken lifetime)
    {
        RetryPendingRemovals();
        while (!lifetime.IsCancellationRequested)
        {
            ModelDownloadJob? job;
            bool pending;
            lock (_gate)
            {
                job = _jobs.FirstOrDefault(j => j.State == ModelDownloadState.Queued);
                pending = _jobs.Any(j => j.PendingRemoval.Count > 0);
            }
            if (job is null)
            {
                // Idle: files of a replaced version that were still loaded are tried again now and then.
                try { await _signal.WaitAsync(pending ? RemovalRetryInterval : Timeout.InfiniteTimeSpan, lifetime).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (pending) RetryPendingRemovals();
                continue;
            }
            using var current = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            lock (_gate)
            {
                if (job.State != ModelDownloadState.Queued) continue;
                job.State = ModelDownloadState.Running;
                _current = current;
                _currentId = job.Id;
                Save();
            }
            Notify(force: true);
            try
            {
                await RunJobAsync(job, current.Token).ConfigureAwait(false);
                // The new version is complete and verified: only now does the old one go.
                var replaced = ReplaceOlderVersions(job);
                lock (_gate) { job.State = ModelDownloadState.Completed; job.BytesPerSecond = 0; job.Notice = null; Save(); }
                Notify(force: true);
                if (replaced.OldCatalogIds.Count > 0) _ = ReportReplacedAsync(job, replaced.OldCatalogIds, lifetime);
                _ = ConfirmGatewayAsync(job, lifetime);
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested)
            {
                // Paused, canceled or the app is closing: the part files stay for a later resume.
                lock (_gate)
                {
                    if (job.State is ModelDownloadState.Running or ModelDownloadState.Verifying)
                        job.State = lifetime.IsCancellationRequested ? ModelDownloadState.Queued : ModelDownloadState.Paused;
                    job.BytesPerSecond = 0;
                    job.Notice = null;
                    Save();
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ModelHubLog.DownloadFailed(_logger, exception, job.Repo, job.Label);
                lock (_gate)
                {
                    job.State = ModelDownloadState.Failed;
                    job.Error = Friendly(exception);
                    job.FailedAt = DateTimeOffset.UtcNow;
                    job.BytesPerSecond = 0;
                    job.Notice = null;
                    Save();
                }
            }
            finally
            {
                lock (_gate) { _current = null; _currentId = null; }
                Notify(force: true);
            }
        }
    }

    private async Task RunJobAsync(ModelDownloadJob job, CancellationToken cancellationToken)
    {
        var snapshot = ModelHubCatalogId.SnapshotFolder(job.Folder, job.Repo, job.Commit);
        Directory.CreateDirectory(snapshot);
        job.DoneBytes = MeasureDone(job);
        // Files an update takes over from the older version are hard links: they need no space.
        var remaining = job.TotalBytes - job.DoneBytes - job.Files
            .Where(f => !File.Exists(ModelHubCatalogId.FilePath(job.Folder, job.Repo, job.Commit, f.Path)) && !File.Exists(PartPath(job, f)))
            .Where(f => job.Reuse.TryGetValue(f.Path, out var source) && File.Exists(source) && new FileInfo(source).Length == f.Size)
            .Sum(f => f.Size);
        var drive = new DriveInfo(Path.GetPathRoot(snapshot)!);
        if (drive.IsReady && drive.AvailableFreeSpace < remaining + FreeSpaceMargin)
            throw new IOException($"Nicht genug Speicherplatz auf {drive.Name}: frei {ModelHubFormat.Gigabytes(drive.AvailableFreeSpace)}, benötigt {ModelHubFormat.Gigabytes(remaining + FreeSpaceMargin)} (inkl. 5 GB Reserve).");

        foreach (var file in job.Files)
        {
            var target = ModelHubCatalogId.FilePath(job.Folder, job.Repo, job.Commit, file.Path);
            if (File.Exists(target) && new FileInfo(target).Length == file.Size) continue;
            if (TryReuse(job, file, target)) { job.DoneBytes = MeasureDone(job); Notify(force: true); continue; }
            var part = PartPath(job, file);
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            for (var attempt = 0; ; attempt++)
            {
                await DownloadWithRetriesAsync(job, file, part, cancellationToken).ConfigureAwait(false);
                SetWorking(job, ModelDownloadState.Verifying);
                Notify(force: true);
                if (file.Sha256 is null || await HashMatchesAsync(part, file.Sha256, cancellationToken).ConfigureAwait(false)) break;
                // A damaged file starts over once; a second mismatch is an error.
                File.Delete(part);
                job.DoneBytes = MeasureDone(job);
                if (attempt >= 1) throw new InvalidDataException($"Prüfsumme von {file.Path} stimmt nicht – die Datei wurde verworfen.");
                SetWorking(job, ModelDownloadState.Running);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(part, target, overwrite: true);
            SetWorking(job, ModelDownloadState.Running);
        }
        // refs/main last: written like huggingface_hub, without BOM and line break.
        var refs = Path.Combine(ModelHubCatalogId.RepositoryFolder(job.Folder, job.Repo), "refs");
        Directory.CreateDirectory(refs);
        await File.WriteAllTextAsync(Path.Combine(refs, "main"), job.Commit, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        TryDeleteEmpty(Path.Combine(snapshot, ".download"));
        job.DoneBytes = job.TotalBytes;
    }

    /// <summary>Switches between downloading and verifying, but never undoes a pause or cancel.</summary>
    private void SetWorking(ModelDownloadJob job, ModelDownloadState state)
    {
        lock (_gate) if (job.State is ModelDownloadState.Running or ModelDownloadState.Verifying) job.State = state;
        CancelIfStopped(job);
    }

    private void CancelIfStopped(ModelDownloadJob job)
    {
        lock (_gate) if (job.State is ModelDownloadState.Paused or ModelDownloadState.Canceled && _currentId == job.Id) _current?.Cancel();
    }

    /// <summary>
    /// An unchanged file of an older snapshot becomes part of the new one without a download:
    /// a hard link on the same NTFS volume (no extra space), otherwise a copy.
    /// </summary>
    private static bool TryReuse(ModelDownloadJob job, HubFile file, string target)
    {
        if (!job.Reuse.TryGetValue(file.Path, out var source) || !File.Exists(source) || new FileInfo(source).Length != file.Size) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!CreateHardLink(target, source, IntPtr.Zero)) File.Copy(source, target, overwrite: false);
            return File.Exists(target) && new FileInfo(target).Length == file.Size;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    /// <summary>
    /// Loads one file, riding out dropped connections: a network error, an overloaded server (408, 429, 5xx)
    /// or a stall resumes the file at its last byte after a short wait. The count of attempts starts over
    /// whenever an attempt got data, so only a connection that stays down fails the job.
    /// </summary>
    private async Task DownloadWithRetriesAsync(ModelDownloadJob job, HubFile file, string part, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            var before = File.Exists(part) ? new FileInfo(part).Length : 0;
            try
            {
                await DownloadFileAsync(job, file, part, cancellationToken).ConfigureAwait(false);
                if (job.Notice is not null) { job.Notice = null; Notify(force: true); }
                return;
            }
            catch (TransientDownloadException exception) when (!cancellationToken.IsCancellationRequested)
            {
                var after = File.Exists(part) ? new FileInfo(part).Length : 0;
                failures = after > before ? 1 : failures + 1;
                if (failures >= MaxAttemptsWithoutProgress)
                    throw new HttpRequestException($"Die Verbindung zu Hugging Face kam nicht wieder ({exception.Message}). Der Download kann fortgesetzt werden.", exception);
                var delay = RetryDelay(failures);
                ModelHubLog.DownloadRetrying(_logger, exception.InnerException ?? exception, job.Repo, job.Label, failures, delay.TotalSeconds);
                job.BytesPerSecond = 0;
                job.Notice = $"Verbindung unterbrochen – neuer Versuch in {Math.Ceiling(delay.TotalSeconds):0} s";
                Notify(force: true);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                job.Notice = "Verbindung wird wiederhergestellt …";
                Notify(force: true);
            }
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    private async Task DownloadFileAsync(ModelDownloadJob job, HubFile file, string part, CancellationToken cancellationToken)
    {
        var existing = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (existing == file.Size && file.Size > 0) return;
        var others = MeasureDone(job) - Math.Min(existing, file.Size);
        if (existing > file.Size) { File.Delete(part); existing = 0; }
        // Every wait on the network ends after StallTimeout without data: a silently dropped
        // connection (sleep, network switch, a virtual adapter coming up) would otherwise hang forever.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        // Always ask the resolve URL again: the signed CDN address it redirects to expires.
        using var request = new HttpRequestMessage(HttpMethod.Get, ResolveUri(job.Repo, job.Commit, file.Path));
        if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
        HttpResponseMessage sent;
        try { sent = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false); }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TransientDownloadException($"Hugging Face antwortete {StallTimeout.TotalSeconds:0} s lang nicht", exception);
        }
        catch (HttpRequestException exception) when (exception.StatusCode is null)
        {
            throw new TransientDownloadException(exception.Message, exception);
        }
        using var response = sent;
        if (IsTransient(response.StatusCode))
            throw new TransientDownloadException($"Hugging Face antwortete mit {(int)response.StatusCode}");
        if (existing > 0 && response.StatusCode == HttpStatusCode.OK)
        {
            // The server ignored the range: start this file from the beginning.
            existing = 0;
        }
        else if (existing > 0 && (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != existing))
            throw new HttpRequestException($"Der Server setzte {file.Path} nicht an Byte {existing} fort ({(int)response.StatusCode}).");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(response.StatusCode == HttpStatusCode.NotFound
                ? $"{file.Path} gibt es auf Hugging Face nicht mehr."
                : $"Hugging Face antwortete beim Laden von {file.Path} mit {(int)response.StatusCode}.");

        Stream source;
        try { source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new TransientDownloadException(exception.Message, exception);
        }
        await using var body = source;
        await using var target = new FileStream(part, existing > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
        var buffer = new byte[8 << 20];
        var written = existing;
        var window = System.Diagnostics.Stopwatch.StartNew();
        var windowBytes = 0L;
        while (true)
        {
            int read;
            stall.CancelAfter(StallTimeout);
            try { read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TransientDownloadException($"seit {StallTimeout.TotalSeconds:0} s kamen keine Daten an", exception);
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
            {
                // Read errors are the network's ("response ended prematurely", connection reset); write errors below are the disk's.
                throw new TransientDownloadException(exception.Message, exception);
            }
            if (read == 0) break;
            if (job.Notice is not null) job.Notice = null;
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            written += read;
            windowBytes += read;
            job.DoneBytes = others + written;
            if (window.Elapsed > TimeSpan.FromSeconds(1))
            {
                // Exponential smoothing: a raw one-second rate jumps with every network burst,
                // which made speed and remaining time flicker in the downloads panel.
                var rate = windowBytes / window.Elapsed.TotalSeconds;
                job.BytesPerSecond = job.BytesPerSecond > 0 ? job.BytesPerSecond * 0.8 + rate * 0.2 : rate;
                windowBytes = 0;
                window.Restart();
            }
            Notify();
        }
        await target.FlushAsync(cancellationToken).ConfigureAwait(false);
        // A connection closed early resumes; more bytes than Hugging Face lists is no network hiccup.
        if (written < file.Size) throw new TransientDownloadException($"{file.Path} kam unvollständig an ({written} von {file.Size} Bytes)");
        if (written > file.Size) throw new IOException($"{file.Path} ist größer als angegeben ({written} statt {file.Size} Bytes).");
    }

    /// <summary>A network problem that a later attempt at the same byte can fix.</summary>
    private sealed class TransientDownloadException(string message, Exception? inner = null) : Exception(message, inner);

    private static async Task<bool> HashMatchesAsync(string path, string expected, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Bytes already on disk: finished files plus partial files.</summary>
    private static long MeasureDone(ModelDownloadJob job)
    {
        long done = 0;
        foreach (var file in job.Files)
        {
            var target = ModelHubCatalogId.FilePath(job.Folder, job.Repo, job.Commit, file.Path);
            if (File.Exists(target) && new FileInfo(target).Length == file.Size) { done += file.Size; continue; }
            var part = PartPath(job, file);
            if (File.Exists(part)) done += Math.Min(file.Size, new FileInfo(part).Length);
        }
        return done;
    }

    internal static string PartPath(ModelDownloadJob job, HubFile file) =>
        Path.Combine(ModelHubCatalogId.SnapshotFolder(job.Folder, job.Repo, job.Commit), ".download", file.Path.Replace('/', Path.DirectorySeparatorChar) + ".part");

    private static void DeleteStaging(ModelDownloadJob job)
    {
        foreach (var file in job.Files)
        {
            try { File.Delete(PartPath(job, file)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        TryDeleteEmpty(Path.Combine(ModelHubCatalogId.SnapshotFolder(job.Folder, job.Repo, job.Commit), ".download"));
    }

    private static void TryDeleteEmpty(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            foreach (var child in Directory.GetDirectories(folder)) TryDeleteEmpty(child);
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The finished download replaces the older versions of its quantization in the same folder. Files that
    /// another unfinished download still takes over (its reuse sources) stay until that one is done.
    /// </summary>
    private ModelVersionCleanup ReplaceOlderVersions(ModelDownloadJob job)
    {
        try
        {
            HashSet<string> keep;
            lock (_gate)
                keep = _jobs.Where(j => !ReferenceEquals(j, job) && j.State is not (ModelDownloadState.Completed or ModelDownloadState.Canceled))
                    .SelectMany(j => j.Reuse.Values).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var result = ModelHubVersionCleanup.RemoveOlderCopies(job.Folder, job.Repo, job.Commit, job.Label, job.Files.Select(f => f.Path), keep);
            if (result.Removed.Count == 0 && result.InUse.Count == 0) return result;
            var kept = ModelHubCatalogId.SnapshotFolder(job.Folder, job.Repo, job.Commit) + Path.DirectorySeparatorChar;
            lock (_gate)
            {
                job.ReplacedOlder = true;
                job.ReplacedBytes += result.FreedBytes;
                foreach (var path in result.InUse)
                    if (!job.PendingRemoval.Contains(path, StringComparer.OrdinalIgnoreCase)) job.PendingRemoval.Add(path);
                foreach (var other in _jobs)
                {
                    // Nothing in the snapshot that was just completed may ever be deleted as an old version.
                    if (!ReferenceEquals(other, job)) other.PendingRemoval.RemoveAll(path => path.StartsWith(kept, StringComparison.OrdinalIgnoreCase));
                }
                // Finished downloads of the replaced versions are gone from disk: their cards go too.
                _jobs.RemoveAll(j => !ReferenceEquals(j, job) && j.State == ModelDownloadState.Completed && j.Repo == job.Repo
                    && j.Label == job.Label && j.Commit != job.Commit && SameFolder(j.Folder, job.Folder));
                Save();
            }
            ModelHubLog.VersionReplaced(_logger, job.Repo, job.Label, result.Removed.Count, result.InUse.Count, result.FreedBytes);
            return result;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The new version is in place either way; an old copy that stays is no download error.
            ModelHubLog.Minor(_logger, exception, "replace older version");
            return ModelVersionCleanup.None;
        }
    }

    /// <summary>Deletes files of replaced versions that were in use before (the runtime has let go of them by now).</summary>
    private void RetryPendingRemovals()
    {
        List<(ModelDownloadJob Job, List<string> Paths)> pending;
        lock (_gate) pending = _jobs.Where(j => j.PendingRemoval.Count > 0).Select(j => (j, j.PendingRemoval.ToList())).ToList();
        if (pending.Count == 0) return;
        var changed = false;
        foreach (var (job, paths) in pending)
        {
            try
            {
                var (freed, inUse) = ModelHubVersionCleanup.RetryRemoval(paths);
                if (inUse.Count == paths.Count) continue;
                lock (_gate)
                {
                    job.ReplacedBytes += freed;
                    job.PendingRemoval.RemoveAll(path => !inUse.Contains(path, StringComparer.OrdinalIgnoreCase));
                }
                changed = true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ModelHubLog.Minor(_logger, exception, "remove older version"); }
        }
        if (!changed) return;
        lock (_gate) Save();
        Notify(force: true);
    }

    /// <summary>Lets settings that named a replaced version (selected model, context limit) follow the new one.</summary>
    private async Task ReportReplacedAsync(ModelDownloadJob job, IReadOnlyList<string> oldIds, CancellationToken cancellationToken)
    {
        if (_versionReplaced is null) return;
        try { await _versionReplaced(job.Folder, oldIds, job.CatalogId, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ModelHubLog.Minor(_logger, exception, "move settings to new version"); }
    }

    /// <summary>After a download, waits until the gateway lists the model (its catalog rescans every 10 s).</summary>
    private async Task ConfirmGatewayAsync(ModelDownloadJob job, CancellationToken cancellationToken)
    {
        if (_gatewayModels is null) return;
        for (var attempt = 0; attempt < 12 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                // null: the gateway does not scan this folder.
                var models = await _gatewayModels(job.Folder, cancellationToken).ConfigureAwait(false);
                if (models is null) { lock (_gate) job.GatewayReady = false; Notify(force: true); return; }
                if (models.Contains(job.CatalogId, StringComparer.OrdinalIgnoreCase))
                {
                    lock (_gate) { job.GatewayReady = true; Save(); }
                    Notify(force: true);
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ModelHubLog.Minor(_logger, exception, "gateway model check"); return; }
        }
    }

    private static string Friendly(Exception exception) => exception switch
    {
        HttpRequestException http when http.Message.Length > 0 => http.Message,
        IOException io when io.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) => "Der Datenträger ist voll.",
        IOException io => io.Message,
        UnauthorizedAccessException => "In den Download-Ordner kann nicht geschrieben werden.",
        _ => exception.Message,
    };

    private void Notify(bool force = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (!force && now - _lastNotify < TimeSpan.FromMilliseconds(300)) return;
        _lastNotify = now;
        try { Changed?.Invoke(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ModelHubLog.Minor(_logger, exception, "download listener"); }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_stateFile)) return;
            var jobs = JsonSerializer.Deserialize<List<ModelDownloadJob>>(File.ReadAllText(_stateFile), Json) ?? [];
            foreach (var job in jobs)
            {
                // A download interrupted by closing Missum continues; paused ones wait for the user.
                if (job.State is ModelDownloadState.Running or ModelDownloadState.Verifying) job.State = ModelDownloadState.Queued;
                job.DoneBytes = job.State == ModelDownloadState.Completed ? job.TotalBytes : MeasureDone(job);
                _jobs.Add(job);
            }
            if (_jobs.Any(j => j.State == ModelDownloadState.Queued)) _signal.Release();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            ModelHubLog.StateFailed(_logger, exception, "read");
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
            var temporary = _stateFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_jobs, Json));
            File.Move(temporary, _stateFile, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ModelHubLog.StateFailed(_logger, exception, "save");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await _worker.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) { }
        _http.Dispose();
        _lifetime.Dispose();
        _signal.Dispose();
    }
}
