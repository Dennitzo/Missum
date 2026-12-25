using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    internal const string SubagentModelSwitchCode = "subagent.model_switch";
    private const string SubagentModelSwitchInstruction =
        "Dieser Auftrag wurde wegen des Modellwechsels nicht gestartet. Beauftrage ihn mit einem neuen Aufruf erneut, falls er noch benötigt wird.";

    /// <summary>The user stopped this subagent (the stop control of Computer-Use); the main agent goes on without it.</summary>
    internal const string SubagentStoppedByUserCode = "subagent.stopped_by_user";
    private const string SubagentStoppedByUserInstruction =
        "Der Nutzer hat diesen Subagenten gestoppt. Er ist beendet und arbeitet nicht mehr. Dein eigener Auftrag läuft weiter: "
        + "Nutze die vorhandenen Teilergebnisse und erledige die übrige Arbeit selbst mit deinen anderen Werkzeugen. "
        + "Starte ihn nicht erneut und setze ihn nicht fort, außer der Nutzer bittet darum. Nenne in deiner Antwort, was dadurch offen geblieben ist.";
    private const string ComputerUseStoppedByUserInstruction =
        "Der Nutzer hat Computer-Use gestoppt, zum Beispiel weil er den PC gerade selbst braucht. Der Subagent ist beendet und arbeitet nicht mehr. "
        + "Dein eigener Auftrag läuft weiter: Nutze seine vorhandenen Ergebnisse und erledige die übrige Arbeit ohne Computer-Use mit deinen anderen Werkzeugen. "
        + "Starte Computer-Use nicht erneut und setze ihn nicht fort, außer der Nutzer bittet darum. Nenne in deiner Antwort, was dadurch offen oder ungeprüft geblieben ist.";

    // Serializes finding, creating and registering a child; never held while a child runs, waits or is prepared.
    private readonly SemaphoreSlim _subagentSpawnGate = new(1, 1);
    private readonly SubagentCoordinator _subagents = new();
    private readonly Dictionary<string, SubagentExecution> _subagentRuns = new(StringComparer.Ordinal);
    private CancellationToken _serviceStoppingToken;

    /// <summary>The child of a start call, or the refusal of that call.</summary>
    private sealed record SubagentStart(RunSnapshot? Child, RunRequest? Request, string? ResumedFrom = null,
        AgentToolExecutionResult? Refusal = null)
    {
        public static implicit operator SubagentStart(AgentToolExecutionResult refusal) => new(null, null, Refusal: refusal);
    }

    private sealed record SubagentExecution(string ParentRunId, CancellationTokenSource Cancellation, Task Completion);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        Task[] completions;
        lock (_activeGate) completions = _subagentRuns.Values.Select(static child => child.Completion).ToArray();
        if (completions.Length > 0)
            await Task.WhenAll(completions).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        base.Dispose();
        lock (_activeGate)
            foreach (var child in _subagentRuns.Values) child.Cancellation.Dispose();
        _subagentSpawnGate.Dispose();
    }

    private static bool IsTerminalSubagentState(RunState state) => state is
        RunState.Completed or RunState.Failed or RunState.Cancelled or RunState.Interrupted;

    /// <summary>A terminal main run owns the shutdown of every unfinished delegated branch.</summary>
    internal async Task CancelSubagentsForTerminalParentAsync(string parentRunId)
    {
        // MarkFailed/MarkCancelled also run inside a child runner. Never await
        // that runner from its own failure path or cancel its parent/siblings.
        if ((await _repository.GetRequestAsync(parentRunId).ConfigureAwait(false))?.Subagent is not null
            || await _repository.GetAsync(parentRunId).ConfigureAwait(false) is not { } parent
            || !IsTerminalSubagentState(parent.State)) return;

        var completions = new List<Task>();
        foreach (var (child, request) in await _repository.GetSubagentRunsAsync(parentRunId,
            activeOnly: true).ConfigureAwait(false))
        {
            if (child.RunId == parentRunId || request.Subagent is not { } relation
                || relation.ParentRunId != parentRunId) continue;
            // Commit cancellation before signalling inference: a racing late
            // completion cannot overwrite it. Completed branches stay intact.
            _ = await _repository.CancelAsync(child.RunId).ConfigureAwait(false);
            _ = Cancel(child.RunId);
            SubagentExecution? execution;
            lock (_activeGate) _ = _subagentRuns.TryGetValue(child.RunId, out execution);
            if (execution is not null)
                completions.Add(execution.Completion);
            else
            {
                // A persisted queued/suspended branch may have no runner on
                // this host. Its terminal receipt must still reach the parent.
                await DrainSubagentEventsAsync(child.RunId, relation, CancellationToken.None).ConfigureAwait(false);
                var final = await _repository.GetAsync(child.RunId).ConfigureAwait(false);
                if (final is not null)
                    await _repository.EnsureSubagentLifecycleEventAsync(RunEventTypes.SubagentCompleted,
                        SubagentLifecycle(final, request)).ConfigureAwait(false);
            }
        }
        if (completions.Count > 0) await Task.WhenAll(completions).ConfigureAwait(false);
    }

    internal static string BuildRunSessionCacheKey(RunRequest request, string runId, string role) =>
        ModelRuntimeClient.BuildSessionCacheKey(request.SessionId ?? runId, role,
            request.Mode == RunMode.Coding ? request.CodingOptions?.WorkspacePath : request.WorkspacePath,
            UserProfileContext.Fingerprint(request.UserProfile));

    internal static GpuLeaseMode SubagentLeaseMode(SubagentRunContext? relation) =>
        relation?.RuntimeInstanceId?.EndsWith("@subagent", StringComparison.Ordinal) == true
            ? GpuLeaseMode.CodingSecondary : GpuLeaseMode.Shared;

    internal async Task<AgentToolExecutionResult> ExecuteSubagentToolAsync(string toolName, JsonElement arguments,
        string parentRunId, string operationId, RunRequest parentRequest, ModelSelection selection, CancellationToken cancellationToken)
    {
        if (parentRequest.Subagent is not null)
            return SubagentFailure("subagent.recursion_denied", "Ein Subagent bearbeitet seinen Auftrag selbst und kann keine weiteren Subagenten starten.");
        if (toolName == SubagentToolNames.Wait)
            return await WaitForSubagentAsync(parentRunId, arguments.GetProperty("runId").GetString()!, cancellationToken).ConfigureAwait(false);
        return await StartSubagentAsync(arguments, parentRunId, operationId, parentRequest, selection,
            alwaysWait: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a child or continues the one this call already started. With the copy of the main model it returns at
    /// once; with one instance (and for agent.run) the main agent waits here, which is what lets the child work.
    /// </summary>
    private async Task<AgentToolExecutionResult> StartSubagentAsync(JsonElement arguments, string parentRunId, string operationId,
        RunRequest parentRequest, ModelSelection selection, bool alwaysWait, CancellationToken cancellationToken)
    {
        var requestedAgent = AgentToolCatalog.RequestedAgent(arguments);
        var inlineAgent = InlineAgentCatalog.Find(requestedAgent);
        if (requestedAgent != InlineAgents.General
            && (inlineAgent is null || !InlineAgentCatalog.Available(parentRequest).Contains(inlineAgent)))
            return SubagentFailure("agent.unavailable", "Dieser Agent ist für diesen Lauf nicht ausgewählt.");
        // Only decides whether this call waits. The child finds its place itself when it really starts.
        var availability = await _modelRuntime.GetSubagentAvailabilityAsync(selection.ModelId, selection.ContextLength, cancellationToken)
            .ConfigureAwait(false);
        // While an image is drawn on GPU 1 the child lines up behind it like behind any other subagent.
        var parallel = availability.IsParallelAdmitted || availability.Reason == GpuBusyWithImage;
        SubagentStart start;
        int? ahead = null;
        await _subagentSpawnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = arguments.GetProperty("task").GetString()!;
            if (await _repository.FindSubagentByOperationAsync(operationId, cancellationToken).ConfigureAwait(false) is { } previous)
                start = new(previous, await _repository.GetRequestAsync(previous.RunId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Der Subagentenauftrag fehlt."));
            else if (arguments.TryGetProperty("resumeRunId", out _))
                start = await ResumeSubagentAsync(arguments, parentRunId, operationId, parentRequest, selection,
                    inlineAgent, parallel, cancellationToken).ConfigureAwait(false);
            else if (parallel && !alwaysWait && _subagents.IsQueueFull)
                start = SubagentQueueFull();
            else if (inlineAgent is not null)
                start = await CreateInlineAgentAsync(inlineAgent, task, parentRunId, operationId, parentRequest, selection,
                    reattach: alwaysWait, cancellationToken).ConfigureAwait(false);
            else
            {
                var (agentId, childSessionId) = SubagentSession.Identify(operationId);
                var childRequest = SubagentSession.CreateRequest(parentRequest, task, AgentToolCatalog.GrantedAccess(parentRequest, arguments),
                    parentRunId, agentId, childSessionId, selection.ModelId, operationId);
                start = new(await _repository.CreateSubagentAsync(childRequest, SubagentSession.CreateCheckpoint(childRequest, selection, _toolCatalog),
                    operationId, cancellationToken).ConfigureAwait(false), childRequest);
            }
            if (start is { Child: { } started, Request: { } startedRequest } && !IsTerminalSubagentState(started.State))
            {
                await EnsureSubagentStartedAsync(started, startedRequest, cancellationToken).ConfigureAwait(false);
                _ = StartSubagentRunner(started.RunId, startedRequest, joinLine: parallel);
                ahead = _subagents.Ahead(started.RunId);
            }
        }
        finally { _subagentSpawnGate.Release(); }

        if (start is not { Child: { } child, Request: { } request }) return start.Refusal!;
        if (!IsTerminalSubagentState(child.State))
        {
            if (parallel && !alwaysWait) return SubagentStartedReceipt(child, request, ahead ?? 0, start.ResumedFrom);
            if (!await AwaitSubagentAsync(parentRunId, child.RunId, request, cancellationToken).ConfigureAwait(false))
                return WithResumedFrom(await SubagentStillRunningAsync(child.RunId, request, waitOffered: !alwaysWait, cancellationToken).ConfigureAwait(false), start.ResumedFrom);
        }
        return WithResumedFrom(await ReadSubagentResultAsync(child.RunId, cancellationToken).ConfigureAwait(false), start.ResumedFrom);
    }

    private static AgentToolExecutionResult SubagentQueueFull() => SubagentFailure(SubagentToolNames.QueueFullCode,
        $"Vor diesem Auftrag warten bereits {SubagentCoordinator.MaximumWaiting} Subagenten auf die parallele GPU. Es wurde kein weiterer gestartet. "
        + "Hole zuerst mit subagent.wait ein ausstehendes Ergebnis ab und beauftrage diese Teilaufgabe danach, oder bearbeite sie selbst.");

    private static AgentToolExecutionResult WithResumedFrom(AgentToolExecutionResult result, string? sourceRunId)
    {
        if (sourceRunId is null) return result;
        var receipt = JsonObject.Create(result.Result)!;
        receipt["resumedFromRunId"] = sourceRunId;
        return result with { Result = JsonSerializer.SerializeToElement(receipt, MissumAiProtocol.CreateJsonOptions()) };
    }

    /// <summary>The access level told to the main agent; an agent with its own tools has none.</summary>
    private static string? ReportedAccess(SubagentRunContext relation) =>
        InlineAgentCatalog.IsInline(relation) ? null : SubagentAccess.Effective(relation.Access);

    /// <summary>Where a child works, as its tool results and lifecycle events tell it; null while it waits for its first place.</summary>
    private static string? SubagentMode(SubagentRunContext relation) => relation.Placement
        ?? (relation.GpuIndex == 0 ? SubagentPlacement.Sequential
            : relation.GpuIndex is not null || relation.RuntimeInstanceId is not null ? SubagentPlacement.Parallel : null);

    private static SubagentRunEvent SubagentLifecycle(RunSnapshot child, RunRequest request)
    {
        var relation = request.Subagent!;
        return new(relation.ParentRunId, child.RunId, relation.AgentId, relation.AssignedTask,
            child.SelectedModel ?? request.PreferredGeneralModelId ?? request.PreferredCodingModelId ?? "", child.State,
            request.SessionId, child.ErrorCode, relation.Specialization, relation.OriginToolStepId, relation.GpuIndex,
            ReportedAccess(relation), SubagentMode(relation));
    }

    /// <summary>
    /// The child whose final result a tool receipt carries, or null. A start carries it when the main agent waited in
    /// the call or when the same child had already finished.
    /// </summary>
    internal static string? DeliveredSubagentRunId(string toolName, JsonElement arguments, JsonElement result)
    {
        // A wait that ended early for another session has delivered nothing yet.
        if (IsRunningSubagentReceipt(result)) return null;
        if (toolName == SubagentToolNames.Wait) return arguments.GetProperty("runId").GetString();
        return toolName is SubagentToolNames.Spawn or InlineAgentCatalog.RunTool or ImageToolName && SubagentToolNames.IsEndedStatus(Text("status"))
            && Text("result") is not null ? Text("runId") : null;

        string? Text(string name) => result.ValueKind == JsonValueKind.Object && result.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static AgentToolExecutionResult SubagentFailure(string code, string message) =>
        new(JsonSerializer.SerializeToElement(new { status = "failed", errorCode = code, message }), [],
            Succeeded: false, ErrorCode: code, ErrorMessage: message);

    private static AgentToolExecutionResult SubagentStartedReceipt(RunSnapshot child, RunRequest request, int ahead, string? resumedFrom) =>
        new(JsonSerializer.SerializeToElement(new
        {
            status = "started", isRunning = true, runId = child.RunId, agentId = request.Subagent!.AgentId,
            resumedFromRunId = resumedFrom,
            modelId = child.SelectedModel ?? request.PreferredGeneralModelId, gpuIndex = 1,
            task = request.Subagent.AssignedTask, sessionId = request.SessionId,
            agent = request.Subagent.Specialization ?? InlineAgents.General, access = ReportedAccess(request.Subagent),
            mode = SubagentPlacement.Parallel, queuedBehind = ahead > 0 ? ahead : (int?)null,
            instruction = (ahead > 0 ? $"Der Subagent beginnt, sobald {ahead} vor ihm eingereihte fertig sind. " : "")
                + "Arbeite parallel an deiner eigenen Aufgabe. Hole dieses Ergebnis mit subagent.wait ab, sobald du es brauchst.",
        }, MissumAiProtocol.CreateJsonOptions()), []);

    private async Task EnsureSubagentStartedAsync(RunSnapshot child, RunRequest request, CancellationToken cancellationToken) =>
        await _repository.EnsureSubagentLifecycleEventAsync(RunEventTypes.SubagentStarted, SubagentLifecycle(child, request),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Starts the one runner a child has in this process. Joining the line for the copy here gives children the order of
    /// their starts, and only a runner that still has to end, and leaves the line then, can ever stand in it.
    /// </summary>
    private Task StartSubagentRunner(string runId, RunRequest request, bool joinLine = false)
    {
        lock (_activeGate)
        {
            if (_subagentRuns.TryGetValue(runId, out var existing)) return existing.Completion;
            if (joinLine) _ = _subagents.Enter(runId);
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_serviceStoppingToken);
            var completion = Task.Run(() => RunSubagentAsync(runId, request, cancellation), CancellationToken.None);
            _subagentRuns[runId] = new(request.Subagent!.ParentRunId, cancellation, completion);
            return completion;
        }
    }

    private async Task RunSubagentAsync(string runId, RunRequest request, CancellationTokenSource cancellation)
    {
        var relation = request.Subagent!;
        var cacheRole = request.Mode == RunMode.Coding ? "coding" : "general";
        using var relayCancellation = new CancellationTokenSource();
        var relay = RelaySubagentEventsAsync(runId, relation, relayCancellation.Token);
        try
        {
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var snapshot = await _repository.GetAsync(runId, cancellation.Token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Der Subagentenlauf fehlt.");
                if (IsTerminalSubagentState(snapshot.State)) break;
                var parent = await _repository.GetAsync(relation.ParentRunId, cancellation.Token).ConfigureAwait(false);
                if (parent is null || IsTerminalSubagentState(parent.State))
                {
                    await MarkCancelledAsync(runId).ConfigureAwait(false);
                    break;
                }
                if (await _repository.IsPauseRequestedAsync(runId, cancellation.Token).ConfigureAwait(false))
                {
                    // Also a child that waits for its client gives the copy to the session that comes first now.
                    await LeaveForPauseAsync(runId).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation.Token).ConfigureAwait(false);
                    continue;
                }
                if (await _repository.GetProviderRetryTimeAsync(runId, cancellation.Token).ConfigureAwait(false) is { } retryTime
                    && retryTime > DateTimeOffset.UtcNow)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellation.Token).ConfigureAwait(false);
                    continue;
                }
                var checkpoint = await _repository.GetCheckpointAsync(runId, cancellation.Token).ConfigureAwait(false);
                if (await GetSubagentResumeDelayAsync(runId, checkpoint, DateTimeOffset.UtcNow, cancellation.Token).ConfigureAwait(false) is { } delay)
                {
                    await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
                    continue;
                }
                await _repository.UpdateStateAsync(runId, RunState.Running, checkpoint?.SelectedModelId,
                    cancellationToken: cancellation.Token).ConfigureAwait(false);
                if (IsImageAgent(relation))
                {
                    await DrawSubagentAsync(runId, request, cancellation.Token).ConfigureAwait(false);
                    break;
                }
                try { await ProcessAsync(runId, cancellation.Token).ConfigureAwait(false); }
                catch (RunWaitingForClientException) { }
                catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                {
                    // The runtime or the copy is gone: the next attempt finds its place again from the saved checkpoint.
                    if (!IsSubagentInstanceGone(exception) && !await TryScheduleProviderRetryAsync(runId, exception).ConfigureAwait(false)) throw;
                    _subagents.Leave(runId);
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_serviceStoppingToken.IsCancellationRequested)
        { await MarkInterruptedAsync(runId).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { await MarkCancelledAsync(runId).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        { await MarkFailedAsync(runId, exception).ConfigureAwait(false); }
        finally
        {
            RunSnapshot? final;
            try
            {
                final = await _repository.GetAsync(runId).ConfigureAwait(false);
                request = await _repository.GetRequestAsync(runId).ConfigureAwait(false) ?? request;
                if (final?.State == RunState.Completed) await DiscardSubagentSessionAsync(request, cacheRole).ConfigureAwait(false);
            }
            // Only now: the next child on the copy must not save a session that is already over.
            finally { _subagents.Forget(runId); }
            await relayCancellation.CancelAsync().ConfigureAwait(false);
            try { await relay.ConfigureAwait(false); }
            catch (OperationCanceledException) when (relayCancellation.IsCancellationRequested) { }
            await DrainSubagentEventsAsync(runId, relation, CancellationToken.None).ConfigureAwait(false);
            if (final is not null)
                await _repository.EnsureSubagentLifecycleEventAsync(RunEventTypes.SubagentCompleted,
                    SubagentLifecycle(final, request)).ConfigureAwait(false);
            // Last: unloading can wait for a prefill of the main agent, and nobody should wait for that to see the result.
            await ReleaseSubagentCopyAsync(request).ConfigureAwait(false);
        }
    }

    /// <summary>The GPU 1 copy is loaded when a subagent starts and unloaded when the last one in line has ended.</summary>
    private async Task ReleaseSubagentCopyAsync(RunRequest request)
    {
        if (_subagents.IsInUse || _serviceStoppingToken.IsCancellationRequested) return;
        // An image subagent uses no copy, but one that worked before it left the copy to the line that has ended now.
        var instance = request.Subagent is { } relation && IsImageAgent(relation)
            ? (await _repository.GetAsync(relation.ParentRunId).ConfigureAwait(false))?.SelectedModel + "@subagent"
            : request.Subagent?.RuntimeInstanceId;
        if (instance is null or "@subagent" || !instance.EndsWith("@subagent", StringComparison.Ordinal)) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_serviceStoppingToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await _modelRuntime.ReleaseSubagentModelAsync(instance, () => !_subagents.IsInUse, limit.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _runtime.WriteLog("Warning", "subagent.release_failed", "Die Modellkopie des Subagenten bleibt vorerst geladen: " + exception.Message);
        }
    }

    /// <summary>A finished child is never continued; a stopped or failed one keeps its snapshot for resumeRunId.</summary>
    private async Task DiscardSubagentSessionAsync(RunRequest request, string cacheRole)
    {
        if (request.Subagent is not { RuntimeInstanceId: { } instance } relation) return;
        // Cleaning up must not keep the main agent waiting for long; the cache limit removes what stays behind.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_serviceStoppingToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            _ = await _modelRuntime.DiscardSubagentSessionAsync(instance,
                BuildRunSessionCacheKey(request, relation.AgentId, cacheRole), limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _runtime.WriteLog("Warning", "subagent.discard_failed", $"Der Sitzungscache von {relation.AgentId} bleibt vorerst erhalten: {exception.Message}");
        }
    }

    private static bool IsSubagentInstanceGone(Exception exception) => exception is SubagentPlacementChangedException
        || exception is InvalidOperationException && exception.Message.StartsWith("subagent.instance_not_loaded:", StringComparison.Ordinal);

    /// <summary>Null when the suspended child has new work; otherwise how long its runner sleeps before polling again.</summary>
    internal async Task<TimeSpan?> GetSubagentResumeDelayAsync(string runId, AgentRunCheckpoint? checkpoint, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // A pending process is collected when it returns or, after its grace
        // period, detached so the child keeps working in parallel.
        if (checkpoint?.PendingProposalId is { } pending
            && await _repository.GetClientToolResultAsync(pending, cancellationToken).ConfigureAwait(false) is null
            && !(checkpoint.PendingDetachAt is { } detachAt && detachAt <= now))
            return TimeSpan.FromMilliseconds(100);
        // At its completion barrier the child sleeps until a background process ends
        // or new input arrives; it never spins through empty model-free resumes.
        if (checkpoint is { WaitingForBackground: true, PendingProposalId: null }
            && !await _repository.HasDeliverableBackgroundResultAsync(runId, cancellationToken).ConfigureAwait(false)
            && !await _repository.HasPendingSteeringAsync(runId, cancellationToken).ConfigureAwait(false))
            return TimeSpan.FromMilliseconds(250);
        return null;
    }

    private async Task RelaySubagentEventsAsync(string childRunId, SubagentRunContext relation, CancellationToken cancellationToken)
    {
        // Wake on the child's committed events instead of reading the database every 100 ms; the
        // one-second timeout only covers changes that do not append an event.
        using var events = _repository.SubscribeEvents(childRunId);
        // The place is read once: a child that stays silent for long would otherwise search all events of the others
        // every second.
        long? cursor = null;
        while (true)
        {
            try { cursor = await DrainSubagentEventsAsync(childRunId, relation, cancellationToken, cursor).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                // The relay must outlive a locked database: without it the app sees neither progress nor tool calls.
                _runtime.WriteLog("Warning", "subagent.relay_failed", $"Ereignisse von {relation.AgentId} werden erneut weitergegeben: {exception.Message}");
                cursor = null;
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(TimeSpan.FromSeconds(1));
            try { _ = await events.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            while (events.Reader.TryRead(out _)) { }
        }
    }

    /// <summary>Returns the last event that has been forwarded.</summary>
#pragma warning disable CA1068 // The known place is optional.
    private async Task<long> DrainSubagentEventsAsync(string childRunId, SubagentRunContext relation, CancellationToken cancellationToken,
        long? known = null)
#pragma warning restore CA1068
    {
        var cursor = known ?? await _repository.GetSubagentForwardCursorAsync(relation.ParentRunId, childRunId, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var page = await _repository.GetEventsPageAfterAsync(childRunId, cursor, cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var item in page)
            {
                _ = await _repository.ForwardSubagentEventAsync(new(relation.AgentId, relation.ParentRunId, childRunId, item), cancellationToken).ConfigureAwait(false);
                cursor = item.Id;
            }
            if (page.Count < 256) return cursor;
        }
    }

    /// <summary>Waits for a subagent; false as soon as a prompt of another session asks the parent to pause.</summary>
    private async Task<bool> WaitUnlessPausedAsync(string parentRunId, Task completion, CancellationToken cancellationToken)
    {
        while (!completion.IsCompleted)
        {
            if (await _repository.IsPauseRequestedAsync(parentRunId, cancellationToken).ConfigureAwait(false)) return false;
            _ = await Task.WhenAny(completion, Task.Delay(500, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        return true;
    }

    /// <summary>
    /// Blocks the main agent for a child, which is what allows a child on the main instance to work. False when a prompt
    /// of another session takes precedence: the main agent then has to reach its round boundary, where it leaves the run
    /// queue. The child keeps its work and is awaited again later.
    /// </summary>
    private async Task<bool> AwaitSubagentAsync(string parentRunId, string childRunId, RunRequest request, CancellationToken cancellationToken)
    {
        using var awaiting = _subagents.Await(childRunId);
        var completion = StartSubagentRunner(childRunId, request);
        if (!await WaitUnlessPausedAsync(parentRunId, completion, cancellationToken).ConfigureAwait(false)) return false;
        await completion.ConfigureAwait(false);
        return true;
    }

    private async Task<AgentToolExecutionResult> SubagentStillRunningAsync(string childRunId, RunRequest request, bool waitOffered,
        CancellationToken cancellationToken)
    {
        var relation = (await _repository.GetRequestAsync(childRunId, cancellationToken).ConfigureAwait(false) ?? request).Subagent!;
        return new(JsonSerializer.SerializeToElement(new
        {
            status = "running", runId = childRunId, agentId = relation.AgentId, isRunning = true,
            agent = relation.Specialization ?? InlineAgents.General, access = ReportedAccess(relation),
            mode = SubagentMode(relation) ?? (_subagents.Ahead(childRunId) is null ? SubagentPlacement.Sequential : SubagentPlacement.Parallel),
            instruction = "Der Hauptlauf pausiert für einen Prompt aus einer anderen Sitzung. Der Subagent ist noch nicht fertig. "
                + (waitOffered ? "Rufe subagent.wait mit derselben runId erneut auf." : "Rufe agent.run mit unverändertem agent und task erneut auf; er arbeitet dann weiter."),
        }, MissumAiProtocol.CreateJsonOptions()), []);
    }

    private async Task<AgentToolExecutionResult> WaitForSubagentAsync(string parentRunId, string childRunId, CancellationToken cancellationToken,
        bool waitOffered = true)
    {
        var request = await _repository.GetRequestAsync(childRunId, cancellationToken).ConfigureAwait(false);
        if (request?.Subagent is not { } relation)
            return SubagentFailure("subagent.invalid_owner", "Dieser Subagent gehört nicht zum aufrufenden Hauptagenten.");
        if (relation.ParentRunId != parentRunId)
        {
            var prior = await _repository.GetAuthorizedSubagentContinuationAsync(parentRunId, childRunId, cancellationToken).ConfigureAwait(false);
            if (prior is null) return SubagentFailure("subagent.invalid_owner", "Dieser Subagent gehört nicht zum aufrufenden Hauptagenten.");
            if (prior.Value.Snapshot.State is RunState.Queued or RunState.Running or RunState.WaitingForClient)
                return SubagentFailure("subagent.source_still_running", "Der vorherige Subagent ist noch aktiv. Starte keinen zweiten Versuch derselben Teilaufgabe; warte auf den tatsächlichen Endzustand.");
            if (prior.Value.Snapshot.State != RunState.Completed)
                return SubagentFailure("subagent.continuation_required", "Der frühere Subagent ist "
                    + prior.Value.Snapshot.State + " und arbeitet nicht mehr. Nutze subagent.spawn mit unverändertem task und resumeRunId=" + childRunId + ".");
        }
        else if (!await AwaitSubagentAsync(parentRunId, childRunId, request, cancellationToken).ConfigureAwait(false))
            return await SubagentStillRunningAsync(childRunId, request, waitOffered, cancellationToken).ConfigureAwait(false);
        return await ReadSubagentResultAsync(childRunId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The receipt of an ended child; the same for subagent.wait, a start that waited and the collection at the end.</summary>
    private async Task<AgentToolExecutionResult> ReadSubagentResultAsync(string childRunId, CancellationToken cancellationToken)
    {
        // Read again: the place of the child was decided after its request was created.
        var request = await _repository.GetRequestAsync(childRunId, cancellationToken).ConfigureAwait(false);
        var child = await _repository.GetAsync(childRunId, cancellationToken).ConfigureAwait(false);
        if (child is null || request?.Subagent is not { } relation)
            throw new InvalidOperationException("Der Subagentenlauf fehlt.");
        if (IsImageAgent(relation))
            return await ReadImageAgentResultAsync(child, relation, cancellationToken).ConfigureAwait(false);
        if (InlineAgentCatalog.Find(relation.Specialization) is { } inlineAgent)
            return await ReadInlineAgentResultAsync(child, relation, inlineAgent, cancellationToken).ConfigureAwait(false);
        var text = CodingTextReconciler.Project(await _repository.GetVisibleTextEventsAsync(childRunId, cancellationToken: cancellationToken).ConfigureAwait(false));
        var events = await _repository.GetEventsAfterAsync(childRunId, 0, cancellationToken).ConfigureAwait(false);
        var completionEvidence = child.State == RunState.Completed
            ? await ReadSubagentCompletionEvidenceAsync(childRunId, events, cancellationToken).ConfigureAwait(false) : [];
        var artifactIds = events.Where(static item => item.Type == RunEventTypes.ArtifactCreated)
            .Select(static item => item.Data.TryGetProperty("artifactId", out var id) ? id.GetString() : null)
            .Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        return new(JsonSerializer.SerializeToElement(new
        {
            status = child.State == RunState.Completed ? "completed" : "failed",
            runId = childRunId, agentId = relation.AgentId, task = relation.AssignedTask,
            agent = relation.Specialization ?? InlineAgents.General, access = ReportedAccess(relation), mode = SubagentMode(relation),
            result = text, artifactIds, completionEvidence, errorCode = child.ErrorCode,
            state = child.State.ToString().ToLowerInvariant(),
            scientificOutcome = ScienceSkill.Enabled(request)
                ? events.LastOrDefault(item => item.Type == RunEventTypes.RunCompleted)?.Data.Deserialize<RunCompletedEvent>(MissumAiProtocol.CreateJsonOptions())?.ScientificOutcome : null,
            isRunning = false,
            instruction = child.State == RunState.Completed
                ? ScienceSkill.Enabled(request)
                    ? "Der Teilauftrag ist technisch beendet. Übernimm seine tatsächlichen Belege ohne unnötige Wiederholung, prüfe die fachliche Zuordnung und beachte scientificOutcome sowie offene Punkte. Prüfbefunde bewertest du kritisch, bevor du sie umsetzt. Ein technischer Abschluss beweist keine fachliche Vollständigkeit."
                    : SubagentAgentPolicy.ResultInstruction(relation.Access)
                : child.ErrorCode == SubagentModelSwitchCode ? SubagentModelSwitchInstruction
                : child.ErrorCode == SubagentStoppedByUserCode ? SubagentStoppedByUserInstruction
                : "Die Teilaufgabe ist abgebrochen und arbeitet nicht mehr. Bewahre belegte Teilergebnisse und setze nur offene Arbeit mit subagent.spawn/resumeRunId fort.",
        }, MissumAiProtocol.CreateJsonOptions()), [], Succeeded: child.State == RunState.Completed,
            ErrorCode: child.State == RunState.Completed ? null : child.ErrorCode ?? "subagent.failed");
    }

    private async Task<List<LmChatMessage>> ReadSubagentCompletionEvidenceAsync(string childRunId,
        IReadOnlyList<RunEvent> events, CancellationToken cancellationToken)
    {
        var evidence = new List<LmChatMessage>();
        var serverCalls = new Dictionary<string, (string Tool, JsonElement Arguments)>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            if (item.RunId != childRunId) continue;
            if (item.Type == RunEventTypes.ClientToolProposed)
            {
                var proposal = item.Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions());
                if (proposal is null || proposal.RunId != childRunId || !IsSubagentEvidenceTool(proposal.Name)) continue;
                var result = await _repository.GetClientToolResultAsync(proposal.ProposalId, cancellationToken).ConfigureAwait(false);
                if (result is not null)
                    Add(proposal.Name, proposal.Arguments, SerializeClientToolResult(result), item.Id);
            }
            else if (item.Type == RunEventTypes.ServerToolStarted
                && item.Data.TryGetProperty("tool", out var startedTool)
                && startedTool.GetString() is { } tool && IsSubagentEvidenceTool(tool)
                && item.Data.TryGetProperty("toolCallId", out var startedId) && startedId.GetString() is { } operationId
                && item.Data.TryGetProperty("arguments", out var arguments))
                serverCalls[operationId] = (tool, arguments.Clone());
            else if (item.Type == RunEventTypes.ServerToolCompleted
                && item.Data.TryGetProperty("toolCallId", out var completedId) && completedId.GetString() is { } completedOperation
                && serverCalls.Remove(completedOperation, out var call)
                && item.Data.TryGetProperty("result", out var result))
                Add(call.Tool, call.Arguments, JsonSerializer.Serialize(new
                {
                    status = item.Data.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True ? "completed" : "failed",
                    result,
                }, MissumAiProtocol.CreateJsonOptions()), item.Id);
        }
        return evidence;

        void Add(string tool, JsonElement arguments, string receipt, long eventId)
        {
            var id = "subagent-evidence-" + childRunId + "-" + eventId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            evidence.Add(new("assistant", ToolCalls: [new(id, tool, arguments.Clone())]));
            evidence.Add(new("tool", receipt, ToolCallId: id));
        }
    }

    /// <summary>
    /// The results the main agent has not taken over yet. When a prompt of another session comes first, children that
    /// still work are listed as running: waiting on would keep the run queue from the prompt they are paused for.
    /// </summary>
    private async Task<IReadOnlyList<JsonElement>> CollectOutstandingSubagentResultsAsync(string parentRunId, bool waitOffered,
        CancellationToken cancellationToken)
    {
        var children = await _repository.GetSubagentRunsAsync(parentRunId, cancellationToken: cancellationToken).ConfigureAwait(false);
        var results = new List<JsonElement>();
        foreach (var (child, _) in children)
            // A gateway that stopped right after saving a receipt did not note its delivery; that is made up for here.
            if (!await _repository.HasConsumedSubagentResultAsync(parentRunId, child.RunId, cancellationToken).ConfigureAwait(false)
                && !await _repository.TryConsumeSubagentResultAsync(parentRunId, child.RunId, cancellationToken).ConfigureAwait(false))
                results.Add((await WaitForSubagentAsync(parentRunId, child.RunId, cancellationToken, waitOffered).ConfigureAwait(false)).Result);
        return results;
    }

    private static bool IsRunningSubagentReceipt(JsonElement result) => result.ValueKind == JsonValueKind.Object
        && result.TryGetProperty("isRunning", out var running) && running.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Children that have not started yet would begin with a model the session has just left. The decision is atomic
    /// with the start of a child: one that already works is awaited instead.
    /// </summary>
    private async Task CancelUnstartedSubagentsAsync(string parentRunId, CancellationToken cancellationToken)
    {
        foreach (var (child, request) in await _repository.GetSubagentRunsAsync(parentRunId, activeOnly: true, cancellationToken).ConfigureAwait(false))
        {
            if (request.Subagent!.RuntimeInstanceId is not null || !_subagents.TryAbandon(child.RunId)) continue;
            try { _ = await _repository.CancelAsync(child.RunId, SubagentModelSwitchCode, "modelSwitch", CancellationToken.None).ConfigureAwait(false); }
            finally { _ = Cancel(child.RunId); }
        }
    }

    private async Task MarkSubagentResultsConsumedAsync(string parentRunId, IReadOnlyList<JsonElement> results,
        CancellationToken cancellationToken)
    {
        foreach (var result in results)
            if (!IsRunningSubagentReceipt(result) && result.TryGetProperty("runId", out var childId) && childId.GetString() is { } childRunId)
                _ = await _repository.TryConsumeSubagentResultAsync(parentRunId, childRunId, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsSubagentEvidenceTool(string name) => name != CodingWorkingStateTools.PlanTool
        && !SubagentToolNames.All.Contains(name, StringComparer.Ordinal);

    internal static bool AppendSubagentResultAcceptanceInstruction(List<LmChatMessage> messages, JsonElement result,
        RunRequest? request = null)
    {
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String
            || status.GetString() != "completed"
            || !result.TryGetProperty("runId", out var id) || id.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(id.GetString())) return false;
        // An agent with its own tools reports what it did; how to use that report is part of its receipt.
        if (result.TryGetProperty("agent", out var agent) && agent.ValueKind == JsonValueKind.String
            && (agent.GetString() == ImageAgentName || InlineAgentCatalog.Find(agent.GetString()) is not null)) return false;
        var marker = "[MISSUM_SUBAGENT_RESULT_ACCEPTED:" + id.GetString() + "]\n";
        // Append after the authentic receipt, never rewrite the evaluated
        // system prefix. Persisted identity prevents reinjection on restart
        // or a repeated wait without marking its result consumed a second time.
        if (messages.Any(message => message.Role == "system"
            && message.Content?.StartsWith(marker, StringComparison.Ordinal) == true)) return false;
        var compact = messages.FirstOrDefault()?.Role == "system"
            && messages[0].Content?.StartsWith(CompactAgentContextPolicy.Marker, StringComparison.Ordinal) == true;
        messages.Add(new LmChatMessage("system", marker + SubagentAgentPolicy.Acceptance(
            result.TryGetProperty("access", out var access) && access.ValueKind == JsonValueKind.String ? access.GetString() : null,
            science: request is not null && ScienceSkill.Enabled(request), compactProfile: compact,
            planMode: request?.ConversationProfile == ConversationProfile.PlanMode)));
        return true;
    }
}
