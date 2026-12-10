using System.Threading.Channels;
using Missum.Core.Models;

namespace Missum.App.Services;

internal sealed class SpeechStreamingSession : IDisposable
{
    private readonly object _gate = new();
    private readonly SpeechStreamingTextBuffer _buffer;
    private readonly Channel<SpeechStreamingChunk> _queue = Channel.CreateUnbounded<SpeechStreamingChunk>(new UnboundedChannelOptions
    {
        SingleReader = true,
        AllowSynchronousContinuations = false,
    });
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationToken _token;
    private bool _finished;
    private readonly HashSet<string> _spokenNarrations = new(StringComparer.Ordinal);
    // "Denkprozess anzeigen": reasoning text read like the answer, per reasoning step (one per model round).
    private readonly Dictionary<string, SpeechStreamingTextBuffer> _reasoning = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _reasoningBaseline = new(StringComparer.Ordinal);

    public SpeechStreamingSession(ChatMessage initialMessage, Func<SpeechStreamingChunk, CancellationToken, Task> play,
        CancellationToken cancellationToken = default)
        : this(initialMessage, play, null, null, cancellationToken) { }

    public SpeechStreamingSession(ChatMessage initialMessage, Func<SpeechStreamingChunk, CancellationToken, Task> play,
        Func<CancellationToken, Task>? waitForResume, IDisposable? playbackLifetime = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(initialMessage);
        ArgumentNullException.ThrowIfNull(play);
        MessageId = initialMessage.Id;
        SessionId = initialMessage.SessionId;
        _buffer = new(initialMessage.Content);
        foreach (var step in initialMessage.ToolSteps ?? [])
        {
            if (step.Tool == "assistant.narration") _spokenNarrations.Add(step.Id);
            if (step.Tool == MissumAiAssistantService.ReasoningStepTool) _reasoningBaseline[step.Id] = step.Detail ?? "";
        }
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _token = _cancellation.Token;
        Completion = PlayQueuedAsync(play, waitForResume, playbackLifetime);
    }

    public Guid MessageId { get; }
    public Guid PlaybackId { get; } = Guid.NewGuid();
    public Guid SessionId { get; }
    public Task Completion { get; }
    public Exception? Failure { get; private set; }
    public bool HasPlayed { get; private set; }
    public bool WasCancelled => _token.IsCancellationRequested;
    public bool WaitForActionBoundary { get; init; }

    /// <summary>"Denkprozess anzeigen": the visible reasoning text is read as it streams, before the answer it leads to.</summary>
    public bool ReadsReasoning { get; init; }

    public void Observe(MissumAiAssistantUpdate update)
    {
        if (update.Message.Id != MessageId || update.Message.SessionId != SessionId) return;
        if (update.Kind is MissumAiAssistantUpdateKind.Cancelled or MissumAiAssistantUpdateKind.Failed)
        {
            Cancel();
            return;
        }
        var flushSentence = update.Kind == MissumAiAssistantUpdateKind.Status
            && update.ToolStep is { AgentId: null, Tool: not MissumAiAssistantService.ReasoningStepTool };
        var reasoningUpdate = ReadsReasoning && update.Kind == MissumAiAssistantUpdateKind.Status
            && update.ToolStep is { AgentId: null, Tool: MissumAiAssistantService.ReasoningStepTool };
        if (update.Kind is not (MissumAiAssistantUpdateKind.Delta or MissumAiAssistantUpdateKind.Completed) && !flushSentence && !reasoningUpdate) return;
        // A sentence boundary is not a completed narration block. The next
        // main-agent tool status (or run completion) seals the preceding text.
        if (WaitForActionBoundary && update.Kind == MissumAiAssistantUpdateKind.Delta) return;
        lock (_gate)
        {
            if (_finished || _token.IsCancellationRequested) return;
            if (ReadsReasoning) QueueReasoning(update);
            if (reasoningUpdate) return;
            foreach (var step in update.Message.ToolSteps ?? [])
            {
                if (step.Tool != "assistant.narration" || step.Status != "completed" || !_spokenNarrations.Add(step.Id)) continue;
                foreach (var chunk in new SpeechStreamingTextBuffer().Take(step.Detail ?? "", complete: true))
                    _queue.Writer.TryWrite(chunk with { SourceStepId = step.Id });
            }
            var complete = update.Kind == MissumAiAssistantUpdateKind.Completed;
            var chunks = _buffer.Take(update.Message.Content, complete, flushSentence,
                flushBlock: WaitForActionBoundary && flushSentence);
            if (WaitForActionBoundary && chunks.Count > 0)
            {
                var block = string.Join(" ", chunks.Select(static chunk => chunk.Text.Trim()));
                var start = chunks[0].SourceOffset;
                var end = chunks[^1].SourceOffset + chunks[^1].SourceMarkdown.Length;
                _queue.Writer.TryWrite(new(block, start, update.Message.Content[start..end]));
            }
            else foreach (var chunk in chunks) _queue.Writer.TryWrite(chunk);
            if (_buffer.HasConflictingRevision)
            {
                Cancel();
                return;
            }
            if (complete)
            {
                _finished = true;
                _queue.Writer.TryComplete();
            }
        }
    }

    private void QueueReasoning(MissumAiAssistantUpdate update)
    {
        foreach (var step in update.Message.ToolSteps ?? [])
        {
            if (step.Tool != MissumAiAssistantService.ReasoningStepTool || step.AgentId is not null) continue;
            if (!_reasoning.TryGetValue(step.Id, out var buffer))
                _reasoning[step.Id] = buffer = new(_reasoningBaseline.GetValueOrDefault(step.Id, ""));
            var detail = step.Detail ?? "";
            var complete = step.Status == "completed" || update.Kind == MissumAiAssistantUpdateKind.Completed;
            var chunks = buffer.Take(detail, complete);
            if (buffer.HasConflictingRevision)
            {
                // A retried round replaced its reasoning: read only what follows the new text from here on.
                _reasoning[step.Id] = new(detail);
                continue;
            }
            foreach (var chunk in chunks) _queue.Writer.TryWrite(chunk with { SourceStepId = step.Id });
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _finished = true;
            try { _cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            _queue.Writer.TryComplete();
        }
    }

    private async Task PlayQueuedAsync(Func<SpeechStreamingChunk, CancellationToken, Task> play,
        Func<CancellationToken, Task>? waitForResume, IDisposable? playbackLifetime)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_token).ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var chunk))
                {
                    _token.ThrowIfCancellationRequested();
                    if (waitForResume is not null) await waitForResume(_token).ConfigureAwait(false);
                    _token.ThrowIfCancellationRequested();
                    HasPlayed = true;
                    await play(chunk, _token).ConfigureAwait(false);
                    _token.ThrowIfCancellationRequested();
                }
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Failure = exception;
            Cancel();
        }
        finally
        {
            playbackLifetime?.Dispose();
            _cancellation.Dispose();
        }
    }

    public void Dispose() => Cancel();
}
