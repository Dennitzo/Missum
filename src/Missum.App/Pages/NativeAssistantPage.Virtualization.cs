using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private readonly Dictionary<string, VirtualMessageState> _virtualMessages = new(StringComparer.Ordinal);
    private sealed record NativeSourceAnchor(string MessageId, int Start, string Source, string? StepId = null);
    internal sealed record LogicalBlock(string Key, string Kind, string Text, int Start, JsonElement Data,
        JsonElement[]? Artifacts = null, int Number = 0, string? ReplacesKey = null,
        bool OwnsActivitySlot = false, NativeStreamingMarkdown.PreparedSource? Prepared = null, string? SpeechStepId = null,
        bool Muted = false);
    private sealed class VirtualMessageState(NativeVirtualizingBlockPanel panel)
    {
        internal NativeVirtualizingBlockPanel Panel { get; } = panel;
        internal Dictionary<string, NativeTextBlockIndex> TextIndices { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, bool> ExpandedSteps { get; } = new(StringComparer.Ordinal);
        internal long Version { get; set; } = -1;
        internal NativeChatRenderInput? Input { get; set; }
        internal Dictionary<string, NativeStreamingMarkdown.PreparedSource> PreparedSources { get; } = new(StringComparer.Ordinal);
        /// <summary>When the first blocks were published; blocks realized in that first pass show their text at once.</summary>
        internal double? FirstPublishedAt { get; set; }
        /// <summary>Every block key published so far, and the ones new in the publication being applied: those fade in.</summary>
        internal HashSet<string> KnownKeys { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> FreshKeys { get; } = new(StringComparer.Ordinal);
        /// <summary>When each block first appeared in this message (frame clock); the first publication counts as "before".</summary>
        internal Dictionary<string, double> KnownSince { get; } = new(StringComparer.Ordinal);
        internal bool Preparing { get; set; }
        internal long Generation { get; set; }
        internal IReadOnlyList<LogicalBlock> Blocks { get; set; } = [];
    }

    private bool UpdateVirtualMessageBlocks(string id, JsonElement message, StackPanel body, StackPanel footer)
    {
        var content = PlanDisplayContent(message);
        var steps = MessageSteps(message);
        var hasOlder = _toolStepWindows.TryGetValue(id, out var window) && S(window, "hasMore") == "True";
        if (!_virtualMessages.TryGetValue(id, out var state))
        {
            if (content.Length <= 8192 && steps.Length <= 128 && !hasOlder && DisplayMessages.Count <= 48
                && !steps.Any(step => S(step, "tool") == "assistant.narration" && S(step, "detail").Length > 8192)) return false;
            var disclosureStates = _messageBlocks.TryGetValue(id, out var previousBlocks)
                ? previousBlocks.Where(pair => pair.Value is ToolStepView or ThinkingIndicatorView).ToDictionary(pair => pair.Key,
                    pair => pair.Value is ToolStepView tool ? tool.IsExpanded : ((ThinkingIndicatorView)pair.Value).IsExpanded, StringComparer.Ordinal) : [];
            if (previousBlocks?.GetValueOrDefault("thinkingIndicator") is ThinkingIndicatorView { ReasoningId.Length: > 0 } previousThinking)
            {
                disclosureStates.Remove("thinkingIndicator");
                disclosureStates["tool:" + previousThinking.ReasoningId] = previousThinking.IsExpanded;
            }
            _messageBlocks[id] = new(StringComparer.Ordinal);
            var panel = new NativeVirtualizingBlockPanel
            {
                ScrollOwner = ConversationScroll,
                Project = projection => RunUiCallback("Conversation.VirtualViewport", projection),
                PinSelection = () => _conversationSelection?.IsSelecting == true,
                FollowLatest = () => _scrollNewSessionToLatest,
                EarlierRequested = () => { if (!_scrollNewSessionToLatest) _ = LoadEarlierToolBlocksAsync(id); },
                LayoutChanged = () =>
                {
                    _conversationSelection?.TrackSelectionWithin(body);
                    if (_scrollNewSessionToLatest) QueueSessionScrollToLatest();
                },
            };
            panel.RealizationChanged = (key, view) =>
            {
                if (!_messageBlocks.TryGetValue(id, out var blocks)) return;
                if (view is null)
                {
                    if (blocks.TryGetValue(key, out var recycled)) ReleaseSteeringPromptActions(id, recycled);
                    if (key == "thinkingIndicator" && blocks.TryGetValue(key, out var previous)
                        && _thinkingIndicators.TryGetValue(id, out var indicator) && ReferenceEquals(previous, indicator))
                        _thinkingIndicators.Remove(id);
                    blocks.Remove(key);
                }
                else { blocks[key] = view; _conversationSelection?.TrackSelectionWithin(view); }
            };
            _virtualMessages[id] = state = new(panel);
            foreach (var (key, expanded) in disclosureStates) state.ExpandedSteps[key] = expanded;
        }
        if (!body.Children.Contains(state.Panel))
        {
            // The footer is outside the recycling window. Replace only message
            // content so its buttons never unload/reparent during this transition.
            foreach (var child in body.Children.Where(child => !ReferenceEquals(child, footer)).ToArray())
                body.Children.Remove(child);
            body.Children.Insert(0, state.Panel);
        }
        var version = MessageVersion(message);
        var input = new NativeChatRenderInput(content, steps, VisibleNativeMessageArtifacts(Items(message, "artifacts")),
            S(message, "status"), hasOlder, WaitingForModel(id, message), S(message, "error"), ShowsReasoning);
        if (state.Input?.Equivalent(input) == true)
        {
            state.Version = version;
            state.Panel.RefreshViewport();
            return true;
        }
        if (state.Preparing) return true;
        state.Preparing = true;
        var generation = ++state.Generation;
        var owner = ConversationViewKey;
        _ = PrepareVirtualMessageAsync(id, message, input, version, generation, owner, state);
        return true;
    }

    private async Task PrepareVirtualMessageAsync(string id, JsonElement message, NativeChatRenderInput input,
        long version, long generation, string owner, VirtualMessageState state)
    {
        IReadOnlyList<LogicalBlock> logical;
        try
        {
            logical = await Task.Run(() => BuildLogicalBlocks(message, input.Content, input.Steps, input.Artifacts, input.HasOlder, state.TextIndices, input.Waiting, state.PreparedSources,
                input.ShowReasoning),
                _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                state.Preparing = false;
                if (!_disposed) ShowError("Der Nachrichtenabschnitt konnte nicht vorbereitet werden: " + exception.Message);
            });
            return;
        }
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            state.Preparing = false;
            if (_disposed || owner != ConversationViewKey || generation != state.Generation
                || !_virtualMessages.TryGetValue(id, out var currentState) || !ReferenceEquals(state, currentState)
                || !DisplayMessages.TryGetValue(id, out var current)) return;
            var hasOlder = _toolStepWindows.TryGetValue(id, out var latestWindow) && S(latestWindow, "hasMore") == "True";
            var latest = new NativeChatRenderInput(PlanDisplayContent(current), MessageSteps(current),
                VisibleNativeMessageArtifacts(Items(current, "artifacts")), S(current, "status"), hasOlder, WaitingForModel(id, current), S(current, "error"),
                ShowsReasoning);
            if (!input.CanPublishBefore(latest) || _conversationSelection?.IsSelecting == true)
            {
                // RenderMessagesNow may already have cached the newer envelope
                // while this worker was busy. Invalidate its visual signature
                // too, so that envelope actually schedules its own block build.
                _renderedMessageSources.Remove(id);
                _renderedMessageVersions.Remove(id);
                if (_messageViews.TryGetValue(id, out var pendingView)) _messageViews[id] = ("", pendingView.View);
                RenderMessages();
                return;
            }
            state.Version = version;
            state.Input = input;
            state.Blocks = logical;
            // Blocks that appear while the reader watches the answer run fade in; the first publication and blocks
            // realized later by scrolling do not.
            state.FreshKeys.Clear();
            if (state.FirstPublishedAt is not null && (IsLiveAnswer(current) || JustFinished(id, current)))
                foreach (var block in logical)
                    if (block.Kind != "text" && !state.KnownKeys.Contains(block.Key)) state.FreshKeys.Add(block.Key);
            state.KnownKeys.UnionWith(logical.Select(block => block.Key));
            foreach (var block in logical)
                state.KnownSince.TryAdd(block.Key, state.FirstPublishedAt is null ? double.NegativeInfinity : NativeTextFade.Now);
            state.Panel.SetRows(logical.Select(block => VirtualRow(id, current, block)).ToArray());
            state.FreshKeys.Clear();
            state.FirstPublishedAt ??= NativeTextFade.Now;
            _conversationSelection?.TrackSelectionWithin(state.Panel);
            QueueConversationLayoutProjection(ShouldFollowConversationTail);
            if (!input.Equivalent(latest)) InvalidateMessagePresentation(id);
        });
    }

    internal static List<LogicalBlock> BuildLogicalBlocks(JsonElement message, string content,
        JsonElement[] steps, JsonElement[] artifacts, bool hasOlder, Dictionary<string, NativeTextBlockIndex> indices,
        bool waitingForModel = false, Dictionary<string, NativeStreamingMarkdown.PreparedSource>? preparedSources = null,
        bool showReasoning = false)
    {
        var result = new List<LogicalBlock>();
        var assistant = S(message, "role") == "assistant";
        if (assistant) result.Add(new("header", "header", "", 0, default));
        if (hasOlder) result.Add(new("earlierBlocks", "earlier", "Frühere Werkzeugschritte laden", 0, default));
        var usedIndices = new HashSet<string>(StringComparer.Ordinal);
        void Text(string key, string value, int offset, bool activitySlot = false, string? replacesKey = null, string? speechStepId = null,
            bool muted = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            usedIndices.Add(key);
            if (!indices.TryGetValue(key, out var index)) indices[key] = index = new();
            index.Update(value);
            var firstVisibleBlock = true;
            foreach (var block in index.Blocks)
            {
                if (string.IsNullOrWhiteSpace(block.Source)) continue;
                var blockKey = activitySlot && block.Start == 0 ? key : key + ":" + block.Start;
                NativeStreamingMarkdown.PreparedSource? prepared = null;
                if (preparedSources is not null && block.Source.Length <= 16384)
                {
                    if (!preparedSources.TryGetValue(blockKey, out prepared) || prepared.Source != block.Source)
                        preparedSources[blockKey] = prepared = NativeStreamingMarkdown.PrepareSource(block.Source);
                }
                result.Add(new(blockKey, "text", block.Source, offset < 0 ? offset : offset + block.Start, default,
                    ReplacesKey: firstVisibleBlock ? replacesKey : null, OwnsActivitySlot: activitySlot, Prepared: prepared, SpeechStepId: speechStepId,
                    Muted: muted));
                firstVisibleBlock = false;
            }
        }
        if (!assistant)
        {
            Text("userText", content, 0);
            if (artifacts.Length > 0) result.Add(new("artifacts", "artifacts", "", 0, default, artifacts));
        }
        else
        {
            var artifactGroups = artifacts.Where(artifact => S(artifact, "stepId").Length > 0)
                .GroupBy(artifact => S(artifact, "stepId"), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            var loadedSteps = steps.Select(step => S(step, "id")).ToHashSet(StringComparer.Ordinal);
            var anchoredArtifacts = artifactGroups.Where(group => !loadedSteps.Contains(group.Key))
                .Select(group => (group.Key, Images: group.Value, Offset: NativeArtifactOffset(group.Value)))
                .Where(group => group.Offset.HasValue).OrderBy(group => group.Offset).ToArray();
            var artifactIndex = 0;
            var receipts = steps.Where(step => S(step, "tool") is "subagent" or "subagent.completed").ToArray();
            var offset = 0;
            var number = 0;
            void TextUntil(int next, string? activityKey = null, string? replacesKey = null)
            {
                while (artifactIndex < anchoredArtifacts.Length && anchoredArtifacts[artifactIndex].Offset <= next)
                {
                    var anchor = anchoredArtifacts[artifactIndex++];
                    var position = Math.Clamp(anchor.Offset!.Value, offset, content.Length);
                    Text(activityKey ?? "text:" + offset, content[offset..position], offset, activitySlot: activityKey is not null, replacesKey);
                    if (activityKey is not null) activityKey += ":after:" + position;
                    offset = position;
                    result.Add(new("artifacts:step:" + anchor.Key, "artifacts", "", 0, default, anchor.Images));
                }
                Text(activityKey ?? "text:" + offset, content[offset..next], offset, activitySlot: activityKey is not null, replacesKey);
                offset = next;
            }
            // Computer-Use steps and the comments between them read as one receipt.
            var eligible = ComputerStepBundling.Bundle(steps.Where(step => !IsDeepResearchReceipt(step)
                && !IsAcceptedSubagentManagementStep(step, receipts)
                && (S(step, "tool") != "assistant.continuation" || S(step, "status") == "completed")), content);
            foreach (var activity in NativeActivityProjection.Build(eligible, S(message, "status") is "streaming" or "pending", content.Length, waitingForModel,
                showReasoning))
            {
                var step = activity.Step;
                var next = activity.Offset is { } position ? Math.Clamp(position, offset, content.Length) : offset;
                TextUntil(next);
                var stepId = S(step, "id");
                var tool = S(step, "tool");
                if (tool == "assistant.answer")
                {
                    var end = Math.Clamp(activity.EndOffset ?? offset, offset, content.Length);
                    TextUntil(end, activity.Key, activity.ReplacesKey);
                    continue;
                }
                if (!IsDeepResearchReceipt(step) && !IsAcceptedSubagentManagementStep(step, receipts)
                    && (tool != "assistant.continuation" || S(step, "status") == "completed"))
                {
                    if (tool == "assistant.narration") Text(activity.Key, S(step, "detail"), 0, activitySlot: true, activity.ReplacesKey, speechStepId: stepId);
                    else if (tool == "assistant.reasoning" && activity.Key.StartsWith("reasoning:", StringComparison.Ordinal))
                        Text(activity.Key, S(step, "detail"), 0, activitySlot: true, activity.ReplacesKey, speechStepId: stepId, muted: true);
                    else if (tool == "assistant.steering")
                    {
                        if (!string.IsNullOrWhiteSpace(S(step, "detail")))
                            result.Add(new("steering:" + stepId, "steering", S(step, "detail"), next, step));
                    }
                    else result.Add(new(activity.Key, tool is "subagent" or "subagent.completed" ? "subagent" : tool == "assistant.continuation" ? "continuationReceipt" : tool == "context.compact" ? "compactionReceipt" : "tool",
                        "", 0, step, Number: tool == "assistant.activity" ? number : ++number, ReplacesKey: activity.ReplacesKey, OwnsActivitySlot: true));
                    // The comments between bundled computer steps are shown inside the receipt.
                    if (tool == ComputerStepBundling.GroupTool && ComputerStepBundling.ContentEnd(step) is { } groupEnd)
                        offset = Math.Clamp(groupEnd, offset, content.Length);
                }
                if (artifactGroups.Remove(stepId, out var images))
                    result.Add(new("artifacts:step:" + stepId, "artifacts", "", 0, default, images));
            }
            TextUntil(content.Length);
            // Legacy anchored images without an original source offset wait
            // for their owner page; they must never move into the footer.
            var orphaned = artifacts.Where(artifact => S(artifact, "stepId").Length == 0).ToArray();
            if (orphaned.Length > 0) result.Add(new("artifacts", "artifacts", "", 0, default, orphaned));
            if (S(message, "error") is { Length: > 0 } error && error != content) Text("error", error, -1);
            if (IsResumableAssistantStatus(message)) result.Add(new("continuation", "continuation", "", 0, default));
        }
        foreach (var stale in indices.Keys.Where(key => !usedIndices.Contains(key)).ToArray()) indices.Remove(stale);
        if (preparedSources is not null)
        {
            var active = result.Select(block => block.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var stale in preparedSources.Keys.Where(key => !active.Contains(key)).ToArray()) preparedSources.Remove(stale);
        }
        return result;
    }

    /// <summary>An assistant answer that the model is still writing: its text blocks reveal at reading pace.</summary>
    private static bool IsLiveAnswer(JsonElement message) =>
        S(message, "role") == "assistant" && S(message, "status") is "streaming" or "pending";

    // When each message was last seen streaming, and the messages rendered in the direct (non-virtual) view.
    private readonly Dictionary<string, double> _streamingSeenAt = new(StringComparer.Ordinal);
    private readonly HashSet<string> _renderedDirectly = new(StringComparer.Ordinal);

    /// <summary>
    /// The answer finished within the last moment: a block that first appears now (its text came with the completion,
    /// e.g. an answer the server held back and sent at the end) is revealed and faded instead of popping in.
    /// </summary>
    private bool JustFinished(string messageId, JsonElement message) => !IsLiveAnswer(message)
        && S(message, "role") == "assistant" && _streamingSeenAt.TryGetValue(messageId, out var seen) && NativeTextFade.Now - seen < 1500;

    /// <summary>Identifies one text block across rebuilds and recycling, so shown text never animates twice.</summary>
    private static string RevealKey(string messageId, string blockKey) => messageId + "/" + blockKey;

    private static int? NativeArtifactOffset(JsonElement[] artifacts)
    {
        foreach (var artifact in artifacts)
        {
            var value = 0;
            if (artifact.TryGetProperty("contentOffset", out var offset) && offset.ValueKind == JsonValueKind.Number
                && offset.TryGetInt32(out value)) return value;
            if (artifact.TryGetProperty("metadata", out var metadata)
                && int.TryParse(S(metadata, "sourceContentOffset"), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out value)) return value;
        }
        return null;
    }

    private NativeVirtualizingBlockPanel.Row VirtualRow(string messageId, JsonElement message, LogicalBlock block)
    {
        object version = block.Kind switch
        {
            // The live flag is part of the version: completion must reach a paced block even without new text.
            "text" => (block.Text, block.Start, block.SpeechStepId, IsLiveAnswer(message), block.Muted),
            "steering" => block.Text,
            "tool" or "subagent" or "continuationReceipt" or "compactionReceipt" => block.Data,
            _ => MessageVersion(message),
        };
        var estimate = block.Kind switch { "text" => Math.Max(38, block.Text.Length / 85d * 26 + 12),
            "steering" => Math.Max(38, block.Text.Length / 85d * 26 + 12) + 36, "artifacts" => 360, _ => 44 };
        return new(block.Key, version, estimate,
            () => CreateVirtualBlock(messageId, message, block), view => UpdateVirtualBlock(view, messageId, message, block), block.ReplacesKey,
            block.Kind == "tool" && S(block.Data, "tool") == "assistant.activity" ? "thinking" : block.Kind);
    }

    private FrameworkElement CreateVirtualBlock(string id, JsonElement message, LogicalBlock block, bool wrap = true)
    {
        FrameworkElement view;
        switch (block.Kind)
        {
            case "header":
                view = new StackPanel { Children = { new TextBlock { FontSize = 13,
                    Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap } } };
                break;
            case "text":
                var anchor = new NativeSourceAnchor(id, block.Start, block.Text, block.SpeechStepId);
                // Blocks realized with the message's first publication were written before the reader arrived.
                // A message that switches from the direct view to this one (it grew past 8,192 characters) was watched
                // already: its blocks continue their reveal instead of showing everything at once.
                var firstPublication = !_virtualMessages.TryGetValue(id, out var owner) || owner.FirstPublishedAt is not { } published
                    || NativeTextFade.Now - published < 300;
                // A section realized later by scrolling (the reader goes back in a running or continued answer) was
                // written long ago. Without a reveal to continue it is shown as it is: replaying it would let every
                // such section grow line by line, and the view would jump between positions while it does.
                var showInitial = firstPublication ? !_renderedDirectly.Contains(id)
                    : !(owner!.KnownSince.TryGetValue(block.Key, out var since) && NativeTextFade.Now - since < 1_500)
                        && NativeRevealRegistry.ShownPrefix(RevealKey(id, block.Key), block.Text) < 0;
                var finishing = JustFinished(id, message);
                view = new ContentControl { Content = NativeVirtualizingTextView.CreateSourceBlock(block.Text, anchor, block.Prepared,
                        RevealKey(id, block.Key), IsLiveAnswer(message) || finishing, showInitial, block.Start),
                    Tag = anchor, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                if (finishing && ((ContentControl)view).Content is NativeStreamingMarkdown finishingMarkdown) finishingMarkdown.IsLive = false;
                if (((ContentControl)view).Content is NativeStreamingMarkdown createdMarkdown) createdMarkdown.Muted = block.Muted;
                break;
            case "steering": view = CreateSteeringPromptView(id, message, block.Data); break;
            case "artifacts": view = new NativeArtifactLinks(block.Artifacts ?? [], Guid.TryParse(id, out var guid) ? guid : null); break;
            case "subagent":
                var lifecycle = new SubagentLifecycleView(PlanetIdentities.GetOrAssign);
                lifecycle.SubagentRequested += async agent => { if (_subagents.TryGetValue(agent, out var child)) await ActivateSubagentTabAsync(child); };
                view = lifecycle;
                break;
            case "tool":
                var toolState = _virtualMessages[id];
                var expanded = false;
                var tool = new ToolStepView(expanded)
                {
                    OpenDetails = () => OpenToolTabAsync(id, S(block.Data, "id")),
                    LoadDetails = () => LoadToolStepDetailsAsync(id, S(block.Data, "id")), ScrollOwner = ConversationScroll,
                    OpenResearch = () => OpenDeepResearchTabAsync(id, S(block.Data, "id")),
                    CanOpenResearch = () => FindDeepResearchView(id, S(block.Data, "id")) is not null,
                    PinSelection = () => _conversationSelection?.IsSelecting == true,
                    Project = projection => RunUiCallback("ToolStep.VirtualLargeReasoning", projection),
                };
                tool.ExpansionChanged += value => toolState.ExpandedSteps[block.Key] = value;
                tool.SubagentRequested += async agent => { if (_subagents.TryGetValue(agent, out var child)) await ActivateSubagentTabAsync(child); };
                view = tool;
                break;
            case "continuationReceipt":
                view = new ContinuationReceiptView();
                break;
            case "compactionReceipt":
                view = new CompactionReceiptView();
                break;
            case "earlier":
                var earlier = new Button { Content = block.Text, HorizontalAlignment = HorizontalAlignment.Left };
                earlier.Click += async (_, _) => await LoadEarlierToolBlocksAsync(id);
                view = earlier;
                break;
            case "continuation":
                var continuation = new ContinuationToolStepView();
                continuation.ContinueButton.Click += async (_, _) => await ContinueAssistantMessageAsync(id);
                view = continuation;
                break;
            default: throw new InvalidOperationException("Unbekannter virtueller Nachrichtenblock: " + block.Kind);
        }
        UpdateVirtualBlock(view, id, message, block);
        if (_virtualMessages.TryGetValue(id, out var fading) && fading.FreshKeys.Remove(block.Key))
            NativeStreamingMarkdown.RevealElement(id, view);
        return wrap && block.OwnsActivitySlot ? new ActivitySlotView { Content = view } : view;
    }

    private void UpdateVirtualBlock(FrameworkElement view, string id, JsonElement message, LogicalBlock block)
    {
        if (view is ActivitySlotView slot)
        {
            var sameKind = block.Kind == "tool" && slot.Content is ToolStepView || block.Kind == "subagent" && slot.Content is SubagentLifecycleView
                || block.Kind == "text" && slot.Content is ContentControl
                || block.Kind == "continuationReceipt" && slot.Content is ContinuationReceiptView
                || block.Kind == "compactionReceipt" && slot.Content is CompactionReceiptView;
            if (!sameKind) slot.Content = CreateVirtualBlock(id, message, block, wrap: false);
            else UpdateVirtualBlock((FrameworkElement)slot.Content, id, message, block);
            return;
        }
        switch (view)
        {
            case ContentControl text when block.Kind == "text":
                var anchor = new NativeSourceAnchor(id, block.Start, block.Text, block.SpeechStepId);
                text.Tag = anchor;
                NativeVirtualizingTextView.UpdateSourceBlock(text, block.Text, anchor, block.Prepared,
                    RevealKey(id, block.Key), IsLiveAnswer(message) || JustFinished(id, message), block.Start);
                if (text.Content is NativeStreamingMarkdown markdown)
                {
                    markdown.IsLive = IsLiveAnswer(message);
                    markdown.Muted = block.Muted;
                    ApplyMessageSpeechHighlight(markdown);
                }
                break;
            case Border prompt when block.Kind == "steering": UpdateSteeringPromptView(prompt, id, message, block.Data); break;
            case ToolStepView tool:
                tool.LoadDetails = () => LoadToolStepDetailsAsync(id, S(block.Data, "id"));
                tool.OpenResearch = () => OpenDeepResearchTabAsync(id, S(block.Data, "id"));
                tool.CanOpenResearch = () => FindDeepResearchView(id, S(block.Data, "id")) is not null;
                tool.ResearchHeader = step => ResearchStepHeader(id, step);
                tool.DefaultExpanded = false;
                tool.OpenDetails = () => OpenToolTabAsync(id, S(block.Data, "id"));
                tool.Update(block.Data, block.Number);
                if (tool.IsActivity) tool.SetThinkingLabel(ThinkingLabelFor(id));
                break;
            case ContinuationReceiptView receipt: receipt.Update(block.Data); break;
            case CompactionReceiptView receipt: receipt.Update(block.Data); break;
            case SubagentLifecycleView child: child.Update(block.Data, FindSubagentForStep(block.Data)); break;
            case NativeArtifactLinks artifacts: artifacts.UpdateArtifacts(block.Artifacts ?? []); break;
            case ContinuationToolStepView continuation: UpdateContinuationStep(id, message, continuation); break;
            case StackPanel header when block.Kind == "header": UpdateMessageHeader(header, message); break;
        }
    }

    private void RefreshVirtualConversationViewport()
    {
        foreach (var (id, state) in _virtualMessages)
            if (DisplayMessages.ContainsKey(id) && state.Panel.IsLoaded) state.Panel.QueueRefresh();
    }
}
