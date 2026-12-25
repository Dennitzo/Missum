using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    // Keep run state independent of controls discarded during session navigation.
    private readonly Dictionary<string, NativeThinkingIndicatorState> _thinkingStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ThinkingIndicatorView> _thinkingIndicators = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeModelPhasePresentation> _modelPhases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeChatActivityState> _chatActivityStates = new(StringComparer.Ordinal);

    private void ResetToolDisclosureDefaults(IEnumerable<string> messageIds)
    {
        foreach (var id in messageIds)
            if (_virtualMessages.TryGetValue(id, out var state)) state.ExpandedSteps.Clear();
    }

    private bool WaitingForModel(string id, JsonElement message)
    {
        if (!_chatActivityStates.TryGetValue(id, out var state)) _chatActivityStates[id] = state = new();
        // A subagent that ends is no output of the main agent, which may be thinking on.
        var visible = MessageSteps(message).LastOrDefault(step => S(step, "tool") is not
            ("assistant.reasoning" or "assistant.progress" or SubagentChatState.CompletionTool));
        state.ObserveOutput(MessageContent(message), S(visible, "id") + ":" + S(visible, "status")
            + (S(visible, "tool") == "assistant.narration" ? S(visible, "detail") : ""),
            S(message, "status") is "streaming" or "pending");
        return state.Waiting;
    }

    /// <summary>Every message is presented anew, with a single render.</summary>
    private void InvalidateAllMessagePresentations()
    {
        foreach (var id in _messages.Keys.Concat(_subagents.Values.SelectMany(static child => child.Messages.Keys)).ToArray())
        {
            _renderedMessageSources.Remove(id);
            _renderedMessageVersions.Remove(id);
            if (_messageViews.TryGetValue(id, out var cached)) _messageViews[id] = ("", cached.View);
        }
        RenderMessages();
    }

    private void InvalidateMessagePresentation(string id)
    {
        _renderedMessageSources.Remove(id);
        _renderedMessageVersions.Remove(id);
        if (_messageViews.TryGetValue(id, out var cached)) _messageViews[id] = ("", cached.View);
        RenderMessages();
    }

    private void ObserveThinkingProgress(JsonElement data)
    {
        if (!data.TryGetProperty("generationState", out _)) return;
        var messageId = S(data, "messageId", S(data, "runMessageId"));
        if (messageId.Length == 0 && data.TryGetProperty("message", out var message)) messageId = S(message, "id");
        if (messageId.Length == 0) return;
        if (DisplayMessages.TryGetValue(messageId, out var current)) WaitingForModel(messageId, current);
        if (!_chatActivityStates.TryGetValue(messageId, out var state)) _chatActivityStates[messageId] = state = new();
        DateTimeOffset? at = DateTimeOffset.TryParse(S(data, "generationUpdatedAt"), out var updated) ? updated : null;
        var previousPercent = state.ContextProcessingPercent;
        double? progress = data.TryGetProperty("promptProgress", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var fraction) ? fraction : null;
        var visibilityChanged = state.ObservePhase(S(data, "generationState"), at,
            ReadCount("processedPromptTokens"), ReadCount("totalPromptTokens"), progress);
        if (state.ContextProcessingPercent != previousPercent && _messageBlocks.TryGetValue(messageId, out var blocks))
        {
            // Update the existing activity row without reprojecting the message
            // or replacing a realized virtual row on each progress event.
            foreach (var (key, block) in blocks)
                if (key.StartsWith("activity:", StringComparison.Ordinal)
                    && (block is ActivitySlotView slot ? slot.Content : block) is ToolStepView activity)
                    activity.SetThinkingLabel(state.ThinkingLabel);
        }
        if (visibilityChanged) InvalidateMessagePresentation(messageId);

        int? ReadCount(string name) => data.TryGetProperty(name, out var count) && count.ValueKind == JsonValueKind.Number
            && count.TryGetInt32(out var tokens) ? tokens : null;
    }

    private string ThinkingLabelFor(string messageId) => _pausedSessions.Contains(_session) ? "Pausiert"
        : _chatActivityStates.GetValueOrDefault(messageId)?.ThinkingLabel ?? NativeChatActivityState.DefaultThinkingLabel;

    private void ClearConversationThinkingState()
    {
        foreach (var id in _messages.Keys) { _thinkingStates.Remove(id); _modelPhases.Remove(id); _chatActivityStates.Remove(id); }
    }

    private void RefreshThinkingIndicators(bool refreshTokens = false) { if (_disposed) return; }

    private sealed class ThinkingIndicatorView : Grid
    {
        internal event Action<bool>? ExpansionChanged;
        internal string ReasoningId { get; private set; } = "";
        internal bool IsProcessing { get; }
        internal bool IsExpanded { get; }
        internal Button ToggleButton { get; } = new() { Visibility = Visibility.Collapsed };
        internal NativeStreamingMarkdown ReasoningView { get; } = new("");
        internal string ExplanationText { get; } = "";
        internal TextBlock Label { get; } = new() { Text = NativeText.Get("Denke nach"), FontSize = 14,
            Foreground = ThemeBrush("MissumMutedTextBrush", 160) };
        internal bool IsMessageActive { get; set; }
        internal ScrollViewer? ScrollOwner { get; set; }
        internal Func<bool>? PinSelection { get; set; }
        internal Action<Action>? Project { get; set; }
        internal Action? DisclosureInvoked { get; set; }
        internal bool HasBlockingTool { get; set; }
        internal ThinkingIndicatorView(bool initiallyExpanded = false) => Children.Add(Label);
        internal void UpdateReasoning(string id, string text, FrameworkElement? historyView, bool expansionDefault) => ReasoningId = id;
        internal void SetThinkingVisible(bool visible) => Label.Text = NativeText.Get("Denke nach");
        internal void SetExpanded(bool expanded) => ExpansionChanged?.Invoke(false);
        internal void UpdateTokens(double tokens) => Label.Text = NativeText.Get("Denke nach");
        internal void UpdatePhase(NativeModelPhasePresentation? phase, double tokens) => Label.Text = NativeText.Get("Denke nach");
    }
}
