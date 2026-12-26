using System.Collections.Concurrent;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// A prompt of another session takes precedence over the running AI run. The gateway lets the run finish what the
/// model is writing and suspends it before its next model round (at once while the model has not started writing);
/// its tools keep running. Only when the gateway reports the pause does the reader let go, so the new prompt runs
/// next. The paused run continues from its checkpoint once the run queue is empty again.
/// </summary>
public sealed partial class MissumAiAssistantService
{
    internal const string PausedState = "paused";
    // Local run id -> session id of the runs paused for another session (state "paused" in the local run record).
    private readonly ConcurrentDictionary<Guid, Guid> _pausedRuns = new();
    private int _pauseActiveRequested;
    // The server run the pause was last sent for: repeated requests while the run finishes its round send nothing.
    private string? _pauseSentFor;

    /// <summary>Sessions whose run is paused for a prompt of another session.</summary>
    public IReadOnlyCollection<Guid> PausedSessionIds => _pausedRuns.Values.Distinct().ToArray();

    public bool HasPausedRuns => !_pausedRuns.IsEmpty;

    /// <summary>
    /// Pauses the active run when it belongs to another session than <paramref name="sessionId"/>. A run without its
    /// server identity yet is paused as soon as the gateway accepts it. Returns whether a run is being paused.
    /// </summary>
    public async Task<bool> RequestPauseForAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        string? serverRunId;
        lock (_activeRunLock)
        {
            if (ActiveSessionId is not { } active || active == sessionId || _activeRunCompletion is null) return false;
            // Transcription and dictation run locally; they have no model round to pause.
            if (_activeRunAction is PromptTriggerAction.Transcription or PromptTriggerAction.VoiceInput) return false;
            Interlocked.Exchange(ref _pauseActiveRequested, 1);
            serverRunId = _activeServerRunId;
        }
        if (serverRunId is not null && !string.Equals(Volatile.Read(ref _pauseSentFor), serverRunId, StringComparison.Ordinal))
            await SendPauseAsync(serverRunId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task SendPauseAsync(string serverRunId, CancellationToken cancellationToken)
    {
        try
        {
            Volatile.Write(ref _pauseSentFor, serverRunId);
            using var client = await connection.CreateClientAsync(cancellationToken).ConfigureAwait(false);
            _ = await client.PauseRunAsync(serverRunId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // Without the pause the new prompt simply waits for this run, as before.
            RunDiagnostic(logger, serverRunId, "pause request failed", exception);
        }
    }

    /// <summary>Stop in the session of a paused run: the run ends without continuing.</summary>
    public async Task<bool> CancelPausedAsync(Guid sessionId, Func<MissumAiAssistantUpdate, Task> update,
        CancellationToken cancellationToken = default)
    {
        var paused = _pausedRuns.Where(entry => entry.Value == sessionId).Select(static entry => entry.Key).ToArray();
        foreach (var id in paused)
        {
            if (await runs.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { } run)
            {
                _pausedRuns.TryRemove(id, out _);
                continue;
            }
            if (!string.IsNullOrWhiteSpace(run.ServerRunId))
                _ = await CancelPersistedServerRunsAsync([run.ServerRunId], cancellationToken: cancellationToken).ConfigureAwait(false);
            await runs.UpdateAsync(run.Id, run.ServerRunId, run.LastEventId, "cancelled", run.SelectedModel,
                "client.run_cancelled", CancellationToken.None).ConfigureAwait(false);
            _pausedRuns.TryRemove(id, out _);
            var message = await chats.GetMessageAsync(run.AssistantMessageId, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            var subagents = (message is null ? [] : SubagentChatState.Read([message], settings.DataDirectory)).Where(static child => child.IsRunning)
                .ToDictionary(static child => child.ReceiptId, StringComparer.Ordinal);
            // Computer-Use had stayed open for the continuation.
            toolBroker.EndComputerUse(sessionId, run.ServerRunId, subagents.Values.Select(static child => child.RunId));
            if (message is null) continue;
            foreach (var step in (message.ToolSteps ?? []).Where(static step => step.Status == "running"))
            {
                if (!subagents.TryGetValue(step.Id, out var child))
                {
                    await chats.SaveToolStepAsync(message.Id, CompleteOpenToolStep(step, "cancelled", null), CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                // A subagent ends with its run and says so in the chat, like in a run that is stopped while it works.
                var ended = child.EndWith("cancelled", DateTimeOffset.UtcNow) with { ProjectionRevision = child.ProjectionRevision + 1 };
                var at = ended.AssistantMessage.UpdatedAt;
                await chats.SaveToolStepAsync(message.Id, step with { Status = ended.Status, CompletedAt = at, UpdatedAt = NextToolStepUpdate(step),
                    OutputJson = await ended.PersistAsync(settings.DataDirectory).ConfigureAwait(false) }, CancellationToken.None).ConfigureAwait(false);
                if (ended.CompletionReceipt(message.Content.Length, at) is { } end)
                    await chats.SaveToolStepAsync(message.Id, end, CancellationToken.None).ConfigureAwait(false);
            }
            await chats.UpdateMessageAsync(message.Id, message.Content, MessageStatus.Cancelled,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            var cancelled = await chats.GetMessageAsync(message.Id, cancellationToken: CancellationToken.None).ConfigureAwait(false) ?? message;
            await update(new(MissumAiAssistantUpdateKind.Cancelled, cancelled with { Status = MessageStatus.Cancelled },
                Status: "Abgebrochen")).ConfigureAwait(false);
        }
        return paused.Length > 0;
    }

    /// <summary>Paused runs of an earlier start of Missum (only coding runs survive a restart) continue later as well.</summary>
    private async Task LoadPausedRunsAsync(CancellationToken cancellationToken)
    {
        foreach (var run in await runs.ListPausedAsync(cancellationToken).ConfigureAwait(false))
            _pausedRuns[run.Id] = run.SessionId;
    }

    /// <summary>Ends a pause before the reader attaches again; a run that was never paused is not affected.</summary>
    private async Task ResumeServerRunAsync(MissumAiRunRecord run, CancellationToken cancellationToken)
    {
        _pausedRuns.TryRemove(run.Id, out _);
        if (string.IsNullOrWhiteSpace(run.ServerRunId)) return;
        try
        {
            using var client = await connection.CreateClientAsync(cancellationToken).ConfigureAwait(false);
            _ = await client.ResumeRunAsync(run.ServerRunId, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _pauseSentFor, null);
            // A prompt of another session that arrived while this run was continuing pauses it again.
            if (Volatile.Read(ref _pauseActiveRequested) != 0) await SendPauseAsync(run.ServerRunId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // An older gateway without pauses: the run was not paused there either.
            RunDiagnostic(logger, run.ServerRunId, "resume request failed", exception);
        }
    }
}
