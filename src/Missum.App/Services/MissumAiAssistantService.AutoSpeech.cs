using Missum.Core.Models;

namespace Missum.App.Services;

public sealed partial class MissumAiAssistantService
{
    private readonly object _automaticSpeechGate = new();
    private SpeechStreamingSession? _automaticSpeechSession;
    private Guid? _automaticSpeechRunId;
    private (ChatMessage Message, Guid? RunId)? _unspokenAutomaticSpeech;

    internal void ObserveAutomaticSpeech(MissumAiAssistantUpdate update,
        Func<MissumAiSpeechUpdate, Task> status,
        Func<SpeechPlaybackProgress, Task> progress)
    {
        if (Volatile.Read(ref _disposed) != 0 || update.Message.Role != ChatRole.Assistant) return;
        lock (_automaticSpeechGate)
        {
            var started = update.Kind == MissumAiAssistantUpdateKind.Started;
            var newRun = started && update.LocalRunId is not null && _automaticSpeechRunId != update.LocalRunId;
            var baseline = _unspokenAutomaticSpeech is { } pending && pending.Message.Id == update.Message.Id
                ? pending : ((ChatMessage Message, Guid? RunId)?)null;
            if (_automaticSpeechSession is { } existing && existing.MessageId == update.Message.Id && !newRun && baseline is null)
            {
                // The preference applies to new automatic queues. A footer Stop
                // remains effective for this message, including replayed events.
                existing.Observe(update);
                return;
            }

            var finished = update.Kind is MissumAiAssistantUpdateKind.Completed
                or MissumAiAssistantUpdateKind.Cancelled or MissumAiAssistantUpdateKind.Failed;
            // Run execution uses submitted preferences. Read-aloud is a live
            // desktop preference and may be enabled while this message streams.
            if (!settings.Current.IsAutomaticSpeechEnabled)
            {
                _unspokenAutomaticSpeech = finished ? null
                    : (update.Message, update.LocalRunId ?? (started ? null : baseline?.RunId));
                return;
            }
            if (finished) _unspokenAutomaticSpeech = null;
            var initialMessage = started ? update.Message : baseline?.Message;
            if (initialMessage is null || (!started
                && (update.Kind is not (MissumAiAssistantUpdateKind.Delta or MissumAiAssistantUpdateKind.Completed)
                    || update.Message.Content == initialMessage.Content))) return;

            _unspokenAutomaticSpeech = null;
            _automaticSpeechSession?.Cancel();
            SpeechStreamingSession? session = null;
            session = new(initialMessage, async (chunk, token) =>
            {
                if (!IsCurrentAutomaticSpeech(session)) return;
                var messageId = update.Message.Id;
                await SpeakCoreAsync(update.Message.SessionId, chunk.Text, messageId,
                    speech =>
                    {
                        if (!IsCurrentAutomaticSpeech(session) || session!.WasCancelled && speech.IsActive) return Task.CompletedTask;
                        if (!speech.IsActive)
                        {
                            if (speech.Status == "Abgebrochen") session!.Cancel();
                            // The queue owns completion and stop state across all chunks.
                            return speech.Error is null && !session!.WasCancelled
                                ? status(AutomaticSpeechStatus(session, new(true, "Antwort wird fortlaufend vorgelesen", "Warte auf weiteren Antworttext.")))
                                : Task.CompletedTask;
                        }
                        return status(AutomaticSpeechStatus(session!, speech));
                    },
                    playback => IsCurrentAutomaticSpeech(session) ? progress(playback with
                    {
                        ControlMessageId = session!.MessageId,
                        ControlPlaybackId = session.PlaybackId,
                        OwnerClientId = "desktop",
                        SourceStepId = chunk.SourceStepId,
                    }) : Task.CompletedTask,
                    null, null,
                    new(chunk.Text, "AI-Antwort (live)", null, messageId, update.Message.ContentProfile,
                        chunk.SourceOffset, chunk.SourceMarkdown), token).ConfigureAwait(false);
            }, microphone.WaitForSpeechResumeAsync, microphone.BeginSpeechSession(resetPause: true),
                CancellationToken.None);
            _automaticSpeechSession = session;
            _automaticSpeechRunId = update.LocalRunId ?? (started ? null : baseline?.RunId);
            _ = PublishAutomaticSpeechStartAsync(session, status);
            _ = ObserveAutomaticSpeechCompletionAsync(session, status);
            session.Observe(update);
        }
    }

    private bool IsCurrentAutomaticSpeech(SpeechStreamingSession? session)
    {
        lock (_automaticSpeechGate) return session is not null && ReferenceEquals(_automaticSpeechSession, session);
    }

    private async Task ObserveAutomaticSpeechCompletionAsync(SpeechStreamingSession session, Func<MissumAiSpeechUpdate, Task> status)
    {
        await session.Completion.ConfigureAwait(false);
        if (!IsCurrentAutomaticSpeech(session)) return;
        try
        {
            await status(AutomaticSpeechStatus(session, new(false, session.Failure is not null ? "Vorlesen fehlgeschlagen"
                : session.WasCancelled ? "Abgebrochen" : "Abgeschlossen", Error: session.Failure?.Message))).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The WebView may have been detached while audio was finishing.
            RunDiagnostic(logger, session.MessageId.ToString("D"), "automatic-speech-status-detached", exception);
        }
    }

    private void CancelAutomaticSpeech()
    {
        lock (_automaticSpeechGate) _automaticSpeechSession?.Cancel();
    }

    /// <summary>
    /// A run is continued: the queue of the answer so far ends, and the Started update that follows begins a new one
    /// that reads only what is written from now on. Without forgetting the ended queue, a continuation that keeps
    /// its run id (a reattached server run) was taken for a replayed event of the same queue and stayed silent.
    /// </summary>
    internal void RestartAutomaticSpeech()
    {
        lock (_automaticSpeechGate)
        {
            _automaticSpeechSession?.Cancel();
            _automaticSpeechSession = null;
            _automaticSpeechRunId = null;
        }
    }

    private static MissumAiSpeechUpdate AutomaticSpeechStatus(SpeechStreamingSession session, MissumAiSpeechUpdate status)
        => status with { SessionId = session.SessionId, SourceMessageId = session.MessageId,
            PlaybackId = session.PlaybackId, IsAutomatic = true };

    private async Task PublishAutomaticSpeechStartAsync(SpeechStreamingSession session, Func<MissumAiSpeechUpdate, Task> status)
    {
        try
        {
            if (IsCurrentAutomaticSpeech(session) && !session.WasCancelled)
                await status(AutomaticSpeechStatus(session, new(true, "Antwort wird fortlaufend vorgelesen", "Warte auf Antworttext."))).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        { RunDiagnostic(logger, session.MessageId.ToString("D"), "automatic-speech-start-detached", exception); }
    }
}
