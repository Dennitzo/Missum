using System.Collections.Concurrent;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runtime;
using Missum.Ai.Server.Core.Workers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>One image job of an active run, oldest first; it stays open until its result is stored.</summary>
internal sealed record ImageJob(string RunId, string ProcessId, JsonElement Arguments, DateTimeOffset CreatedAt,
    long Revision, bool StopRequested, string? StopReason);

/// <summary>
/// Draws the images agents order with image.generate. A job is a background process of its run like a long command
/// (same status, stop, wait and delivery), only that the gateway itself runs it instead of the client. The images
/// are drawn on the processor, one after another, and never hold up a model. The jobs live in the database: after a
/// restart of the gateway an interrupted image is drawn from the beginning.
/// </summary>
public sealed class ImageJobService(
    RunRepository repository,
    RunWorkChannel queue,
    AgentToolExecutor executor,
    ServerRuntimeState runtime) : BackgroundService
{
    internal const string ToolName = "image.generate";
    internal const string StoppedErrorCode = "image.stopped";
    internal const string FailedErrorCode = "image.generation_failed";
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = MissumAiProtocol.CreateJsonOptions();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly ConcurrentDictionary<string, string> _reported = new(StringComparer.Ordinal);

    /// <summary>How often stop requests, ended runs and new orders are looked at while an image is drawn.</summary>
    internal TimeSpan WatchInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>A new job was stored; without it the idle service would only look every few seconds.</summary>
    internal void Signal()
    {
        try { _signal.Release(); }
        catch (SemaphoreFullException) { /* A look at the jobs is already due. */ }
    }

    public override void Dispose()
    {
        _signal.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try { worked = await RunNextAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                runtime.WriteLog("Error", "image.job.failed", "Ein Bildauftrag konnte nicht bearbeitet werden: " + exception.Message);
            }
            if (!worked) await _signal.WaitAsync(IdleInterval, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Draws the oldest open job to its end. False when there is none.</summary>
    internal async Task<bool> RunNextAsync(CancellationToken stoppingToken)
    {
        if (await repository.GetOpenImageJobsAsync(stoppingToken).ConfigureAwait(false) is not [var job, ..])
        {
            _reported.Clear();
            return false;
        }
        if (job.StopRequested)
        {
            await FinishAsync(job, Stopped(job.StopReason, []), stoppingToken).ConfigureAwait(false);
            return true;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var stopReason = (string?)null;
        var runEnded = false;
        var drawing = executor.DrawImagesAsync(job.Arguments, job.RunId, progress => ReportAsync(job, progress.Describe()), stop.Token);
        while (!drawing.IsCompleted)
        {
            await Task.WhenAny(drawing, Task.Delay(WatchInterval, stoppingToken)).ConfigureAwait(false);
            if (drawing.IsCompleted || stop.IsCancellationRequested) break;
            try
            {
                var open = await repository.GetOpenImageJobsAsync(stoppingToken).ConfigureAwait(false);
                var current = open.FirstOrDefault(item => item.ProcessId == job.ProcessId);
                runEnded = current is null;
                stopReason = current?.StopReason;
                if (current is null or { StopRequested: true }) await stop.CancelAsync().ConfigureAwait(false);
                foreach (var waiting in open.Where(item => item.ProcessId != job.ProcessId))
                    if (waiting.StopRequested) await FinishAsync(waiting, Stopped(waiting.StopReason, []), stoppingToken).ConfigureAwait(false);
                    else await ReportAsync(waiting, ImageDrawingProgress.WaitingForImage.Describe()).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SqliteException or InvalidOperationException)
            {
                // A busy database only delays the next look; the drawing itself goes on.
                runtime.WriteLog("Warning", "image.job.watch_failed", $"Bildauftrag {job.ProcessId}: {exception.Message}");
            }
        }
        AgentToolExecutionResult result;
        try
        {
            var (drawn, stopped) = await drawing.ConfigureAwait(false);
            result = stopped ? Stopped(stopReason, drawn.Artifacts, drawn) : drawn;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !stoppingToken.IsCancellationRequested)
        {
            result = Failed(exception);
        }
        // Shutdown: the job stays open and is drawn again after the restart.
        stoppingToken.ThrowIfCancellationRequested();
        if (!runEnded) await FinishAsync(job, result, stoppingToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Shows the image, closes its step and hands the result to the run like any finished background process.</summary>
    private async Task FinishAsync(ImageJob job, AgentToolExecutionResult result, CancellationToken cancellationToken)
    {
        _ = _reported.TryRemove(job.ProcessId, out _);
        if (await repository.IsTerminalStateAsync(job.RunId, cancellationToken).ConfigureAwait(false)) return;
        // Generated images belong to the open project: a fixed, readable path in assets/images/. Runs of
        // the other modes with a project carry it as WorkspacePath instead of coding options.
        var request = await repository.GetRequestAsync(job.RunId, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(request?.CodingOptions?.WorkspacePath ?? request?.WorkspacePath))
            result = ProjectImageFiles.Assign(result, job.Arguments, DateTimeOffset.UtcNow);
        foreach (var artifact in result.Artifacts)
            await repository.AppendEventAsync(job.RunId, RunEventTypes.ArtifactCreated,
                artifact with { StepId = job.ProcessId }, cancellationToken).ConfigureAwait(false);
        await repository.AppendEventAsync(job.RunId, RunEventTypes.ServerToolCompleted, new
        {
            tool = ToolName, toolCallId = job.ProcessId, callId = job.ProcessId, success = result.Succeeded,
            errorCode = result.ErrorCode, errorMessage = result.ErrorMessage, result = result.Result,
        }, cancellationToken).ConfigureAwait(false);
        await repository.SaveClientToolResultAsync(job.RunId, new(job.ProcessId, result.Succeeded ? "completed" : "failed",
            result.Result, result.ErrorCode, result.ErrorMessage), cancellationToken).ConfigureAwait(false);
        if (await repository.TryQueueClientToolContinuationAsync(job.RunId, job.ProcessId, cancellationToken).ConfigureAwait(false))
            await queue.EnqueueAsync(job.RunId, cancellationToken).ConfigureAwait(false);
        runtime.WriteLog(result.Succeeded ? "Information" : "Warning", result.ErrorCode ?? "image.job.completed",
            $"Run {job.RunId}: Bildauftrag {job.ProcessId} ist beendet.");
    }

    /// <summary>Stores a new state for process.status and shows it in Missum; an unchanged one is not written again.</summary>
    private async Task ReportAsync(ImageJob job, string detail)
    {
        if (_reported.TryGetValue(job.ProcessId, out var previous) && previous == detail) return;
        _reported[job.ProcessId] = detail;
        try
        {
            var revision = (await repository.GetClientToolProgressAsync(job.RunId, job.ProcessId).ConfigureAwait(false))?.Revision ?? 0;
            var elapsed = (long)Math.Max(0, (DateTimeOffset.UtcNow - job.CreatedAt).TotalMilliseconds);
            await repository.SaveClientToolProgressAsync(job.RunId, new(job.ProcessId, revision + 1, elapsed, detail, "", false)).ConfigureAwait(false);
            await repository.TryAppendProgressEventAsync(job.RunId, RunEventTypes.ServerToolProgress,
                new ServerToolProgressEvent(ToolName, job.ProcessId, detail)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or InvalidOperationException or ArgumentException)
        {
            // Progress is only shown; the drawing never depends on it (for example when the run just ended).
        }
    }

    private static AgentToolExecutionResult Stopped(string? reason, IReadOnlyList<ArtifactDescriptor> finished,
        AgentToolExecutionResult? drawn = null)
    {
        var message = "Das Bild wurde gestoppt. " + (string.IsNullOrWhiteSpace(reason) ? "" : "Grund: " + reason);
        if (finished.Count == 0 || drawn is null) return Failure(StoppedErrorCode, message.Trim(), stopped: true);
        var output = System.Text.Json.Nodes.JsonNode.Parse(drawn.Result.GetRawText())!.AsObject();
        output["stopped"] = true;
        output["stopNote"] = $"{message.Trim()} {finished.Count} fertige(s) Bild(er) der Reihe bleiben erhalten.";
        return drawn with { Result = JsonSerializer.SerializeToElement(output, JsonOptions) };
    }

    private static AgentToolExecutionResult Failed(Exception exception)
    {
        var code = (exception as WorkerRequestException)?.ErrorCode ?? FailedErrorCode;
        return Failure(code, code switch
        {
            "image.timeout" => "Das Bild war nach 30 Minuten nicht fertig und wurde beendet. Wähle eine kleinere Auflösung.",
            "image.model_missing" => "Das Bildmodell ist nicht installiert.",
            _ => "Das Bild konnte nicht erzeugt werden: " + exception.Message,
        }, stopped: false);
    }

    private static AgentToolExecutionResult Failure(string code, string message, bool stopped) =>
        new(JsonSerializer.SerializeToElement(new { success = false, errorCode = code, message, stopped = stopped ? true : (bool?)null }, JsonOptions),
            [], Succeeded: false, ErrorCode: code, ErrorMessage: message);
}
