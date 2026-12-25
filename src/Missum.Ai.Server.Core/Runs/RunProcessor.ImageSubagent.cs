using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Workers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// image.generate runs as a subagent of the text-to-image model: next to the main agent when a GPU is free for it,
/// otherwise while the main agent waits. The model is loaded with the drawing and gone when it ends.
/// </summary>
public sealed partial class RunProcessor
{
    internal const string ImageToolName = "image.generate";
    internal const string ImageAgentName = "image";
    private static readonly JsonSerializerOptions ImageJson = MissumAiProtocol.CreateJsonOptions();

    internal static bool IsImageAgent(SubagentRunContext relation) => relation.Specialization == ImageAgentName;

    internal async Task<AgentToolExecutionResult> ExecuteImageToolAsync(JsonElement arguments, string runId, string operationId,
        RunRequest request, CancellationToken cancellationToken)
    {
        // A wrong picture is reported at once instead of by an agent that cannot draw it.
        try { arguments = await WithReferencesAsync(arguments, request, cancellationToken).ConfigureAwait(false); }
        catch (ImageRuntimeException exception) { return ImageFailure(exception); }
        // A subagent draws itself; it starts no further agent.
        if (request.Subagent is not null)
            return await DrawImageAsync(arguments, runId, request, operationId, runId, mainWaits: true, cancellationToken).ConfigureAwait(false);
        // Repeated after a restart: an order that has already ended is not planned again.
        if (await _repository.FindSubagentByOperationAsync(operationId, cancellationToken).ConfigureAwait(false) is { } ended
            && IsTerminalSubagentState(ended.State))
            return await ReadSubagentResultAsync(ended.RunId, cancellationToken).ConfigureAwait(false);
        ImagePlan plan;
        try { plan = await _modelRuntime.PlanImageAsync(request.PreferredImageModelId, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is ImageRuntimeException or HttpRequestException)
        {
            return ImageFailure(exception);
        }
        RunSnapshot child;
        RunRequest childRequest;
        await _subagentSpawnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await _repository.FindSubagentByOperationAsync(operationId, cancellationToken).ConfigureAwait(false) is { } previous)
                (child, childRequest) = (previous, await _repository.GetRequestAsync(previous.RunId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Der Bildauftrag fehlt."));
            else
            {
                var (agentId, sessionId) = SubagentSession.Identify(operationId, ImageAgentName);
                childRequest = SubagentSession.CreateRequest(request, arguments.GetRawText(), SubagentAccess.Read, runId, agentId,
                    sessionId, plan.ModelId, operationId);
                childRequest = childRequest with
                {
                    Subagent = childRequest.Subagent! with
                    {
                        Specialization = ImageAgentName,
                        AssignedTask = ImageSettings.DescribeOrder(arguments),
                    },
                };
                child = await _repository.CreateSubagentAsync(childRequest,
                    new AgentRunCheckpoint([], 0, 0, 0, 0, SelectedModelId: plan.ModelId), operationId, cancellationToken).ConfigureAwait(false);
            }
            if (!IsTerminalSubagentState(child.State))
            {
                await EnsureSubagentStartedAsync(child, childRequest, cancellationToken).ConfigureAwait(false);
                _ = StartSubagentRunner(child.RunId, childRequest, joinLine: true);
            }
        }
        finally { _subagentSpawnGate.Release(); }

        if (!IsTerminalSubagentState(child.State))
        {
            if (plan.Mode == SubagentPlacement.Parallel)
                return new(JsonSerializer.SerializeToElement(new
                {
                    status = "started", isRunning = true, runId = child.RunId, agentId = childRequest.Subagent!.AgentId,
                    agent = ImageAgentName, modelId = plan.ModelId, gpuIndex = plan.GpuIndex, mode = plan.Mode,
                    task = childRequest.Subagent.AssignedTask,
                    queuedBehind = _subagents.Ahead(child.RunId) is > 0 and var ahead ? ahead : (int?)null,
                    instruction = "Das Bild entsteht parallel. Arbeite an deiner eigenen Aufgabe weiter und starte dasselbe Bild nicht erneut. "
                        + "Hole das Ergebnis mit subagent.wait ab, sobald du es brauchst.",
                }, ImageJson), []);
            if (!await AwaitSubagentAsync(runId, child.RunId, childRequest, cancellationToken).ConfigureAwait(false))
                return await SubagentStillRunningAsync(child.RunId, childRequest, waitOffered: true, cancellationToken).ConfigureAwait(false);
        }
        return await ReadSubagentResultAsync(child.RunId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The order with the ids of the uploads it really means; unchanged without source pictures.</summary>
    private async Task<JsonElement> WithReferencesAsync(JsonElement arguments, RunRequest request, CancellationToken cancellationToken)
    {
        var uploads = await _toolExecutor.ResolveImageReferencesAsync(arguments, request.UploadIds, cancellationToken).ConfigureAwait(false);
        if (uploads.Count == 0) return arguments;
        var order = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        order[ImageSettings.References] = new JsonArray([.. uploads.Select(static upload => (JsonNode)upload.UploadId)]);
        return JsonSerializer.SerializeToElement(order, ImageJson);
    }

    /// <summary>The whole life of the image child: place it, draw, store the outcome. A stop cancels the token.</summary>
    private async Task DrawSubagentAsync(string childRunId, RunRequest request, CancellationToken cancellationToken)
    {
        var relation = request.Subagent!;
        if (!_subagents.TryStart(childRunId)) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        var arguments = JsonDocument.Parse(request.Messages[^1].Content[0].Text!).RootElement.Clone();
        var operationId = relation.OriginToolStepId!;
        var step = childRunId + ":image";
        await _repository.AppendEventAsync(childRunId, RunEventTypes.ServerToolStarted,
            new { tool = ImageToolName, toolCallId = step, callId = step, arguments }, cancellationToken).ConfigureAwait(false);
        var result = await DrawImageAsync(arguments, childRunId, request, operationId, relation.ParentRunId,
            mainWaits: false, cancellationToken).ConfigureAwait(false);
        await _repository.AppendEventAsync(childRunId, RunEventTypes.ServerToolCompleted, new
        {
            tool = ImageToolName, toolCallId = step, callId = step, success = result.Succeeded,
            errorCode = result.ErrorCode, errorMessage = result.ErrorMessage, result = result.Result,
        }, cancellationToken).ConfigureAwait(false);
        var model = request.PreferredGeneralModelId;
        if (result.Succeeded)
        {
            await _repository.AppendEventAsync(childRunId, RunEventTypes.RunCompleted,
                new RunCompletedEvent(null, model, 0, 0, result.Artifacts.Select(static item => item.ArtifactId).ToArray()),
                cancellationToken).ConfigureAwait(false);
            await _repository.UpdateStateAsync(childRunId, RunState.Completed, model, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }
        await _repository.AppendEventAsync(childRunId, RunEventTypes.RunFailed,
            new RunFailedEvent(result.ErrorCode!, result.ErrorMessage!, true), cancellationToken).ConfigureAwait(false);
        await _repository.UpdateStateAsync(childRunId, RunState.Failed, model, errorCode: result.ErrorCode,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Draws one order. The images belong to <paramref name="targetRunId"/> (the run whose chat shows them) under the
    /// step <paramref name="operationId"/>. With <paramref name="mainWaits"/> false the runner is an image subagent;
    /// otherwise the caller itself draws and stands still meanwhile: a direct "Bild erstellen" order or a subagent.
    /// </summary>
    private async Task<AgentToolExecutionResult> DrawImageAsync(JsonElement arguments, string runId, RunRequest request,
        string operationId, string targetRunId, bool mainWaits, CancellationToken cancellationToken)
    {
        GpuLeaseScheduler.GpuLease? lease = null;
        // An image subagent leaves the line when its run ends; a subagent on the copy already stands in it.
        var leaveLine = mainWaits && _subagents.Ahead(runId) is null;
        try
        {
            var references = new List<(byte[] Data, int Width, int Height)>();
            foreach (var upload in await _toolExecutor.ResolveImageReferencesAsync(arguments, request.UploadIds, cancellationToken).ConfigureAwait(false))
                references.Add(await _toolExecutor.ReadReferencePictureAsync(upload, runId, cancellationToken).ConfigureAwait(false));
            // One after the other: every drawing waits until it is first in the line of the subagents.
            await WaitForImageTurnAsync(runId, targetRunId, operationId, cancellationToken).ConfigureAwait(false);
            var plan = await _modelRuntime.PlanImageAsync(request.PreferredImageModelId, cancellationToken).ConfigureAwait(false);
            var parallel = plan.Mode == SubagentPlacement.Parallel;
            if (!mainWaits)
            {
                if (!parallel)
                {
                    // Nothing is held while waiting for the main agent; afterwards the child lines up again.
                    _subagents.Leave(runId);
                    await ReportImageAsync(runId, targetRunId, operationId, "wartet, bis der Hauptagent wartet").ConfigureAwait(false);
                    await _subagents.WaitUntilAwaitedAsync(runId, cancellationToken).ConfigureAwait(false);
                    await WaitForImageTurnAsync(runId, targetRunId, operationId, cancellationToken).ConfigureAwait(false);
                    plan = await _modelRuntime.PlanImageAsync(request.PreferredImageModelId, cancellationToken).ConfigureAwait(false);
                    parallel = plan.Mode == SubagentPlacement.Parallel;
                }
                var relation = request.Subagent! with
                {
                    GpuIndex = plan.GpuIndex,
                    Placement = parallel ? SubagentPlacement.Parallel : SubagentPlacement.Sequential,
                };
                var snapshot = await _repository.GetAsync(runId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Der Bildauftrag fehlt.");
                await _repository.SaveSubagentPlacementAsync(runId, relation, SubagentLifecycle(snapshot, request with { Subagent = relation }),
                    cancellationToken).ConfigureAwait(false);
            }
            if (!parallel)
            {
                // The main agent waits: no model turn runs while the image model takes the memory.
                lease = await _scheduler.AcquireAsync("image-generation", runId, GpuLeaseMode.Exclusive, cancellationToken).ConfigureAwait(false);
                // Turns that ran while this waited can have loaded or unloaded a model.
                plan = await _modelRuntime.PlanImageAsync(request.PreferredImageModelId, cancellationToken).ConfigureAwait(false);
            }
            if (plan.NeedsUnload || plan.ReleaseCopy is not null)
            {
                if (plan.NeedsUnload)
                {
                    await FlushRunSessionCacheAsync(targetRunId).ConfigureAwait(false);
                    await ReportImageAsync(runId, targetRunId, operationId, "Sprachmodell wird für das Bildmodell entladen").ConfigureAwait(false);
                    await _modelRuntime.UnloadAllModelsAsync(cancellationToken).ConfigureAwait(false);
                }
                // The idle copy of the main model gives GPU 1 to the image and saves its session; the main model stays.
                else await _modelRuntime.ReleaseSubagentModelAsync(plan.ReleaseCopy!, cancellationToken: cancellationToken).ConfigureAwait(false);
                // A subagent that draws itself has lost its own instance and is placed again before its next turn.
                _subagents.Unplace(runId);
                plan = await _modelRuntime.PlanImageAsync(request.PreferredImageModelId, cancellationToken).ConfigureAwait(false);
            }

            var settings = ImageSettings.FromArguments(arguments);
            var (width, height) = ImageSettings.GenerationSizeOf(arguments,
                references.Count > 0 ? (references[0].Width, references[0].Height) : null);
            var count = arguments.TryGetProperty("count", out var countValue) && countValue.TryGetInt32(out var number) ? number : 1;
            int? seed = arguments.TryGetProperty("seed", out var seedValue) && seedValue.TryGetInt32(out var fixedSeed) ? fixedSeed : null;
            await ReportImageAsync(runId, targetRunId, operationId, ImageDrawingProgress.Loading.Describe()).ConfigureAwait(false);
            string? shown = null;
            var images = await _modelRuntime.GenerateImagesAsync(plan, arguments.GetProperty("prompt").GetString()!, width, height,
                seed, count, async (phase, image, total, step, steps) =>
                {
                    var detail = new ImageDrawingProgress(phase, image, total, step, steps).Describe();
                    if (detail == shown) return;
                    await ReportImageAsync(runId, targetRunId, operationId, shown = detail).ConfigureAwait(false);
                }, references.Select(static picture => picture.Data).ToArray(), cancellationToken).ConfigureAwait(false);

            var artifacts = new List<ArtifactDescriptor>(images.Count);
            foreach (var image in images)
            {
                var metadata = new Dictionary<string, string>(settings.IsEmpty ? [] : settings.Metadata(), StringComparer.Ordinal)
                {
                    ["model"] = plan.DisplayName,
                    ["seed"] = image.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
                artifacts.Add(await _toolExecutor.ImportGeneratedImageAsync(image.Data, $"image-{image.Seed}.png", metadata,
                    CancellationToken.None).ConfigureAwait(false));
            }
            var saved = settings.SavedSize(width, height);
            var result = new AgentToolExecutionResult(JsonSerializer.SerializeToElement(new
            {
                success = true,
                provider = "stable-diffusion.cpp",
                model = plan.DisplayName,
                size = new { width = saved.Width, height = saved.Height },
                settings = settings.IsEmpty ? null : settings.Describe(),
                note = settings.NeedsPostProcessing
                    ? "Missum wendet " + settings.Describe() + " beim Speichern an; die gespeicherte Datei hat diese Einstellungen."
                    : null,
                artifacts,
            }, ImageJson), artifacts);
            // Generated images belong to the open project: a fixed, readable path in assets/images/.
            if (!string.IsNullOrWhiteSpace(request.CodingOptions?.WorkspacePath ?? request.WorkspacePath))
                result = ProjectImageFiles.Assign(result, arguments, DateTimeOffset.UtcNow);
            if (request.Subagent is null || targetRunId == runId) return result;
            foreach (var artifact in result.Artifacts)
                await _repository.AppendEventAsync(targetRunId, RunEventTypes.ArtifactCreated,
                    artifact with { StepId = operationId }, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return ImageFailure(exception);
        }
        finally
        {
            if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
            if (leaveLine) _subagents.Leave(runId);
        }
    }

    private async Task WaitForImageTurnAsync(string runId, string targetRunId, string operationId, CancellationToken cancellationToken)
    {
        if (_subagents.Enter(runId) > 0)
            await ReportImageAsync(runId, targetRunId, operationId, "wartet in der Warteschlange der Subagenten").ConfigureAwait(false);
        await _subagents.WaitForSlotAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Shows how far the image is, in the subagent's view and on the step of the main run.</summary>
    private async Task ReportImageAsync(string runId, string targetRunId, string operationId, string detail)
    {
        try
        {
            await _repository.TryAppendProgressEventAsync(targetRunId, RunEventTypes.ServerToolProgress,
                new ServerToolProgressEvent(ImageToolName, operationId, detail)).ConfigureAwait(false);
            if (runId != targetRunId)
                await _repository.TryAppendProgressEventAsync(runId, RunEventTypes.ServerToolProgress,
                    new ServerToolProgressEvent(ImageToolName, runId + ":image", detail)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
        {
            // Progress is only shown; the drawing never depends on it.
        }
    }

    private static AgentToolExecutionResult ImageFailure(Exception exception)
    {
        var code = (exception as ImageRuntimeException)?.Code ?? "image.generation_failed";
        var message = code switch
        {
            "image.model_missing" => "Es ist kein Bildmodell installiert. Lade im Modell Hub ein Text-to-Image-Modell.",
            "image.model_incomplete" => "Dem Bildmodell fehlen Dateien: " + exception.Message[(code.Length + 1)..].Trim()
                + " Lade sie im Modell Hub nach.",
            "image.runtime_missing" => "Die Bildlaufzeit stable-diffusion.cpp ließ sich nicht installieren: "
                + exception.Message[(code.Length + 1)..].Trim(),
            "image.reference_missing" => "Das Vorlagenbild ist nicht verfügbar: " + exception.Message[(code.Length + 1)..].Trim()
                + ". Nimm die uploadId aus der Zeile vor dem Bild im Gespräch, oder lade ein Projektbild mit image.input und nimm dessen uploadId.",
            "image.references_unsupported" => "Das ausgewählte Bildmodell kann vorhandene Bilder nicht verändern.",
            "image.timeout" => "Das Bild war nach 60 Minuten nicht fertig und wurde beendet. Wähle eine kleinere Auflösung.",
            _ => "Das Bild konnte nicht erzeugt werden: " + exception.Message,
        };
        return new(JsonSerializer.SerializeToElement(new { success = false, errorCode = code, message }, ImageJson),
            [], Succeeded: false, ErrorCode: code, ErrorMessage: message);
    }

    /// <summary>The receipt of an ended image child: its stored tool result.</summary>
    private async Task<AgentToolExecutionResult> ReadImageAgentResultAsync(RunSnapshot child, SubagentRunContext relation,
        CancellationToken cancellationToken)
    {
        var events = await _repository.GetEventsAfterAsync(child.RunId, 0, cancellationToken).ConfigureAwait(false);
        JsonElement? image = events.LastOrDefault(static item => item.Type == RunEventTypes.ServerToolCompleted) is { } completed
            && completed.Data.TryGetProperty("result", out var stored) ? stored : null;
        var succeeded = child.State == RunState.Completed;
        return new(JsonSerializer.SerializeToElement(new
        {
            status = succeeded ? "completed" : "failed", isRunning = false, runId = child.RunId, agentId = relation.AgentId,
            agent = ImageAgentName, task = relation.AssignedTask, mode = SubagentMode(relation),
            result = succeeded ? "Das Bild ist fertig." : "Das Bild wurde nicht erzeugt.",
            image, errorCode = child.ErrorCode, state = child.State.ToString().ToLowerInvariant(),
            instruction = succeeded ? "Binde das Bild jetzt ein; Pfad und Größe stehen unter image."
                : child.ErrorCode == SubagentStoppedByUserCode ? SubagentStoppedByUserInstruction
                : "Das Bild fehlt. Nenne dem Nutzer den Grund aus image.message.",
        }, ImageJson), [], Succeeded: succeeded, ErrorCode: succeeded ? null : child.ErrorCode ?? "image.generation_failed");
    }
}
