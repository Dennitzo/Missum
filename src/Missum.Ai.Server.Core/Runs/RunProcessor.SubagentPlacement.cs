using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    // Room for the copy can appear while a child waits for its main agent.
    private static readonly TimeSpan SubagentPlacementRecheck = TimeSpan.FromSeconds(5);
    private const string GpuBusyWithImage = "subagent.gpu_busy_image";
    private const int MaximumSubagentPlacementChanges = 3;
    private const int MaximumSubagentStatusRetries = 3;

    /// <summary>
    /// Finds the place of a child before it uses the model and returns the request with that place: the copy of the main
    /// model on GPU 1 in the order of the starts, otherwise the main instance while the main agent waits. The first
    /// child in the line loads the copy. Missing memory never refuses a child. Waiting holds neither a GPU lease nor,
    /// while paused or without the copy, the slot of the copy (see <see cref="SubagentCoordinator"/>).
    /// <para>
    /// The rounds of a sequential child need no reserved GPU lane: its main run occupies the serial run queue while it
    /// waits, and a sequential child of any other main run works only while that main run occupies the same queue. So no
    /// second conversation alternates with it on the main instance.
    /// </para>
    /// </summary>
    private async Task<RunRequest> PlaceSubagentAsync(string runId, RunRequest request, ModelSelection selection, int contextLength,
        IReadOnlyList<LmChatMessage> messages, IReadOnlyList<LmToolDefinition> tools, CancellationToken cancellationToken)
    {
        var prepare = false;
        var ownerRestored = false;
        var changes = 0;
        var unreachable = 0;
        var toldWaiting = false;
        while (!_subagents.IsPlaced(runId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _repository.IsPauseRequestedAsync(runId, cancellationToken).ConfigureAwait(false))
            {
                _subagents.Leave(runId);
                await _repository.WaitWhilePausedAsync(runId, cancellationToken).ConfigureAwait(false);
            }
            var availability = await _modelRuntime.GetSubagentAvailabilityAsync(selection.ModelId, contextLength, cancellationToken).ConfigureAwait(false);
            if (availability.Reason != "subagent.runtime_control_unavailable") unreachable = 0;
            else if (unreachable++ < MaximumSubagentStatusRetries)
            {
                // No answer says nothing about the copy: one lost request must neither cost the place in the line nor
                // move the child to the main instance.
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                continue;
            }
            // One subagent after the other: while an image is drawn on GPU 1 a child keeps its place in the line
            // instead of moving to the main instance. The drawing of a stopped order ends a moment after its run.
            if (availability.Reason == GpuBusyWithImage)
            {
                _ = _subagents.Enter(runId);
                await TellWaitingAsync().ConfigureAwait(false);
                _ = await RunUnlessPausedAsync(runId, token => WaitForRecheckAsync(limited => _subagents.OwnsSlot(runId)
                    ? Task.Delay(500, limited) : _subagents.WaitForSlotAsync(runId, limited), token), cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (availability.IsParallelAdmitted)
            {
                if (!_subagents.OwnsSlot(runId))
                {
                    if (_subagents.Enter(runId) > 0) await TellWaitingAsync().ConfigureAwait(false);
                    // The line can take long, and an owner that waits for its client does not notice that the copy is
                    // gone; ask again from time to time. The place in the line stays.
                    _ = await RunUnlessPausedAsync(runId, token => WaitForRecheckAsync(limited => _subagents.WaitForSlotAsync(runId, limited), token),
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }
            else
            {
                _subagents.Leave(runId);
                if (!_subagents.IsAwaited(runId))
                {
                    await TellWaitingAsync().ConfigureAwait(false);
                    await WaitForRecheckAsync(limited => _subagents.WaitUntilAwaitedAsync(runId, limited), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (availability.Reason == "subagent.primary_not_loaded" && !ownerRestored)
                {
                    // After a native restart the waiting main agent has not loaded its model again yet. This restores
                    // that model for the main run; the copy may come with it.
                    ownerRestored = true;
                    await using var warmup = await _scheduler.AcquireAsync("subagent-owner-recovery", request.Subagent!.ParentRunId,
                        GpuLeaseMode.Shared, cancellationToken).ConfigureAwait(false);
                    try { _ = await _workers.PrepareLmModelWithStatusAsync(selection.ModelId, contextLength, null, cancellationToken).ConfigureAwait(false); }
                    catch (HttpRequestException exception) { throw new ModelProviderRequestException("model_loading", 1, exception); }
                    continue;
                }
            }
            // Given up for a model switch; the cancellation of this runner follows at once.
            if (!_subagents.TryStart(runId)) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);

            var parallel = availability.IsParallelAdmitted;
            // The preparation loads the copy on GPU 1 when it is not there yet.
            prepare |= parallel && !availability.Resident;
            var relation = request.Subagent! with
            {
                RuntimeInstanceId = parallel ? availability.InstanceId : availability.ModelId,
                GpuIndex = parallel ? 1 : 0,
                Placement = parallel ? SubagentPlacement.Parallel : SubagentPlacement.Sequential,
            };
            if (relation != request.Subagent || toldWaiting)
            {
                // On the same instance the first turn restores the child's snapshot by itself.
                prepare |= relation.RuntimeInstanceId != request.Subagent!.RuntimeInstanceId;
                request = request with { Subagent = relation };
                toldWaiting = false;
                var snapshot = await _repository.GetAsync(runId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Der Subagentenlauf fehlt.");
                await _repository.SaveSubagentPlacementAsync(runId, relation, SubagentLifecycle(snapshot, request), cancellationToken).ConfigureAwait(false);
            }
            if (prepare)
            {
                try
                {
                    if (!await RunUnlessPausedAsync(runId, token => PrepareSubagentSessionAsync(runId, request, messages, tools, selection, contextLength, token),
                        cancellationToken).ConfigureAwait(false)) continue;
                }
                catch (SubagentPlacementChangedException) when (changes++ < MaximumSubagentPlacementChanges)
                {
                    _subagents.Leave(runId);
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                    && exception is HttpRequestException or InvalidOperationException or TimeoutException or JsonException)
                {
                    // The preparation only saves time. Without it the first turn reads the whole prompt.
                    _runtime.WriteLog("Warning", "subagent.preparation_failed",
                        $"Subagent {runId} beginnt ohne vorbereiteten Cache: {FormatExceptionDiagnostic(exception)}");
                    await _repository.AppendEventAsync(runId, "subagent.sessionPrepared", new
                    {
                        relation.ParentRunId, relation.RuntimeInstanceId, relation.GpuIndex, relation.Placement,
                        cacheStatus = "failed", detail = exception.Message,
                    }, cancellationToken).ConfigureAwait(false);
                }
                prepare = false;
            }
            _subagents.Place(runId, parallel);
        }
        return request;

        // A child that already had a place keeps it in its stored request; only the main run's stream learns that it
        // does not work there at the moment.
        async Task TellWaitingAsync()
        {
            if (toldWaiting || request.Subagent!.Placement is null) return;
            toldWaiting = true;
            var snapshot = await _repository.GetAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Der Subagentenlauf fehlt.");
            await _repository.SaveSubagentPlacementAsync(runId, request.Subagent!,
                SubagentLifecycle(snapshot, request) with { Mode = SubagentPlacement.Waiting }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Waits, but at most until the place of the child has to be checked again.</summary>
    private static async Task WaitForRecheckAsync(Func<CancellationToken, Task> wait, CancellationToken cancellationToken)
    {
        using var recheck = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        recheck.CancelAfter(SubagentPlacementRecheck);
        try { await wait(recheck.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    /// <summary>
    /// Gives up the place of a child that pauses for another session. Rounds whose save was deferred exist only in the
    /// slot of the copy, and the child may continue on another instance: save them first.
    /// </summary>
    private async Task LeaveForPauseAsync(string runId)
    {
        if (_subagents.WorksOnCopy(runId)) await FlushRunSessionCacheAsync(runId).ConfigureAwait(false);
        _subagents.Leave(runId);
    }

    /// <summary>Readies the child's own native session with exactly the content of its next model turn.</summary>
    private async Task PrepareSubagentSessionAsync(string runId, RunRequest request, IReadOnlyList<LmChatMessage> messages,
        IReadOnlyList<LmToolDefinition> tools, ModelSelection selection, int contextLength, CancellationToken cancellationToken)
    {
        var relation = request.Subagent!;
        var cacheKey = BuildRunSessionCacheKey(request, runId, selection.Role);
        SubagentRuntimePreparation prepared;
        await using (var lease = await _scheduler.AcquireAsync("subagent-prepare", runId, SubagentLeaseMode(relation), cancellationToken).ConfigureAwait(false))
            prepared = await _modelRuntime.PrepareSubagentAsync(new(selection.ModelId, relation.RuntimeInstanceId!, cacheKey, request.SessionId!,
                relation.ParentSessionId ?? relation.ParentRunId, messages, tools, selection.Role,
                _modelRuntime.ResolveReasoningEffort(selection.ModelId, selection.Role, request.ReasoningEffort), contextLength), cancellationToken).ConfigureAwait(false);
        await _repository.AppendEventAsync(runId, "subagent.sessionPrepared", new
        {
            relation.ParentRunId, childCacheKey = cacheKey, messageCount = messages.Count, toolCount = tools.Count, relation.Access,
            prepared.InstanceId, prepared.GpuIndex, prepared.Placement, prepared.CacheStatus, prepared.CachedTokens,
            prepared.PrefixStatus, prepared.PrefixTokens,
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs work that a pause for another session stops at once; false when it was stopped.</summary>
    private async Task<bool> RunUnlessPausedAsync(string runId, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = work(stop.Token);
        try { _ = await WaitUnlessPausedAsync(runId, running, cancellationToken).ConfigureAwait(false); }
        finally
        {
            // Never leave work behind that still holds a lease or a turn.
            await stop.CancelAsync().ConfigureAwait(false);
            await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        if (running.IsCanceled && !cancellationToken.IsCancellationRequested) return false;
        await running.ConfigureAwait(false);
        return true;
    }
}
