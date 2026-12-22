using System.Text.Json;
using Missum.App.Services;
using Missum.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private readonly Dictionary<string, MessageActionView> _messageActionViews = new(StringComparer.Ordinal);
    private CancellationTokenSource? _messageSpeechCancellation;
    private Task? _messageSpeechTask;
    private Guid? _messageSpeechSessionId, _messageSpeechMessageId;
    private Guid? _messageSpeechPlaybackId;
    private readonly HashSet<Guid> _stoppedMessageSpeechPlaybacks = [];
    private readonly Queue<Guid> _stoppedMessageSpeechPlaybackOrder = new();
    private string _messageSpeechStatus = "";
    private long _messageSpeechRequest;
    private bool _messageActionsSubscribed, _messageActionsDisposed, _messageSpeechActionBusy, _messageSpeechStopRequested;
    private bool _messageSpeechAutomatic;
    private Action<string>? _messageCopySmokeAdapter;
    private Func<string, string?, Task>? _messageSpeechSmokeAdapter;
    private MicrophoneSnapshot? _messageSpeechMicrophoneSmokeSnapshot;

    private StackPanel MessageActionsFor(string messageId, JsonElement message)
    {
        UpdateMessageActions(messageId, message);
        return _messageActionViews[messageId].Panel;
    }

    private MenuFlyout MessageContextMenuFor(string messageId, JsonElement message)
    {
        UpdateMessageActions(messageId, message);
        return _messageActionViews[messageId].Menu;
    }

    /// <summary>Keep controls current while the same message streams and audio changes independently.</summary>
    private void UpdateMessageActions(string messageId, JsonElement message)
    {
        if (!_messageActionsSubscribed && !_messageActionsDisposed)
        {
            _microphone.Changed += OnMessageSpeechMicrophoneChanged;
            _messageActionsSubscribed = true;
        }
        if (!_messageActionViews.TryGetValue(messageId, out var view))
            _messageActionViews[messageId] = view = CreateMessageActionView(messageId);
        view.SessionId = Guid.TryParse(S(message, "sessionId"), out var sessionId) ? sessionId : _session;
        view.IsAssistant = string.Equals(S(message, "role"), "assistant", StringComparison.OrdinalIgnoreCase);
        var content = MessageContent(message);
        view.Text = view.IsAssistant ? PlanReadableText(content) : content;
        view.IsPlanText = !ReferenceEquals(view.Text, content);
        var status = S(message, "status").ToLowerInvariant();
        view.IsStreaming = view.IsAssistant && status is "streaming" or "pending";
        view.CanRead = (view.IsAssistant || S(message, "role") == "user") && !string.IsNullOrWhiteSpace(view.Text)
            && (view.IsStreaming || status is "completed" or "cancelled" or "interrupted" or "failed");
        RefreshMessageActionView(view);
        RefreshContinuationStep(messageId, message);
    }

    private MessageActionView CreateMessageActionView(string messageId)
    {
        var view = new MessageActionView(messageId);
        view.Copy.Click += (_, _) => CopyMessageText(view);
        view.Read.Click += async (_, _) =>
        {
            if (IsMessageSpeechSource(view) && _speaking) await StopMessageSpeechAsync();
            else await StartMessageSpeechAsync(view);
        };
        view.Pause.Click += async (_, _) => { if (IsMessageSpeechSource(view)) await ToggleMessageSpeechPauseAsync(); };
        view.CopyMenu.Click += (_, _) => CopyMessageText(view);
        view.ReadMenu.Click += async (_, _) => await StartMessageSpeechAsync(view);
        view.PauseMenu.Click += async (_, _) => { if (IsMessageSpeechSource(view)) await ToggleMessageSpeechPauseAsync(); };
        view.StopMenu.Click += async (_, _) => { if (IsMessageSpeechSource(view)) await StopMessageSpeechAsync(); };
        view.Panel.Children.Add(view.Copy);
        view.Panel.Children.Add(view.Read);
        view.Panel.Children.Add(view.Pause);
        view.Panel.Children.Add(view.Status);
        view.Menu.Items.Add(view.CopyMenu);
        view.Menu.Items.Add(view.ReadMenu);
        view.Menu.Items.Add(view.PauseMenu);
        view.Menu.Items.Add(view.StopMenu);
        return view;
    }

    private MenuFlyout? CreateReadFromMenu(FrameworkElement target, Windows.Foundation.Point point)
    {
        for (DependencyObject? source = target; source is not null; source = VisualTreeHelper.GetParent(source))
        {
            if (source is not FrameworkElement { Tag: NativeSourceAnchor { Start: >= 0 } anchor }) continue;
            if (!DisplayMessages.TryGetValue(anchor.MessageId, out var original)
                || !_messageActionViews.TryGetValue(anchor.MessageId, out var action) || !action.CanRead) return null;
            var text = ContextSpeechSource(original, anchor.StepId);
            if (anchor.Start > text.Length || !text.AsSpan(anchor.Start).StartsWith(anchor.Source, StringComparison.Ordinal))
                return null;
            var localStart = source is NativeStreamingMarkdown markdown && markdown.TryGetSpeechSectionStart(target, out var sectionStart)
                ? sectionStart : 0;
            if (localStart < 0 || localStart >= anchor.Source.Length) return null;
            var offset = anchor.Start + localStart;
            if (text.AsSpan(offset).IsWhiteSpace()) return null;

            var start = new MessageSpeechStart(text, offset, anchor.StepId);
            var menu = new MenuFlyout();
            var read = new MenuFlyoutItem { Text = NativeText.Get("Ab hier vorlesen") };
            var owner = ConversationViewKey;
            read.Click += async (_, _) =>
            {
                if (ConversationViewKey != owner || !DisplayMessages.TryGetValue(anchor.MessageId, out var current)) return;
                var currentText = ContextSpeechSource(current, start.StepId);
                if (!currentText.StartsWith(start.Text, StringComparison.Ordinal))
                {
                    ShowMessageActionError("Die Nachricht wurde inzwischen geändert. Wähle die Vorlesestelle erneut aus.");
                    return;
                }
                await StartMessageSpeechAsync(action, start with { Text = currentText });
            };
            menu.Items.Add(read);
            // Copying a whole message from its context menu is offered for messages that are not long documents.
            if (DisplayMessages.TryGetValue(anchor.MessageId, out var copied) && PlanDisplayContent(copied).Length <= 8192)
            {
                read.Icon = new FontIcon { Glyph = "\uE767", Foreground = NativeIconPalette.BrushFor("speech") };
                var copy = new MenuFlyoutItem { Text = "Nachricht kopieren", Icon = new FontIcon { Glyph = "\uE8C8", Foreground = NativeIconPalette.BrushFor("link") } };
                copy.Click += (_, _) => CopyMessageText(action);
                menu.Items.Add(copy);
            }
            return menu;
        }
        return null;
    }

    private string ContextSpeechSource(JsonElement message, string? stepId)
    {
        if (stepId is null) return PlanDisplayContent(message);
        var step = MessageSteps(message).FirstOrDefault(step => S(step, "id") == stepId
            && (S(step, "tool") == "assistant.narration" || ShowsReasoning && S(step, "tool") == "assistant.reasoning"));
        return S(step, "detail", S(step, "explanation"));
    }

    /// <summary>"Denkprozess anzeigen": the reasoning blocks of a message, read before its answer by "Vorlesen".</summary>
    private List<(string StepId, string Text)>? VisibleReasoning(string messageId)
    {
        if (!ShowsReasoning || !DisplayMessages.TryGetValue(messageId, out var message)) return null;
        var parts = MessageSteps(message).Where(step => S(step, "tool") == "assistant.reasoning" && !string.IsNullOrWhiteSpace(S(step, "detail")))
            .Select(step => (S(step, "id"), S(step, "detail"))).ToList();
        return parts.Count > 0 ? parts : null;
    }

    private async void CopyMessageText(MessageActionView view)
    {
        try
        {
            if (_messageCopySmokeAdapter is { } copy && IsMessageFooterSmoke) copy(view.Text);
            else
            {
                if (!await NativeClipboard.WriteTextAsync(view.Text, _lifetime.Token))
                {
                    if (!_disposed) ShowMessageActionError(NativeClipboard.UnavailableMessage);
                    return;
                }
            }
            if (_disposed) return;
            var version = ++view.CopyVersion;
            if (view.Copy.Content is FontIcon icon)
            {
                icon.Glyph = "\uE73E";
                icon.Foreground = NativeIconPalette.BrushFor("add");
            }
            ToolTipService.SetToolTip(view.Copy, "Kopiert");
            AutomationProperties.SetName(view.Copy, "Kopiert");
            await Task.Delay(TimeSpan.FromSeconds(2), _lifetime.Token);
            if (version == view.CopyVersion && !_disposed)
            {
                if (view.Copy.Content is FontIcon restored)
                {
                    restored.Glyph = "\uE8C8";
                    restored.Foreground = NativeIconPalette.BrushFor("link");
                }
                ToolTipService.SetToolTip(view.Copy, "Nachricht kopieren");
                AutomationProperties.SetName(view.Copy, "Nachricht kopieren");
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowMessageActionError(exception.Message); }
    }

    private async Task StartMessageSpeechAsync(MessageActionView view, MessageSpeechStart? start = null)
    {
        if (_disposed || _messageActionsDisposed || _messageSpeechActionBusy || !view.CanRead) return;
        if (!Guid.TryParse(view.MessageId, out var messageId)) { ShowMessageActionError("Die gespeicherte Nachricht hat keine gültige ID."); return; }
        if (_messageSpeechSmokeAdapter is { } smoke && IsMessageFooterSmoke)
        { await smoke("start", view.MessageId); return; }
        // A virtual footer can leave the viewport while preceding audio stops.
        // The clicked source survives recycling and navigation independently.
        var source = new MessageSpeechSource(view.OwnerMessageId, view.SteeringStepId, view.Text, view.IsStreaming, view.IsPlanText,
            start is null && view.SteeringStepId is null ? VisibleReasoning(view.MessageId) : null);
        _messageSpeechActionBusy = true;
        _messageSpeechStopRequested = false;
        RefreshAllMessageActions();
        try
        {
            // Read-aloud is independent of chat generation. Replace only the preceding audio operation.
            RememberStoppedMessageSpeechPlayback(_messageSpeechPlaybackId);
            SetMessageSpeechHighlight(null);
            _messageSpeechCancellation?.Cancel();
            var service = App.Current.GetService<MissumAiAssistantService>();
            if (service.IsSpeaking || _microphone.Current.IsSpeaking) await service.CancelSpeechAsync(CancellationToken.None);
            if (_messageSpeechTask is { IsCompleted: false }) await _messageSpeechTask;
            if (_messageSpeechStopRequested || _disposed || _messageActionsDisposed) return;

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _messageSpeechCancellation = cancellation;
            _messageSpeechSessionId = view.SessionId;
            _messageSpeechMessageId = messageId;
            _messageSpeechPlaybackId = null;
            _messageSpeechAutomatic = false;
            _messageSpeechStatus = "Vorlesen wird vorbereitet";
            _speaking = true;
            var request = ++_messageSpeechRequest;
            RefreshAllMessageActions();
            _messageSpeechTask = PlayMessageSpeechAsync(service, view.SessionId, messageId, request, cancellation, source, start);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || _messageSpeechStopRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowMessageActionError(exception.Message); }
        finally
        {
            _messageSpeechActionBusy = false;
            RefreshAllMessageActions();
        }
    }

    private async Task PlayMessageSpeechAsync(MissumAiAssistantService service, Guid sessionId, Guid messageId,
        long request, CancellationTokenSource cancellation, MessageSpeechSource source, MessageSpeechStart? start)
    {
        try
        {
            var childMessage = _subagents.Values.Any(child => child.SessionId == sessionId && child.Messages.ContainsKey(messageId.ToString()));
            await SpeakMessageActionSourceAsync(service, source, sessionId, messageId, childMessage, start,
                update => DispatchMessageActionAsync(() =>
                {
                    if (request != _messageSpeechRequest || IsStoppedMessageSpeechPlayback(update.PlaybackId)
                        || _messageSpeechStopRequested && update.IsActive) return;
                    _messageSpeechPlaybackId = update.PlaybackId ?? _messageSpeechPlaybackId;
                    _messageSpeechAutomatic = update.IsAutomatic;
                    _speaking = update.IsActive;
                    _messageSpeechStatus = update.Status;
                    if (!string.IsNullOrWhiteSpace(update.Error)) ShowMessageActionError(update.Error);
                    RefreshAllMessageActions();
                }),
                progress => DispatchMessageActionAsync(() =>
                {
                    var controlPlayback = progress.ControlPlaybackId ?? progress.PlaybackId;
                    if (request != _messageSpeechRequest || IsStoppedMessageSpeechPlayback(controlPlayback)
                        || _messageSpeechStopRequested && (progress.State is SpeechPlaybackState.Buffering or SpeechPlaybackState.Playing or SpeechPlaybackState.Paused)) return;
                    _messageSpeechSessionId = progress.SessionId;
                    _messageSpeechMessageId = progress.ControlMessageId ?? (childMessage ? messageId : progress.SourceMessageId);
                    _messageSpeechPlaybackId = controlPlayback;
                    if (progress.State == SpeechPlaybackState.Paused) _messageSpeechStatus = "Vorlesen pausiert";
                    UpdateMessageSpeechHighlight(progress);
                    RefreshAllMessageActions();
                }),
                cancellation.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await DispatchMessageActionAsync(() => ShowMessageActionError(exception.Message));
        }
        finally
        {
            await DispatchMessageActionAsync(() =>
            {
                if (request != _messageSpeechRequest) return;
                _speaking = false;
                RefreshAllMessageActions();
            });
            if (ReferenceEquals(_messageSpeechCancellation, cancellation)) _messageSpeechCancellation = null;
            cancellation.Dispose();
        }
    }

    private static async Task SpeakMessageActionSourceAsync(MissumAiAssistantService service, MessageSpeechSource source,
        Guid sessionId, Guid messageId, bool childMessage, MessageSpeechStart? start,
        Func<MissumAiSpeechUpdate, Task> update, Func<SpeechPlaybackProgress, Task> progress, CancellationToken cancellationToken)
    {
        // Visible reasoning is read first, block by block with its own highlight, then the answer.
        foreach (var (stepId, text) in source.Reasoning ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            await service.SpeakVisibleMessageAsync(sessionId, messageId, text, 0, stepId, update, progress, cancellationToken).ConfigureAwait(true);
        }
        await SpeakMessageActionAnswerAsync(service, source, sessionId, messageId, childMessage, start, update, progress, cancellationToken)
            .ConfigureAwait(true);
    }

    private static Task SpeakMessageActionAnswerAsync(MissumAiAssistantService service, MessageSpeechSource source,
        Guid sessionId, Guid messageId, bool childMessage, MessageSpeechStart? start,
        Func<MissumAiSpeechUpdate, Task> update, Func<SpeechPlaybackProgress, Task> progress, CancellationToken cancellationToken)
    {
        if (source.SteeringStepId is { } stepId)
            return service.SpeakSteeringPromptAsync(sessionId, Guid.Parse(source.OwnerMessageId), stepId, source.Text,
                update, progress, cancellationToken);
        if (start is not null)
            return service.SpeakVisibleMessageAsync(sessionId, messageId, start.Text[start.Offset..], start.Offset, start.StepId,
                update, progress, cancellationToken);
        // The stored text of a plan answer is JSON; the readable text is spoken instead.
        if (childMessage || source.IsPlanText)
            return service.SpeakVisibleMessageAsync(sessionId, messageId, source.Text, 0, null, update, progress, cancellationToken);
        return service.SpeakAsync(sessionId, source.IsStreaming ? source.Text : null, messageId, update, progress,
            cancellationToken: cancellationToken);
    }

    private async Task StopMessageSpeechAsync()
    {
        if (_messageActionsDisposed) return;
        var stoppedPlayback = _messageSpeechPlaybackId;
        var stoppedRequest = _messageSpeechRequest;
        var stoppedTask = _messageSpeechTask;
        _messageSpeechStopRequested = true;
        RememberStoppedMessageSpeechPlayback(_messageSpeechPlaybackId);
        SetMessageSpeechHighlight(null);
        if (_messageSpeechSmokeAdapter is { } smoke && IsMessageFooterSmoke)
        {
            await smoke("stop", _messageSpeechMessageId?.ToString());
            _speaking = false; _messageSpeechStatus = "Vorlesen beendet";
            RefreshAllMessageActions(); return;
        }
        try
        {
            _messageSpeechCancellation?.Cancel();
            await App.Current.GetService<MissumAiAssistantService>().CancelSpeechAsync(CancellationToken.None);
            if (stoppedTask is { IsCompleted: false }) await stoppedTask;
            if (stoppedRequest == _messageSpeechRequest && stoppedPlayback == _messageSpeechPlaybackId)
            {
                _speaking = false;
                _messageSpeechStatus = "Vorlesen beendet";
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowMessageActionError(exception.Message); }
        finally { RefreshAllMessageActions(); }
    }

    private async Task ToggleMessageSpeechPauseAsync()
    {
        if (_disposed || !MessageFooterMicrophone.CanPauseSpeech) return;
        if (_messageSpeechSmokeAdapter is { } smoke && IsMessageFooterSmoke)
        { await smoke("pause", _messageSpeechMessageId?.ToString()); RefreshAllMessageActions(); return; }
        try
        {
            var snapshot = await _microphone.ToggleSpeechPauseAsync(_lifetime.Token);
            _messageSpeechStatus = snapshot.IsSpeechPaused ? "Vorlesen pausiert" : snapshot.Status;
            RefreshAllMessageActions();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowMessageActionError(exception.Message); }
    }

    /// <summary>Handle global coordinator speech events before filtering events by the visible chat.</summary>
    private void ApplyMessageSpeechStatus(JsonElement data)
    {
        var client = S(data, "ownerClientId");
        if (client.Length > 0 && client != "desktop") return;
        var playback = MessageSpeechGuid(data, "playbackId");
        if (IsStoppedMessageSpeechPlayback(playback)) return;
        if (MessageSpeechGuid(data, "sessionId") is { } owner) _messageSpeechSessionId = owner;
        if ((MessageSpeechGuid(data, "sourceMessageId") ?? MessageSpeechGuid(data, "messageId")) is { } source)
            _messageSpeechMessageId = source;
        if (playback is not null) _messageSpeechPlaybackId = playback;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("automatic", out _))
            _messageSpeechAutomatic = S(data, "automatic") == "True";
        // A composer request resolved to speech rather than a generated chat turn.
        // Only that request releases the pending chat UI; independent audio never does.
        if (S(data, "isPromptRequest") == "True" && Guid.TryParse(S(data, "sessionId"), out var sessionId) && sessionId == _session)
            _running = false;
        _speaking = S(data, "active") == "True";
        if (_messageSpeechHighlight is { } highlight && playback is { } control
            && (_speaking ? highlight.ControlPlaybackId != control : highlight.ControlPlaybackId == control))
            SetMessageSpeechHighlight(null);
        _messageSpeechStatus = S(data, "status");
        var error = S(data, "error");
        if (error.Length > 0) ShowMessageActionError(error);
        RefreshAllMessageActions();
    }

    private void ApplyMessageSpeechProgress(JsonElement data)
    {
        var client = S(data, "ownerClientId");
        if (client.Length > 0 && client != "desktop") return;
        var playback = MessageSpeechGuid(data, "controlPlaybackId") ?? MessageSpeechGuid(data, "playbackId");
        if (IsStoppedMessageSpeechPlayback(playback)) return;
        if (Guid.TryParse(S(data, "sessionId"), out var sessionId)) _messageSpeechSessionId = sessionId;
        _messageSpeechMessageId = MessageSpeechGuid(data, "controlMessageId") ?? MessageSpeechGuid(data, "sourceMessageId");
        if (playback is not null) _messageSpeechPlaybackId = playback;
        if (MessageSpeechGuid(data, "controlPlaybackId") is not null) _messageSpeechAutomatic = true;
        if (S(data, "state") == "paused") _messageSpeechStatus = "Vorlesen pausiert";
        UpdateMessageSpeechHighlight(data, playback);
        RefreshAllMessageActions();
    }

    private void OnMessageSpeechMicrophoneChanged(object? sender, MicrophoneSnapshot snapshot)
    {
        _ = DispatchMessageActionAsync(() =>
        {
            if (snapshot.IsSpeaking) _messageSpeechStatus = snapshot.Status;
            if (MessageFooterMicrophone.IsSpeechPaused) SetMessageSpeechHighlight(null);
            RefreshAllMessageActions();
        });
    }

    private Task DispatchMessageActionAsync(Action action)
    {
        if (_disposed || _messageActionsDisposed) return Task.CompletedTask;
        if (DispatcherQueue.HasThreadAccess) { action(); return Task.CompletedTask; }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try { if (!_disposed && !_messageActionsDisposed) action(); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ShowMessageActionError(exception.Message); }
            finally { completion.TrySetResult(); }
        })) completion.TrySetResult();
        return completion.Task;
    }

    private void RefreshAllMessageActions()
    {
        if (_disposed || _messageActionsDisposed) return;
        foreach (var stale in _messageActionViews.Where(pair => pair.Value.SessionId != _session
            || !IsKnownConversationMessage(pair.Value.OwnerMessageId)).Select(pair => pair.Key).ToArray())
            _messageActionViews.Remove(stale);
        foreach (var view in _messageActionViews.Values) RefreshMessageActionView(view);
        SetRunning();
    }

    private bool IsMessageSpeechSource(MessageActionView view) => _messageSpeechSessionId == view.SessionId
        && Guid.TryParse(view.MessageId, out var messageId) && _messageSpeechMessageId == messageId;

    private void RefreshMessageActionView(MessageActionView view)
    {
        var active = _speaking && IsMessageSpeechSource(view);
        var microphone = MessageFooterMicrophone;
        var hasText = !string.IsNullOrWhiteSpace(view.Text);
        var renderState = new MessageActionRenderState(hasText, view.IsStreaming, view.CanRead, active,
            _messageSpeechActionBusy, active && microphone.CanPauseSpeech, active && microphone.IsSpeechPaused,
            active && _messageSpeechAutomatic, active ? _messageSpeechStatus : "");
        // Text still updates above for Copy/Read, but another streamed token does
        // not change the footer. Avoid resetting WinUI properties and tooltips.
        if (view.RenderState == renderState) return;
        view.RenderState = renderState;
        view.Panel.Visibility = active || view.IsStreaming || hasText ? Visibility.Visible : Visibility.Collapsed;
        view.Copy.IsEnabled = view.CopyMenu.IsEnabled = hasText;
        view.Read.Visibility = Visibility.Visible;
        view.Read.IsEnabled = active || view.CanRead && !_messageSpeechActionBusy;
        var readIcon = (FontIcon)view.Read.Content;
        readIcon.Glyph = active ? "\uE71A" : "\uE767";
        readIcon.Foreground = NativeIconPalette.BrushFor(active ? "danger" : "speech");
        var readLabel = active ? _messageSpeechAutomatic ? "Automatisches Vorlesen beenden" : "Vorlesen beenden"
            : view.CanRead ? "Nachricht vorlesen" : "Noch kein vorlesbarer Text";
        ToolTipService.SetToolTip(view.Read, readLabel);
        AutomationProperties.SetName(view.Read, readLabel);
        view.ReadMenu.IsEnabled = view.CanRead && !active && !_messageSpeechActionBusy;
        view.ReadMenu.Visibility = Visibility.Visible;
        view.Pause.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        view.Pause.IsEnabled = renderState.CanPause;
        view.PauseMenu.IsEnabled = view.Pause.IsEnabled;
        view.PauseMenu.Visibility = view.StopMenu.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        var pauseLabel = renderState.IsPaused ? "Vorlesen fortsetzen" : "Vorlesen pausieren";
        var pauseIcon = (FontIcon)view.Pause.Content;
        pauseIcon.Glyph = renderState.IsPaused ? "\uE768" : "\uE769";
        pauseIcon.Foreground = NativeIconPalette.BrushFor(renderState.IsPaused ? "add" : "speech");
        ToolTipService.SetToolTip(view.Pause, pauseLabel);
        AutomationProperties.SetName(view.Pause, pauseLabel);
        view.PauseMenu.Text = pauseLabel;
        if (view.PauseMenu.Icon is FontIcon pauseMenuIcon)
        {
            pauseMenuIcon.Glyph = pauseIcon.Glyph;
            pauseMenuIcon.Foreground = pauseIcon.Foreground;
        }
        view.Status.Text = renderState.Status;
        ToolTipService.SetToolTip(view.Status, view.Status.Text);
    }

    private void ShowMessageActionError(string message)
    {
        if (_disposed || _messageActionsDisposed) return;
        ShowError(message);
    }

    private static Guid? MessageSpeechGuid(JsonElement data, string property) =>
        Guid.TryParse(S(data, property), out var id) && id != Guid.Empty ? id : null;

    private bool IsStoppedMessageSpeechPlayback(Guid? playback) => playback is { } id && _stoppedMessageSpeechPlaybacks.Contains(id);

    private void RememberStoppedMessageSpeechPlayback(Guid? playback)
    {
        if (playback is not { } id || !_stoppedMessageSpeechPlaybacks.Add(id)) return;
        _stoppedMessageSpeechPlaybackOrder.Enqueue(id);
        while (_stoppedMessageSpeechPlaybackOrder.Count > 64)
            _stoppedMessageSpeechPlaybacks.Remove(_stoppedMessageSpeechPlaybackOrder.Dequeue());
    }

    private static bool IsMessageFooterSmoke => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY"));
    private MicrophoneSnapshot MessageFooterMicrophone => IsMessageFooterSmoke && _messageSpeechMicrophoneSmokeSnapshot is { } snapshot
        ? snapshot : _microphone.Current;

    private void DisposeMessageActions()
    {
        if (_messageActionsDisposed) return;
        _messageActionsDisposed = true;
        if (_messageActionsSubscribed) _microphone.Changed -= OnMessageSpeechMicrophoneChanged;
        _messageSpeechCancellation?.Cancel();
        _messageActionViews.Clear();
    }

    private static Button MessageActionButton(string glyph, string label)
    {
        var button = new Button
        {
            Width = 28, Height = 28, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Foreground = ThemeBrush("MissumMutedTextBrush", 154),
            Content = new FontIcon { Glyph = glyph, FontSize = 15, Foreground = NativeIconPalette.BrushFor(glyph == "\uE8C8" ? "link" : "speech") },
        };
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);
        return button;
    }

    private readonly record struct MessageActionRenderState(bool HasText, bool IsStreaming, bool CanRead,
        bool Active, bool Busy, bool CanPause, bool IsPaused, bool Automatic, string Status);

    private sealed record MessageSpeechSource(string OwnerMessageId, string? SteeringStepId, string Text, bool IsStreaming, bool IsPlanText,
        IReadOnlyList<(string StepId, string Text)>? Reasoning = null);
    private sealed record MessageSpeechStart(string Text, int Offset, string? StepId);

    private sealed class MessageActionView(string messageId)
    {
        public string MessageId { get; } = messageId;
        public string OwnerMessageId { get; set; } = messageId;
        public string? SteeringStepId { get; set; }
        public Panel? SteeringHost { get; set; }
        public Guid SessionId { get; set; }
        public string Text { get; set; } = "";
        public bool IsAssistant { get; set; }
        public bool IsPlanText { get; set; }
        public bool IsStreaming { get; set; }
        public bool CanRead { get; set; }
        public long CopyVersion { get; set; }
        public MessageActionRenderState? RenderState { get; set; }
        public StackPanel Panel { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 3, MinHeight = 28 };
        public Button Copy { get; } = MessageActionButton("\uE8C8", "Nachricht kopieren");
        public Button Read { get; } = MessageActionButton("\uE767", "Nachricht vorlesen");
        public Button Pause { get; } = MessageActionButton("\uE769", "Vorlesen pausieren");
        public TextBlock Status { get; } = new() { FontSize = 13, Foreground = ThemeBrush("MissumMutedTextBrush", 145), MaxWidth = 310, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
        public MenuFlyout Menu { get; } = new();
        public MenuFlyoutItem CopyMenu { get; } = new() { Text = "Nachricht kopieren", Icon = new FontIcon { Glyph = "\uE8C8", Foreground = NativeIconPalette.BrushFor("link") } };
        public MenuFlyoutItem ReadMenu { get; } = new() { Text = "Nachricht vorlesen", Icon = new FontIcon { Glyph = "\uE767", Foreground = NativeIconPalette.BrushFor("speech") } };
        public MenuFlyoutItem PauseMenu { get; } = new() { Text = "Vorlesen pausieren", Icon = new FontIcon { Glyph = "\uE769", Foreground = NativeIconPalette.BrushFor("speech") } };
        public MenuFlyoutItem StopMenu { get; } = new() { Text = NativeText.Get("Vorlesen beenden"), Icon = new FontIcon { Glyph = "\uE71A", Foreground = NativeIconPalette.BrushFor("danger") } };
    }
}
