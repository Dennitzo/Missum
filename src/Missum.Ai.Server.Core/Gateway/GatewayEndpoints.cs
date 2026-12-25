using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Audio;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Research;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Runtime;
using Missum.Ai.Server.Core.Status;
using Missum.Ai.Server.Core.Storage;
using Missum.Ai.Server.Core.Workers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Gateway;

internal static partial class GatewayEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = MissumAiProtocol.CreateJsonOptions();
    private static readonly Action<ILogger, string, Exception?> SteeringCommandStopWarning =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(4701, "SteeringCommandStop"),
            "The accepted steering input could not request the command stop immediately for run {RunId}.");

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/health/live", WriteLiveHealthAsync);
        endpoints.MapGet("/v1/health/ready", WriteReadyHealthAsync);
        endpoints.MapGet("/v1/capabilities", WriteCapabilitiesAsync);
        endpoints.MapGet("/v1/models/status", WriteModelStatusAsync);
        endpoints.MapGet("/v1/models/coding", WriteCodingModelStatusAsync);
        endpoints.MapPost("/v1/models/prepare", PrepareModelAsync);
        endpoints.MapPost("/v1/models/placement", WriteModelPlacementAsync);
        endpoints.MapPost("/v1/sessions/context/compact", CompactSessionContextAsync);
        endpoints.MapGet("/v1/gpu/status", WriteGpuStatusAsync);
        endpoints.MapGet("/v1/services/status", WriteServiceStatusAsync);
        endpoints.MapPost("/v1/context/embeddings", CreateEmbeddingsAsync);
        endpoints.MapPost("/v1/context/embeddings/release", ReleaseEmbeddingsAsync);

        endpoints.MapPost("/v1/runs", CreateRunAsync);
        endpoints.MapPost("/v1/runs/cancel-by-key", CancelRunByKeyAsync);
        endpoints.MapGet("/v1/runs/activity", GetRunActivityAsync);
        endpoints.MapGet("/v1/runs/{runId}", GetRunAsync);
        endpoints.MapGet("/v1/runs/{runId}/events", StreamRunEventsAsync);
        endpoints.MapPost("/v1/runs/{runId}/client-tool-results", SubmitClientToolResultAsync);
        endpoints.MapPost("/v1/runs/{runId}/computer-observations/{proposalId}", StoreComputerObservationAsync);
        endpoints.MapPost("/v1/runs/{runId}/client-tool-progress", SubmitClientToolProgressAsync);
        endpoints.MapPost("/v1/runs/{runId}/cancel", CancelRunAsync);
        endpoints.MapPost("/v1/processes/{processId}/stop", StopProcessAsync);
        endpoints.MapPost("/v1/runs/{runId}/steer", SteerRunAsync);
        endpoints.MapPost("/v1/runs/{runId}/pause", PauseRunAsync);
        endpoints.MapPost("/v1/runs/{runId}/resume", ResumeRunAsync);
        endpoints.MapPost("/v1/runs/{runId}/selection", SelectRunModelAsync);

        endpoints.MapPost("/v1/uploads", CreateUploadAsync);
        endpoints.MapGet("/v1/uploads/{uploadId}", GetUploadAsync);
        endpoints.MapPost("/v1/uploads/{uploadId}/original-artifact", ExportOriginalUploadAsync);
        endpoints.MapPut("/v1/uploads/{uploadId}/chunks/{index:int}", PutUploadChunkAsync);
        endpoints.MapPost("/v1/uploads/{uploadId}/complete", CompleteUploadAsync);
        endpoints.MapDelete("/v1/uploads/{uploadId}", DeleteUploadAsync);
        endpoints.MapGet("/v1/artifacts/{artifactId}", GetArtifactAsync);

        endpoints.MapPost("/v1/research/web", SearchWebAsync);
        endpoints.MapPost("/v1/research/fetch", FetchWebAsync);

        endpoints.MapPost("/v1/audio/transcriptions", TranscribeAudioAsync);
        endpoints.MapPost("/v1/audio/speech", SynthesizeSpeechAsync);
        endpoints.MapPost("/v1/audio/speech/sessions", CreateSpeechSessionAsync);
        endpoints.MapPost("/v1/audio/speech/sessions/{sessionId}/paragraphs", SynthesizeSpeechParagraphAsync);
        endpoints.MapPost("/v1/audio/speech/sessions/{sessionId}/end", EndSpeechSessionAsync);
        endpoints.MapPost("/v1/audio/speech/sessions/{sessionId}/cancel", CancelSpeechSessionAsync);
        endpoints.MapPost("/v1/audio/utterance-intent", ClassifyUtteranceIntentAsync);
        endpoints.MapPost("/v1/computer/route", ClassifyComputerRouteAsync);
        endpoints.MapPost("/v1/audio/live-captions/sessions", CreateLiveCaptionSessionAsync);
        endpoints.MapGet("/v1/audio/live-captions/sessions/{sessionId}", GetLiveCaptionSessionAsync);
        endpoints.MapPost("/v1/audio/live-captions/sessions/{sessionId}/heartbeat", KeepLiveCaptionSessionAliveAsync);
        endpoints.MapPut("/v1/audio/live-captions/sessions/{sessionId}/chunks/{sequence:long}", PutLiveCaptionChunkAsync);
        endpoints.MapPost("/v1/audio/live-captions/sessions/{sessionId}/stop", StopLiveCaptionSessionAsync);
        endpoints.MapPost("/v1/images/generations", GenerateImageAsync);
        endpoints.MapPost("/v1/media/analyze", AnalyzeMediaAsync);
    }

    private static Task WriteLiveHealthAsync(HttpContext context) =>
        WriteJsonAsync(context, ServerRuntimeState.CreateLiveSnapshot());

    private static async Task ClassifyComputerRouteAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<ComputerRoutingRequest>(context).ConfigureAwait(false);
        var service = context.RequestServices.GetRequiredService<ComputerRoutingService>();
        await WriteJsonAsync(context, await service.ClassifyAsync(request, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task WriteReadyHealthAsync(HttpContext context)
    {
        var readiness = context.RequestServices.GetRequiredService<ReadinessService>();
        var result = await readiness.GetSnapshotAsync(context.RequestAborted).ConfigureAwait(false);
        if (string.Equals(result.Status, "notReady", StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }

        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static async Task WriteCapabilitiesAsync(HttpContext context)
    {
        var capabilities = context.RequestServices.GetRequiredService<CapabilityService>();
        await WriteJsonAsync(
            context,
            await capabilities.GetSnapshotAsync(context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task WriteModelStatusAsync(HttpContext context)
    {
        var runtime = context.RequestServices.GetRequiredService<ModelRuntimeClient>();
        await WriteJsonAsync(context, await runtime.GetStatusAsync(context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task WriteCodingModelStatusAsync(HttpContext context)
    {
        var runtime = context.RequestServices.GetRequiredService<ModelRuntimeClient>();
        await WriteJsonAsync(context, await runtime.GetCodingModelsAsync(context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    // Read-only pre-check: projects the placement without loading or unloading any model.
    private static async Task WriteModelPlacementAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<ModelPreparationRequest>(context).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.ModelId) || request.ModelId.Length > 512
            || request.ContextLength < 0 || request.ContextLength is > 0 and < 2048)
            throw new ArgumentException("Ein installiertes Modell und ein gültiges Kontextlimit sind erforderlich.");
        var runtime = context.RequestServices.GetRequiredService<ModelRuntimeClient>();
        await WriteJsonAsync(context, await runtime.GetPlacementPlanAsync(request.ModelId, request.ContextLength,
            context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task WriteGpuStatusAsync(HttpContext context)
    {
        var gpu = context.RequestServices.GetRequiredService<GpuStatusService>();
        await WriteJsonAsync(context, await gpu.GetStatusAsync(context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task PrepareModelAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<ModelPreparationRequest>(context).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.ModelId) || request.ModelId.Length > 512
            || request.ContextLength < 0 || request.ContextLength is > 0 and < 2048)
            throw new ArgumentException("Ein installiertes Modell und ein gültiges Kontextlimit sind erforderlich.");
        var scheduler = context.RequestServices.GetRequiredService<GpuLeaseScheduler>();
        // Use the ordinary exclusive allocation lane: preparation must not evict
        // a model that is currently serving another client or a subagent.
        await using var lease = await scheduler.AcquireAsync("llm-prepare", null, context.RequestAborted).ConfigureAwait(false);
        var workers = context.RequestServices.GetRequiredService<WorkerOrchestrator>();
        var prepared = await workers.PrepareLmModelWithStatusAsync(request.ModelId, request.ContextLength,
            null, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, new ModelPreparationResponse(prepared.InstanceId, prepared.ContextLength,
            prepared.WasAlreadyLoaded)).ConfigureAwait(false);
    }

    private static async Task WriteServiceStatusAsync(HttpContext context)
    {
        var probes = context.RequestServices.GetRequiredService<ServiceProbeService>();
        await WriteJsonAsync(context, await probes.GetStatusesAsync(context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task CompactSessionContextAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<SessionContextCompactionRequest>(context).ConfigureAwait(false);
        var processor = context.RequestServices.GetRequiredService<RunProcessor>();
        await WriteJsonAsync(context, await processor.CompactSessionContextAsync(request, context.RequestAborted)
            .ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task CreateEmbeddingsAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<EmbeddingBatchRequest>(context).ConfigureAwait(false);
        if (request.Inputs is null || request.Inputs.Count is < 1 or > 64)
        {
            throw new ArgumentException("Embedding batches require between 1 and 64 inputs.");
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long totalCharacters = 0;
        foreach (var input in request.Inputs)
        {
            if (input is null
                || string.IsNullOrWhiteSpace(input.Id)
                || input.Id.Length > 128
                || !ids.Add(input.Id)
                || string.IsNullOrWhiteSpace(input.Text)
                || input.Text.Length > 32_768)
            {
                throw new ArgumentException("Embedding inputs require unique bounded IDs and text up to 32768 characters.");
            }
            totalCharacters += input.Text.Length;
        }
        if (totalCharacters > 512_000)
        {
            throw new ArgumentException("The embedding batch exceeds 512000 characters.");
        }

        var executor = context.RequestServices.GetRequiredService<AgentToolExecutor>();
        var result = await executor.CreateEmbeddingBatchAsync(
            request,
            $"embedding-{Guid.NewGuid():N}",
            context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static async Task ReleaseEmbeddingsAsync(HttpContext context)
    {
        await AgentToolExecutor.ReleaseEmbeddingModelAsync(context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task CreateRunAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<RunRequest>(context).ConfigureAwait(false);
        RunRequestValidator.Validate(request);
        var idempotencyKey = context.Request.Headers[MissumAiHeaders.IdempotencyKey].FirstOrDefault();
        if (idempotencyKey?.Length > 128)
        {
            throw new ArgumentException("Idempotency-Key may contain at most 128 characters.");
        }

        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var queue = context.RequestServices.GetRequiredService<RunWorkChannel>();
        var (snapshot, created) = await repository.CreateAsync(request, idempotencyKey, context.RequestAborted).ConfigureAwait(false);
        if (created && snapshot.State == RunState.Queued)
        {
            await queue.EnqueueAsync(snapshot.RunId, context.RequestAborted).ConfigureAwait(false);
        }

        context.Response.StatusCode = created ? StatusCodes.Status202Accepted : StatusCodes.Status200OK;
        await WriteJsonAsync(
            context,
            new RunAccepted(
                snapshot.RunId,
                snapshot.State,
                snapshot.CreatedAt,
                $"/v1/runs/{Uri.EscapeDataString(snapshot.RunId)}/events")).ConfigureAwait(false);
    }

    private static async Task GetRunActivityAsync(HttpContext context)
    {
        var except = context.Request.Query["except"].ToString();
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var active = await repository.ListActiveRunsAsync(string.IsNullOrWhiteSpace(except) ? null : except,
            context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, new
        {
            protocolVersion = MissumAiProtocol.Version,
            activeRuns = active.Select(static run => new { runId = run.RunId, state = run.State, mode = run.Mode }).ToArray(),
        }).ConfigureAwait(false);
    }

    private static async Task GetRunAsync(HttpContext context)
    {
        var runId = GetRouteString(context, "runId");
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var snapshot = await repository.GetAsync(runId, context.RequestAborted).ConfigureAwait(false);
        if (snapshot is null)
        {
            throw new KeyNotFoundException("Run not found.");
        }

        await WriteJsonAsync(context, snapshot).ConfigureAwait(false);
    }

    private static async Task StreamRunEventsAsync(HttpContext context)
    {
        var runId = GetRouteString(context, "runId");
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var snapshot = await repository.GetAsync(runId, context.RequestAborted).ConfigureAwait(false);
        if (snapshot is null)
        {
            throw new KeyNotFoundException("Run not found.");
        }

        var cursor = ParseLastEventId(context);
        var notifier = context.RequestServices.GetRequiredService<RunEventNotifier>();
        using var subscription = notifier.Subscribe(runId);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers.Append("X-Accel-Buffering", "no");

        while (!context.RequestAborted.IsCancellationRequested)
        {
            // Reconnects may replay several days of durable events. Read one bounded
            // page at a time and drain it before waiting for another notification.
            var events = await repository.GetEventsPageAfterAsync(runId, cursor, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            foreach (var runEvent in events)
            {
                cursor = runEvent.Id;
                var json = JsonSerializer.Serialize(runEvent, JsonOptions);
                await context.Response.WriteAsync($"id: {runEvent.Id.ToString(CultureInfo.InvariantCulture)}\n", context.RequestAborted).ConfigureAwait(false);
                await context.Response.WriteAsync($"event: {runEvent.Type}\n", context.RequestAborted).ConfigureAwait(false);
                await context.Response.WriteAsync($"data: {json}\n\n", context.RequestAborted).ConfigureAwait(false);
            }

            if (events.Count > 0)
            {
                await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                continue;
            }

            snapshot = await repository.GetAsync(runId, context.RequestAborted).ConfigureAwait(false);
            if (snapshot is null || IsTerminal(snapshot.State))
            {
                var trailing = await repository.GetEventsPageAfterAsync(runId, cursor, cancellationToken: context.RequestAborted).ConfigureAwait(false);
                if (trailing.Count == 0)
                {
                    break;
                }

                continue;
            }

            using var heartbeat = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted,
                heartbeat.Token);
            try
            {
                _ = await subscription.Reader.ReadAsync(waitCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (heartbeat.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
            {
                await context.Response.WriteAsync(": keep-alive\n\n", context.RequestAborted).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            }
        }
    }

    private static async Task SubmitClientToolProgressAsync(HttpContext context)
    {
        var runId = GetRouteString(context, "runId");
        var progress = await ReadJsonAsync<ClientToolProgress>(context).ConfigureAwait(false);
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var response = await repository.SaveClientToolProgressAsync(runId, progress, context.RequestAborted).ConfigureAwait(false);
        if (await repository.TryQueueClientToolProgressAsync(runId, progress.ProposalId, context.RequestAborted).ConfigureAwait(false))
            await context.RequestServices.GetRequiredService<RunWorkChannel>().EnqueueAsync(runId, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, response).ConfigureAwait(false);
    }

    private static async Task SubmitClientToolResultAsync(HttpContext context)
    {
        var runId = GetRouteString(context, "runId");
        var result = await ReadClientToolResultAsync(context, runId).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result.ProposalId))
        {
            throw new ArgumentException("proposalId is required.");
        }
        if (result.Status is not ("completed" or "rejected" or "failed"))
        {
            throw new ArgumentException("Client tool result status must be completed, rejected, or failed.");
        }

        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        if (await repository.GetAsync(runId, context.RequestAborted).ConfigureAwait(false) is null)
        {
            throw new KeyNotFoundException("Run not found.");
        }

        try
        {
            _ = await repository.SaveClientToolResultAsync(runId, result, context.RequestAborted).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The step was still at work when its run was cancelled (a stopped subagent): nobody waits for the result
            // any more, and the client must not take it for a failure of the run it goes on with.
            if (await repository.GetAsync(runId, context.RequestAborted).ConfigureAwait(false) is not { State: RunState.Cancelled }) throw;
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        // The proposal event can reach a fast local client before RunProcessor has finished
        // switching Running -> WaitingForClient. Queueing is therefore based atomically on the
        // persisted checkpoint and result, rather than on a racy state snapshot. Re-submitting an
        // idempotent result also repairs a continuation that was missed by an older gateway build.
        if (await repository.TryQueueClientToolContinuationAsync(
                runId,
                result.ProposalId,
                context.RequestAborted).ConfigureAwait(false))
        {
            var queue = context.RequestServices.GetRequiredService<RunWorkChannel>();
            await queue.EnqueueAsync(runId, context.RequestAborted).ConfigureAwait(false);
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task SteerRunAsync(HttpContext context)
    {
        var runId = GetRouteString(context, "runId");
        var input = await ReadJsonAsync<RunSteeringRequest>(context).ConfigureAwait(false);
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var accepted = await repository.AcceptSteeringAsync(runId, input, context.RequestAborted).ConfigureAwait(false);
        if (accepted.State == "accepted")
        {
            try
            {
                _ = await repository.RequestPendingCommandStopForSteeringAsync(runId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Acceptance is already durable. A following command heartbeat
                // applies the same stop request, so never turn a successful user
                // steering input into an HTTP failure here.
                SteeringCommandStopWarning(
                    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RunSteering"), runId, error);
            }
        }
        // Acceptance is durable even if the HTTP caller disconnects after commit.
        // Active model calls observe it; suspended workers resume at their tool boundary.
        await context.RequestServices.GetRequiredService<RunWorkChannel>().EnqueueAsync(runId, CancellationToken.None).ConfigureAwait(false);
        context.Response.StatusCode = accepted.Duplicate ? StatusCodes.Status200OK : StatusCodes.Status202Accepted;
        await WriteJsonAsync(context, accepted).ConfigureAwait(false);
    }

    /// <summary>A prompt of another session takes precedence: the run leaves the model at its next round boundary.</summary>
    private static async Task PauseRunAsync(HttpContext context)
    {
        var runId = GetRouteString(context, "runId");
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        await WriteJsonAsync(context, await repository.RequestPauseAsync(runId, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task ResumeRunAsync(HttpContext context)
    {
        var runId = GetRouteString(context, "runId");
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        // Durable before the reply: a caller that disconnects now still finds the run queued again.
        var (state, enqueue) = await repository.ResumeAsync(runId, CancellationToken.None).ConfigureAwait(false);
        if (enqueue)
            await context.RequestServices.GetRequiredService<RunWorkChannel>().EnqueueAsync(runId, CancellationToken.None).ConfigureAwait(false);
        await WriteJsonAsync(context, state).ConfigureAwait(false);
    }

    private static async Task SelectRunModelAsync(HttpContext context)
    {
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var runId = GetRouteString(context, "runId");
        var selection = await ReadJsonAsync<RunModelSelectionRequest>(context).ConfigureAwait(false);
        var run = await repository.GetAsync(runId, context.RequestAborted).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Der Lauf wurde nicht gefunden.");
        var request = await repository.GetRequestAsync(runId, context.RequestAborted).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Der Laufauftrag wurde nicht gefunden.");
        if (request.SessionId != selection.SessionId) throw new UnauthorizedAccessException("Die Modellauswahl gehört zu einer anderen Sitzung.");
        if (IsTerminal(run.State)) throw new InvalidOperationException("Der Lauf ist bereits abgeschlossen.");
        if (string.IsNullOrWhiteSpace(selection.ModelId) || selection.ModelId.Length > 512 || selection.ModelId.Any(char.IsControl)
            || selection.ReasoningEffort is { Length: > 32 }
            || selection.ReasoningEffort is { } effort && (string.IsNullOrWhiteSpace(effort)
                || effort.Any(character => !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '_' && character != '-'))) throw new ArgumentException("Ungültige Modellauswahl.");
        var receipt = await repository.RequestModelSelectionAsync(runId, selection, context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, receipt).ConfigureAwait(false);
    }

    private static async Task CancelRunAsync(HttpContext context)
    {
        var runId = GetRouteString(context, "runId");
        context.RequestServices.GetRequiredService<ComputerObservationStore>().RemoveRun(runId);
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var snapshot = await repository.GetAsync(runId, context.RequestAborted).ConfigureAwait(false);
        if (snapshot is null)
        {
            throw new KeyNotFoundException("Run not found.");
        }

        if (IsTerminal(snapshot.State))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var processor = context.RequestServices.GetRequiredService<RunProcessor>();
        // Persist cancellation before signalling the in-memory worker: it may be
        // between its last native error and scheduling a durable retry.
        // A subagent the user stopped on purpose carries its own code: the main agent reads why it ended and goes on.
        var stoppedSubagent = context.Request.Query["stop"] == MissumAiProtocol.SubagentStopValue
            && await repository.GetRequestAsync(runId, context.RequestAborted).ConfigureAwait(false) is { Subagent: not null };
        _ = stoppedSubagent
            ? await repository.CancelAsync(runId, RunProcessor.SubagentStoppedByUserCode, "user", context.RequestAborted).ConfigureAwait(false)
            : await repository.CancelAsync(runId, context.RequestAborted).ConfigureAwait(false);
        _ = processor.Cancel(runId);

        context.Response.StatusCode = StatusCodes.Status202Accepted;
    }

    /// <summary>The user ends one background process by its id; its run goes on and gets the reason.</summary>
    private static async Task StopProcessAsync(HttpContext context)
    {
        var processId = GetRouteString(context, "processId");
        var request = await ReadJsonAsync<ProcessStopRequest>(context).ConfigureAwait(false);
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var runId = await repository.GetProcessRunAsync(processId, context.RequestAborted).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Process not found.");
        _ = await repository.RequestClientToolStopAsync(runId, processId, request.Reason, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status202Accepted;
    }

    private static async Task CancelRunByKeyAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<RunCancelByKeyRequest>(context).ConfigureAwait(false);
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var runId = await repository.CancelByIdempotencyKeyAsync(request, context.RequestAborted).ConfigureAwait(false);
        if (runId is not null)
        {
            context.RequestServices.GetRequiredService<ComputerObservationStore>().RemoveRun(runId);
            _ = context.RequestServices.GetRequiredService<RunProcessor>().Cancel(runId);
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task CreateUploadAsync(HttpContext context)
    {
        var manifest = await ReadJsonAsync<UploadManifest>(context).ConfigureAwait(false);
        var uploads = context.RequestServices.GetRequiredService<UploadService>();
        var result = await uploads.CreateAsync(manifest, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status201Created;
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static async Task GetUploadAsync(HttpContext context)
    {
        var uploads = context.RequestServices.GetRequiredService<UploadService>();
        var result = await uploads.GetAsync(GetRouteString(context, "uploadId"), context.RequestAborted).ConfigureAwait(false);
        if (result is null)
        {
            throw new KeyNotFoundException("Upload not found.");
        }

        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static async Task ExportOriginalUploadAsync(HttpContext context)
    {
        var uploads = context.RequestServices.GetRequiredService<UploadService>();
        var id = GetRouteString(context, "uploadId");
        var upload = await uploads.GetCompletedAsync(id, context.RequestAborted).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The original image upload is no longer available.");
        if (!upload.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only original image uploads can be exported here.");
        var path = await uploads.ResolveCompletedPathAsync(id, context.RequestAborted).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The original image payload is no longer available.");
        await using (var source = File.OpenRead(path))
        {
            var sha = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(source, context.RequestAborted).ConfigureAwait(false));
            if (source.Length != upload.Length || !sha.Equals(upload.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The original image does not match the verified upload.");
        }
        var artifacts = context.RequestServices.GetRequiredService<ArtifactService>();
        var result = await artifacts.ImportAsync(path, upload.FileName, upload.MediaType,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["role"] = "original", ["sourceUploadId"] = id,
            }, context.RequestAborted).ConfigureAwait(false);
        if (result.Length != upload.Length || !result.Sha256.Equals(upload.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The original image does not match the verified upload.");
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static async Task PutUploadChunkAsync(HttpContext context)
    {
        var expectedSha = context.Request.Headers["X-Chunk-SHA256"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(expectedSha))
        {
            throw new ArgumentException("X-Chunk-SHA256 is required.");
        }

        var indexText = GetRouteString(context, "index");
        if (!int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            throw new ArgumentException("Chunk index is invalid.");
        }

        var uploads = context.RequestServices.GetRequiredService<UploadService>();
        var result = await uploads.PutChunkAsync(
            GetRouteString(context, "uploadId"),
            index,
            context.Request.Body,
            expectedSha,
            context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static async Task CompleteUploadAsync(HttpContext context)
    {
        var uploads = context.RequestServices.GetRequiredService<UploadService>();
        var result = await uploads.CompleteAsync(GetRouteString(context, "uploadId"), context.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static async Task DeleteUploadAsync(HttpContext context)
    {
        var uploads = context.RequestServices.GetRequiredService<UploadService>();
        await uploads.DeleteAsync(GetRouteString(context, "uploadId"), context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task GetArtifactAsync(HttpContext context)
    {
        var artifacts = context.RequestServices.GetRequiredService<ArtifactService>();
        var artifact = await artifacts.ResolveAsync(GetRouteString(context, "artifactId"), context.RequestAborted).ConfigureAwait(false);
        if (artifact is null)
        {
            throw new KeyNotFoundException("Artifact not found.");
        }

        context.Response.Headers.ETag = $"\"{artifact.Descriptor.Sha256}\"";
        await Results.File(
            artifact.Path,
            artifact.Descriptor.MediaType,
            artifact.Descriptor.FileName,
            enableRangeProcessing: true).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static async Task SearchWebAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<WebSearchRequest>(context).ConfigureAwait(false);
        var research = context.RequestServices.GetRequiredService<WebResearchService>();
        await WriteJsonAsync(context, await research.SearchAsync(request, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task FetchWebAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<WebFetchRequest>(context).ConfigureAwait(false);
        await WriteJsonAsync(context, await WebResearchService.FetchAsync(request, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task TranscribeAudioAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<TranscriptionRequest>(context).ConfigureAwait(false);
        if (request.Language?.Length > 16)
        {
            throw new ArgumentException("Transcription language may contain at most 16 characters.");
        }
        var uploads = context.RequestServices.GetRequiredService<UploadService>();
        var upload = await uploads.GetCompletedAsync(request.UploadId, context.RequestAborted).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Completed audio upload not found.");
        if (!upload.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            && !upload.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only completed audio or video uploads can be transcribed.");
        }

        var workers = context.RequestServices.GetRequiredService<WorkerOrchestrator>();
        await WriteJsonAsync(context, await workers.TranscribeAsync(request, cancellationToken: context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task SynthesizeSpeechAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<SpeechRequest>(context).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.Text)
            || request.Text.Length > 10_000
            || request.Speed is < 0.5 or > 2.0
            || string.IsNullOrWhiteSpace(request.Voice)
            || request.Voice?.Length > 64
            || !string.Equals(request.Format, "wav", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Speech text, voice, format, or speed is outside the protocol limits.");
        }

        request = request with { Text = GermanSpeechTextNormalizer.Normalize(request.Text) };
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 10_000)
        {
            throw new ArgumentException("Speech text is empty or too long after mathematical notation was normalized.");
        }

        var workers = context.RequestServices.GetRequiredService<WorkerOrchestrator>();
        await WriteJsonAsync(context, await workers.SynthesizeAsync(request, cancellationToken: context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task CreateSpeechSessionAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<SpeechSessionRequest>(context).ConfigureAwait(false);
        if (!string.Equals(request.Language, "de", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(request.Language, "de-DE", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Vorlesesitzungen unterstützen ausschließlich deutsche Sprachausgabe.");
        }
        var workers = context.RequestServices.GetRequiredService<WorkerOrchestrator>();
        var result = await workers.BeginSpeechSessionAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status201Created;
        context.Response.Headers.Location = $"/v1/audio/speech/sessions/{Uri.EscapeDataString(result.SessionId)}";
        await WriteJsonAsync(context, result).ConfigureAwait(false);
    }

    private static async Task SynthesizeSpeechParagraphAsync(HttpContext context)
    {
        var sessionId = GetRouteString(context, "sessionId");
        var request = await ReadJsonAsync<SpeechParagraphRequest>(context).ConfigureAwait(false);
        if (request.ParagraphIndex < 0
            || request.Speed is < 0.5 or > 2.0
            || string.IsNullOrWhiteSpace(request.Text)
            || request.Text.Length > 3_000)
        {
            throw new ArgumentException("Absatzindex, Text oder Geschwindigkeit liegt außerhalb der Vorlesegrenzen.");
        }
        IReadOnlyList<SpeechParagraphPart>? parts = null;
        if (request.Parts is { Count: > 0 })
        {
            if (request.Parts.Count > 256)
            {
                throw new ArgumentException("Ein Vorleseabsatz enthält zu viele Satzteile.");
            }
            var normalizedParts = new List<SpeechParagraphPart>(request.Parts.Count);
            var seenIndexes = new HashSet<int>();
            foreach (var part in request.Parts)
            {
                var text = GermanSpeechTextNormalizer.Normalize(part.Text);
                if (part.SegmentIndex < 0
                    || !seenIndexes.Add(part.SegmentIndex)
                    || part.Speed is < 0.5 or > 2.0
                    || part.PauseBeforeMilliseconds is < 0 or > 1_500
                    || part.PauseAfterMilliseconds is < 0 or > 1_500
                    || string.IsNullOrWhiteSpace(text)
                    || text.Length > 3_000)
                {
                    throw new ArgumentException("Ein Satzteil des Vorleseabsatzes ist ungültig.");
                }
                normalizedParts.Add(part with { Text = text });
            }
            var combined = string.Join(' ', normalizedParts.Select(static part => part.Text));
            if (combined.Length > 3_000)
            {
                throw new ArgumentException("Die Satzteile überschreiten gemeinsam die Vorlesegrenze des Absatzes.");
            }
            parts = normalizedParts;
            request = request with { Text = combined, Parts = parts };
        }
        else
        {
            request = request with { Text = GermanSpeechTextNormalizer.Normalize(request.Text), Parts = null };
        }
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 3_000)
        {
            throw new ArgumentException("Der Absatz ist nach der mathematischen Normalisierung leer oder zu lang.");
        }
        var workers = context.RequestServices.GetRequiredService<WorkerOrchestrator>();
        await WriteJsonAsync(
            context,
            await workers.SynthesizeSpeechParagraphAsync(
                sessionId,
                request,
                context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static Task EndSpeechSessionAsync(HttpContext context) =>
        CompleteSpeechSessionAsync(context, cancelled: false);

    private static Task CancelSpeechSessionAsync(HttpContext context) =>
        CompleteSpeechSessionAsync(context, cancelled: true);

    private static async Task CompleteSpeechSessionAsync(HttpContext context, bool cancelled)
    {
        var sessionId = GetRouteString(context, "sessionId");
        var workers = context.RequestServices.GetRequiredService<WorkerOrchestrator>();
        await WriteJsonAsync(
            context,
            await workers.EndSpeechSessionAsync(
                sessionId,
                cancelled,
                context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task ClassifyUtteranceIntentAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<UtteranceIntentRequest>(context).ConfigureAwait(false);
        var service = context.RequestServices.GetRequiredService<UtteranceIntentService>();
        await WriteJsonAsync(
            context,
            await service.ClassifyAsync(request, context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task CreateLiveCaptionSessionAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<LiveCaptionSessionRequest>(context).ConfigureAwait(false);
        var captions = context.RequestServices.GetRequiredService<LiveCaptionService>();
        var snapshot = await captions.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status201Created;
        context.Response.Headers.Location = $"/v1/audio/live-captions/sessions/{Uri.EscapeDataString(snapshot.SessionId)}";
        await WriteJsonAsync(context, snapshot).ConfigureAwait(false);
    }

    private static async Task GetLiveCaptionSessionAsync(HttpContext context)
    {
        var captions = context.RequestServices.GetRequiredService<LiveCaptionService>();
        await WriteJsonAsync(
            context,
            await captions.GetAsync(
                GetRouteString(context, "sessionId"),
                context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task KeepLiveCaptionSessionAliveAsync(HttpContext context)
    {
        var captions = context.RequestServices.GetRequiredService<LiveCaptionService>();
        await WriteJsonAsync(
            context,
            await captions.KeepAliveAsync(
                GetRouteString(context, "sessionId"),
                context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task PutLiveCaptionChunkAsync(HttpContext context)
    {
        if (context.Request.ContentType is not { } contentType
            || !contentType.StartsWith("audio/wav", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Live-Untertitel-Audio muss audio/wav verwenden.");
        }
        if (!long.TryParse(
            GetRouteString(context, "sequence"),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var sequence)
            || sequence < 0)
        {
            throw new ArgumentException("Live-Untertitel-Sequenz ist ungültig.");
        }

        var audio = await GatewayRequestReader.ReadBinaryAsync(
            context,
            MissumAiProtocol.MaximumLiveCaptionChunkBytes).ConfigureAwait(false);
        LiveCaptionChunkMetadata? metadata = null;
        var turnId = context.Request.Headers[MissumAiHeaders.CaptionTurnId].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(turnId))
        {
            if (!long.TryParse(
                    context.Request.Headers[MissumAiHeaders.CaptionRevision].FirstOrDefault(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var revision)
                || revision < 0
                || !int.TryParse(
                    context.Request.Headers[MissumAiHeaders.CaptionWindowStartMilliseconds].FirstOrDefault(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var windowStartMilliseconds)
                || windowStartMilliseconds < 0
                || !bool.TryParse(
                    context.Request.Headers[MissumAiHeaders.CaptionFinal].FirstOrDefault(),
                    out var isFinal))
            {
                throw new ArgumentException("Diktierfenster-Metadaten sind ungültig.");
            }
            metadata = new LiveCaptionChunkMetadata(
                turnId,
                revision,
                windowStartMilliseconds,
                isFinal);
        }
        var captions = context.RequestServices.GetRequiredService<LiveCaptionService>();
        await WriteJsonAsync(
            context,
            await captions.ProcessChunkAsync(
                GetRouteString(context, "sessionId"),
                sequence,
                audio,
                metadata,
                context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task StopLiveCaptionSessionAsync(HttpContext context)
    {
        var captions = context.RequestServices.GetRequiredService<LiveCaptionService>();
        await WriteJsonAsync(
            context,
            await captions.StopSessionAsync(
                GetRouteString(context, "sessionId"),
                context.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static async Task GenerateImageAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<ImageGenerationRequest>(context).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.Prompt)
            || request.Prompt.Length > 10_000
            || request.Width is < 256 or > 1536
            || request.Height is < 256 or > 1536
            || request.Width % 64 != 0
            || request.Height % 64 != 0
            || request.Count is < 1 or > 4)
        {
            throw new ArgumentException("Image generation parameters are outside the protocol limits.");
        }

        var runRequest = new RunRequest(
            MissumAiProtocol.Version,
            RunMode.General,
            [new RunMessage("user", [new ContentPart("text", request.Prompt)])],
            Workload: new RunWorkload(
                RunWorkloadKind.ImageGeneration,
                Prompt: request.Prompt,
                Width: request.Width,
                Height: request.Height,
                Seed: request.Seed,
                Count: request.Count));
        await AcceptSpecialRunAsync(context, runRequest).ConfigureAwait(false);
    }

    private static async Task AnalyzeMediaAsync(HttpContext context)
    {
        var request = await ReadJsonAsync<MediaJobRequest>(context).ConfigureAwait(false);
        if (request.PreferredModelId is { } modelId
            && (string.IsNullOrWhiteSpace(modelId) || modelId.Length > 512 || modelId.Any(char.IsControl)))
            throw new ArgumentException("preferredModelId must contain a bounded model ID.");
        if (request.Prompt?.Length > 10_000
            || request.Options?.Count > 32
            || request.Options?.Any(static option =>
                string.IsNullOrWhiteSpace(option.Key)
                || option.Key.Length > 64
                || option.Value is null
                || option.Value.Length > 1_024) == true)
        {
            throw new ArgumentException("Media prompt or options exceed the protocol limits.");
        }
        var uploads = context.RequestServices.GetRequiredService<UploadService>();
        var upload = await uploads.GetCompletedAsync(request.UploadId, context.RequestAborted).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Completed media upload not found.");
        if (!upload.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !upload.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            && !upload.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The uploaded media type cannot be analyzed.");
        }
        ValidateDetailWindows(request.DetailWindows);

        var options = new Dictionary<string, string>(request.Options ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            ["mediaType"] = upload.MediaType,
        };
        var prompt = string.IsNullOrWhiteSpace(request.Prompt) ? "Analysiere dieses Medium fachlich." : request.Prompt;
        var runRequest = new RunRequest(
            MissumAiProtocol.Version,
            RunMode.General,
            [new RunMessage("user", [new ContentPart("text", prompt, UploadId: request.UploadId, MediaType: upload.MediaType, FileName: upload.FileName)])],
            UploadIds: [request.UploadId],
            Workload: new RunWorkload(
                RunWorkloadKind.MediaAnalysis,
                UploadId: request.UploadId,
                Prompt: prompt,
                Options: options,
                DetailWindows: request.DetailWindows),
            PreferredGeneralModelId: request.PreferredModelId,
            ReasoningEffort: request.ReasoningEffort);
        await AcceptSpecialRunAsync(context, runRequest).ConfigureAwait(false);
    }

    private static void ValidateDetailWindows(IReadOnlyList<MediaTimeWindow>? windows)
    {
        if (windows is null)
        {
            return;
        }
        if (windows.Count > 3 || windows.Any(static window =>
            !double.IsFinite(window.Start)
            || !double.IsFinite(window.End)
            || window.Start < 0
            || window.End <= window.Start
            || window.End > 3_600))
        {
            throw new ArgumentException("Media detail windows must contain at most three valid ranges within 60 minutes.");
        }
    }

    private static async Task AcceptSpecialRunAsync(HttpContext context, RunRequest request)
    {
        var idempotencyKey = context.Request.Headers[MissumAiHeaders.IdempotencyKey].FirstOrDefault();
        if (idempotencyKey?.Length > 128)
        {
            throw new ArgumentException("Idempotency-Key may contain at most 128 characters.");
        }

        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var queue = context.RequestServices.GetRequiredService<RunWorkChannel>();
        var (snapshot, created) = await repository.CreateAsync(request, idempotencyKey, context.RequestAborted).ConfigureAwait(false);
        if (created && snapshot.State == RunState.Queued)
        {
            await queue.EnqueueAsync(snapshot.RunId, context.RequestAborted).ConfigureAwait(false);
        }

        context.Response.StatusCode = created ? StatusCodes.Status202Accepted : StatusCodes.Status200OK;
        await WriteJsonAsync(
            context,
            new RunAccepted(snapshot.RunId, snapshot.State, snapshot.CreatedAt, $"/v1/runs/{Uri.EscapeDataString(snapshot.RunId)}/events")).ConfigureAwait(false);
    }

    private static async Task StoreComputerObservationAsync(HttpContext context, string runId, string proposalId)
    {
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var token = context.RequestAborted;
        var request = await repository.GetRequestAsync(runId, token).ConfigureAwait(false);
        var snapshot = await repository.GetAsync(runId, token).ConfigureAwait(false);
        var checkpoint = await repository.GetCheckpointAsync(runId, token).ConfigureAwait(false);
        var proposal = await repository.GetToolProposalAsync(proposalId, runId, token).ConfigureAwait(false);
        // Only the run must offer Computer-Use; it may offer any other tool next to it. An observation and an action
        // (with image) may bring a picture.
        if (request?.ClientTools?.Any(t => t.Name == "computer.observe") != true
            || snapshot?.State is not (RunState.WaitingForClient or RunState.Running)
            || checkpoint?.PendingProposalId != proposalId || proposal?.Name is not ("computer.observe" or "computer.act")
            || proposal.ExpiresAt <= DateTimeOffset.UtcNow
            || await repository.GetClientToolResultAsync(proposalId, token).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("Computer-Beobachtung ist für diesen Lauf nicht freigegeben oder nicht mehr aktuell.");
        if (context.Request.ContentType != "image/png" || context.Request.ContentLength is > ComputerObservationStore.MaximumBytes)
            throw new ArgumentException("Computer-Beobachtung muss ein PNG bis maximal 7 MiB sein.");
        using var stream = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            var read = await context.Request.Body.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) break;
            if (stream.Length + read > ComputerObservationStore.MaximumBytes) throw new ArgumentException("Computer-Beobachtung ist zu groß.");
            await stream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        if (await repository.IsTerminalStateAsync(runId, token).ConfigureAwait(false)
            || await repository.GetClientToolResultAsync(proposalId, token).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("Der Computer-Werkzeugauftrag ist nicht mehr aktiv.");
        var id = context.RequestServices.GetRequiredService<ComputerObservationStore>().Put(runId, proposalId, stream.ToArray());
        await WriteJsonAsync(context, new { observationTransferId = id }).ConfigureAwait(false);
    }

    private static Task<T> ReadJsonAsync<T>(HttpContext context) =>
        GatewayRequestReader.ReadJsonAsync<T>(context, JsonOptions);

    private static async Task<ClientToolResult> ReadClientToolResultAsync(HttpContext context, string runId)
    {
        var repository = context.RequestServices.GetRequiredService<RunRepository>();
        var run = await repository.GetAsync(runId, context.RequestAborted).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Run not found.");
        var request = await repository.GetRequestAsync(runId, context.RequestAborted).ConfigureAwait(false);
        var coding = request?.Mode == RunMode.Coding;
        if (coding && context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = null;
        var maximum = MissumAiProtocol.MaximumToolResultTextBytes + (64 * 1024);
        if (!coding && context.Request.ContentLength is > 0 && context.Request.ContentLength > maximum)
        {
            throw new ArgumentException("Client tool result exceeds the 4 MiB protocol limit.");
        }

        using var buffer = new MemoryStream();
        var bytes = new byte[64 * 1024];
        while (true)
        {
            var read = await context.Request.Body.ReadAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (!coding && buffer.Length + read > maximum)
            {
                throw new ArgumentException("Client tool result exceeds the 4 MiB protocol limit.");
            }
            buffer.Write(bytes, 0, read);
        }
        buffer.Position = 0;
        var result = await JsonSerializer.DeserializeAsync<ClientToolResult>(buffer, JsonOptions, context.RequestAborted).ConfigureAwait(false)
            ?? throw new JsonException("Request body is required.");
        if (buffer.Length > maximum)
        {
            // Complete file reads and complete process output (stdout/stderr) reach the
            // model unshortened; only Coding runs reach this point without a body limit.
            var proposal = await repository.GetToolProposalAsync(result.ProposalId, runId, context.RequestAborted).ConfigureAwait(false);
            if (proposal is null || proposal.Name != ClientToolNames.CodingRead && !BackgroundProcessPolicy.IsDetachable(proposal.Name))
                throw new ArgumentException("Only complete coding.read and process results may exceed the 4 MiB protocol limit.");
        }
        return result;
    }

    private static Task WriteJsonAsync<T>(HttpContext context, T value) =>
        context.Response.WriteAsJsonAsync(value, JsonOptions, context.RequestAborted);

    private static string GetRouteString(HttpContext context, string name) =>
        Convert.ToString(context.Request.RouteValues[name], CultureInfo.InvariantCulture)
        ?? throw new ArgumentException($"Route value {name} is required.");

    private static long ParseLastEventId(HttpContext context)
    {
        var value = context.Request.Headers[MissumAiHeaders.LastEventId].FirstOrDefault()
            ?? context.Request.Query["after"].FirstOrDefault();
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id >= 0
            ? id
            : 0;
    }

    private static bool IsTerminal(RunState state) => state is
        RunState.Completed or RunState.Failed or RunState.Cancelled or RunState.Interrupted;

}
