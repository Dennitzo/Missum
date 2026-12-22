using System.Diagnostics;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Coding;

namespace Missum.App.Services;

/// <summary>
/// Supervises one detachable client tool (coding.command, math.*, research.code.*, science.buildPublication).
/// Uploads a bounded progress heartbeat at least every <see cref="BackgroundProcessTools.ProgressInterval"/>,
/// also while the tool reports no output, and turns a gateway stop request into a tool-only cancellation.
/// </summary>
internal sealed class BackgroundProcessMonitor : IAsyncDisposable
{
    internal const string CommandStoppedErrorCode = "client.command_stopped_by_monitor";
    internal const string ToolStoppedErrorCode = "client.tool_stopped_by_monitor";
    internal const string CommandStoppedReason = "Die Prozessüberwachung hat diesen Befehl beendet.";
    internal const string ToolStoppedReason = "Die Prozessüberwachung hat dieses Werkzeug beendet.";
    internal const string UserStoppedReason = "Der Nutzer hat diesen Prozess in Missum gestoppt. Starte ihn nicht von dir aus erneut; "
        + "arbeite ohne ihn weiter.";
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions JsonOptions = MissumAiProtocol.CreateJsonOptions();
    private readonly string _proposalId;
    private readonly string _tool;
    private readonly Func<ClientToolProgress, CancellationToken, Task<ClientToolProgressResponse>> _upload;
    private readonly Action<Exception>? _deferred;
    private readonly TimeSpan _interval;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _uploadGate = new(1, 1);
    private readonly object _gate = new();
    private CodingCommandProgress? _latest;
    private long _latestObservedAt;
    private long _revision;
    private long _lastElapsed;
    private long _nextUpload;
    private int? _processId;
    private Task _heartbeat = Task.CompletedTask;
    private int _disposed;

