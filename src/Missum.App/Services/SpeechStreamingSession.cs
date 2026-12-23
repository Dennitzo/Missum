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
    // The last sentence has no following character that ends it. These limits read it anyway when no event says
    // that the text is over. In real runs a "." inside a sentence was continued after 0.27 s at the latest, while
    // text in general paused for up to 9 s.
    internal static readonly TimeSpan SentenceIdle = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan BlockIdle = TimeSpan.FromSeconds(10);
    private readonly Timer _idle;
    private bool _idleSentenceTaken;
    private string _observedContent;
    // Only the answer (and completed narration) is read aloud; reasoning steps are never spoken.
    private readonly HashSet<string> _spokenNarrations = new(StringComparer.Ordinal);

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
        _observedContent = initialMessage.Content;
        _idle = new(static state => ((SpeechStreamingSession)state!).ReadIdleText(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        foreach (var step in initialMessage.ToolSteps ?? [])
            if (step.Tool == "assistant.narration") _spokenNarrations.Add(step.Id);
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
        // The displayed text is over although its tool starts later: writing the arguments of a call can take minutes.
        var textEnded = EndsText(update);
        if (update.Kind is not (MissumAiAssistantUpdateKind.Delta or MissumAiAssistantUpdateKind.Completed) && !flushSentence && !textEnded) return;
        // A sentence boundary is not a completed narration block. The next
        // main-agent tool status (or run completion) seals the preceding text.
        if (WaitForActionBoundary && update.Kind == MissumAiAssistantUpdateKind.Delta) return;
        lock (_gate)
        {
            if (_finished || _token.IsCancellationRequested) return;
            foreach (var step in update.Message.ToolSteps ?? [])
            {
                if (step.Tool != "assistant.narration" || step.Status != "completed" || !_spokenNarrations.Add(step.Id)) continue;
                foreach (var chunk in new SpeechStreamingTextBuffer().Take(step.Detail ?? "", complete: true))
                    _queue.Writer.TryWrite(chunk with { SourceStepId = step.Id });
            }
            var complete = update.Kind == MissumAiAssistantUpdateKind.Completed;
            var chunks = _buffer.Take(update.Message.Content, complete, flushSentence || textEnded,
                flushBlock: textEnded || WaitForActionBoundary && flushSentence);
            if (WaitForActionBoundary && chunks.Count > 0)
            {
                var block = string.Join(" ", chunks.Select(static chunk => chunk.Text.Trim()));
                var start = chunks[0].SourceOffset;
                var end = chunks[^1].SourceOffset + chunks[^1].SourceMarkdown.Length;
                _queue.Writer.TryWrite(new(block, start, update.Message.Content[start..end]));
            }
            else foreach (var chunk in chunks) _queue.Writer.TryWrite(chunk);
            if (complete)
            {
                _finished = true;
                _queue.Writer.TryComplete();
            }
            else if (!WaitForActionBoundary && _observedContent != update.Message.Content)
            {
                _observedContent = update.Message.Content;
                _idleSentenceTaken = false;
                _idle.Change(_buffer.HasWaitingText ? SentenceIdle : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>The model writes a tool call, or thinks again behind the text it has written.</summary>
    private static bool EndsText(MissumAiAssistantUpdate update) => update.Kind == MissumAiAssistantUpdateKind.Status
        && (update.GenerationState is "toolCallGeneration" or "toolSelected"
            || update.ToolStep is { AgentId: null, Tool: MissumAiAssistantService.ReasoningStepTool, Status: "running" } reasoning
                && reasoning.ContentOffset is > 0 and var offset && offset == update.Message.Content.Length);

    private void ReadIdleText()
    {
        lock (_gate)
        {
            if (_finished || _token.IsCancellationRequested) return;
            foreach (var chunk in _buffer.TakeWaiting(flushBlock: _idleSentenceTaken)) _queue.Writer.TryWrite(chunk);
            if (_idleSentenceTaken || !_buffer.HasWaitingText) return;
            _idleSentenceTaken = true;
            _idle.Change(BlockIdle - SentenceIdle, Timeout.InfiniteTimeSpan);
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
            _idle.Dispose();
            _cancellation.Dispose();
        }
    }

    public void Dispose() => Cancel();
}