    internal BackgroundProcessMonitor(string proposalId, string tool,
        Func<ClientToolProgress, CancellationToken, Task<ClientToolProgressResponse>> upload,
        Action<Exception>? deferred = null, TimeSpan? interval = null, TimeSpan? firstUpload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        _proposalId = proposalId;
        _tool = tool;
        _upload = upload ?? throw new ArgumentNullException(nameof(upload));
        _deferred = deferred;
        _interval = interval ?? BackgroundProcessTools.ProgressInterval;
        if (_interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        _nextUpload = (long)(firstUpload ?? TimeSpan.FromSeconds(1)).TotalMilliseconds;
    }

    /// <summary>Cancelled only by a stop request for this tool, from the gateway or from the user.</summary>
    internal CancellationToken StopToken => _stop.Token;
    internal bool StopRequested => _stop.IsCancellationRequested;
    internal string? StopReason { get; private set; }
    internal bool StoppedByUser { get; private set; }

    /// <summary>The user ends this process in the overview; the run goes on and gets the partial output.</summary>
    internal async Task StopByUserAsync()
    {
        if (_stop.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
        StoppedByUser = true;
        StopReason = UserStoppedReason;
        try { await _stop.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* The process ended by itself in the same moment. */ }
    }

    internal CodingCommandProgress? Latest
    {
        get { lock (_gate) return _latest; }
    }

    /// <summary>Starts the timer heartbeat. It runs until disposal or the run's cancellation.</summary>
    internal void Start(CancellationToken cancellationToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        _heartbeat = RunHeartbeatAsync(linked.Token, cancellationToken).ContinueWith(_ => linked.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Records the newest local process observation; the next upload carries its bounded tails.</summary>
    internal void Observe(CodingCommandProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        lock (_gate)
        {
            _latest = progress;
            _latestObservedAt = _elapsed.ElapsedMilliseconds;
        }
    }

    /// <summary>Uploads progress when it is due. Monitoring outages are deferred, never a tool failure.</summary>
    internal async Task UploadIfDueAsync(CancellationToken cancellationToken)
    {
        if (_stop.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
        if (!await _uploadGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false)) return;
        try
        {
            if (_elapsed.ElapsedMilliseconds < Interlocked.Read(ref _nextUpload) || _stop.IsCancellationRequested) return;
            Interlocked.Exchange(ref _nextUpload, _elapsed.ElapsedMilliseconds + (long)_interval.TotalMilliseconds);
            var progress = CreateProgress();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(UploadTimeout);
            try
            {
                var receipt = await _upload(progress, timeout.Token).ConfigureAwait(false);
                if (receipt.StopRequested && !_stop.IsCancellationRequested)
                {
                    StopReason = string.IsNullOrWhiteSpace(receipt.Reason)
                        ? _tool == ClientToolNames.CodingCommand ? CommandStoppedReason : ToolStoppedReason
                        : receipt.Reason;
                    await _stop.CancelAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                && exception is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidDataException)
            {
                // A temporary monitoring outage is not a process failure. Keep collecting
                // output and retry with the next bounded heartbeat.
                _deferred?.Invoke(exception);
            }
        }
        finally { _uploadGate.Release(); }
    }

    /// <summary>The bounded observation uploaded to the gateway; time and process identity stay monotonic.</summary>
    internal ClientToolProgress CreateProgress()
    {
        lock (_gate)
        {
            var latest = _latest;
            var elapsed = Math.Max(_lastElapsed, _elapsed.ElapsedMilliseconds);
            _lastElapsed = elapsed;
            var stdout = BackgroundProcessTools.Tail(latest?.Stdout ?? string.Empty);
            var stderr = BackgroundProcessTools.Tail(latest?.Stderr ?? string.Empty);
            var truncated = (latest?.Truncated ?? false) || stdout.Length != (latest?.Stdout.Length ?? 0)
                || stderr.Length != (latest?.Stderr.Length ?? 0);
            // Multi-process tools (for example Lean preparation and check) start several
            // processes; the gateway accepts one stable process identity per proposal.
            var processId = latest?.ProcessId;
            if (processId is { } pid)
            {
                if (_processId is null) _processId = pid;
                else if (_processId != pid) processId = null;
            }
            long? lastOutput = latest?.LastOutputElapsedMilliseconds is { } output
                ? Math.Clamp(_latestObservedAt - latest.ElapsedMilliseconds + output, 0, elapsed) : null;
            return new ClientToolProgress(_proposalId, Interlocked.Increment(ref _revision), elapsed, stdout, stderr, truncated,
                processId, latest?.CpuMilliseconds, latest?.WorkingSetBytes, lastOutput, latest?.OutputCharacters);
        }
    }

    /// <summary>Failed receipt for a tool the gateway stopped. coding.command keeps its established error code.</summary>
    internal ClientToolResult StoppedResult()
    {
        var latest = Latest;
        var command = _tool == ClientToolNames.CodingCommand;
        var reason = StopReason ?? (command ? CommandStoppedReason : ToolStoppedReason);
        var payload = command
            ? JsonSerializer.SerializeToElement(new
            {
                success = false, cancelled = true, supervisionStopped = true, stoppedByUser = StoppedByUser, processExitVerified = true,
                partialOutput = true, outputComplete = false, exitCode = (int?)null, reason,
                stdout = latest?.Stdout ?? string.Empty, stderr = latest?.Stderr ?? string.Empty,
                truncated = latest?.Truncated ?? false, elapsedMilliseconds = latest?.ElapsedMilliseconds ?? 0,
                processId = latest?.ProcessId, cpuMilliseconds = latest?.CpuMilliseconds,
                workingSetBytes = latest?.WorkingSetBytes, outputCharacters = latest?.OutputCharacters,
            }, JsonOptions)
            : JsonSerializer.SerializeToElement(new
            {
                success = false, cancelled = true, supervisionStopped = true, stoppedByUser = StoppedByUser, tool = _tool,
                // Every executor of these tools ends its process tree or container on cancellation
                // before it propagates; the publication renderer is only killed, not awaited.
                processExitVerified = _tool != ClientToolNames.SciencePublicationBuild,
                partialOutput = latest is not null, outputComplete = false, exitCode = (int?)null, reason,
                stdout = latest?.Stdout ?? string.Empty, stderr = latest?.Stderr ?? string.Empty,
                truncated = latest?.Truncated ?? false, elapsedMilliseconds = _elapsed.ElapsedMilliseconds,
                processId = latest?.ProcessId, cpuMilliseconds = latest?.CpuMilliseconds,
                workingSetBytes = latest?.WorkingSetBytes, outputCharacters = latest?.OutputCharacters,
            }, JsonOptions);
        return new ClientToolResult(_proposalId, "failed", payload, command ? CommandStoppedErrorCode : ToolStoppedErrorCode, reason);
    }

    private async Task RunHeartbeatAsync(CancellationToken lifetime, CancellationToken runCancellation)
    {
        try
        {
            while (!lifetime.IsCancellationRequested && !_stop.IsCancellationRequested)
            {
                var wait = Interlocked.Read(ref _nextUpload) - _elapsed.ElapsedMilliseconds;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(wait, 25, (long)_interval.TotalMilliseconds)), lifetime).ConfigureAwait(false);
                try { await UploadIfDueAsync(runCancellation).ConfigureAwait(false); }
                catch (Exception exception) when (!lifetime.IsCancellationRequested && exception is not OutOfMemoryException)
                {
                    // The heartbeat never fails the tool; the observed process keeps its own lifecycle.
                    _deferred?.Invoke(exception);
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await _heartbeat.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        // An upload that is still in flight owns the gate; it ends after its bounded timeout.
        if (await _uploadGate.WaitAsync(UploadTimeout + TimeSpan.FromSeconds(1)).ConfigureAwait(false)) _uploadGate.Dispose();
        _lifetime.Dispose();
        _stop.Dispose();
    }
}
