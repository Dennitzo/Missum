using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>"Denkprozess anzeigen" in ChatGPT, Codex and Claude Science.</summary>
    private bool ShowsReasoning => _settings.Current.IsReasoningVisible;

    /// <summary>
    /// Switching "Denkprozess anzeigen" redraws the conversation with or without the reasoning text, also during a
    /// run. Every run receives its reasoning; while the switch is off the window gets none of its text. Switching on
    /// therefore loads the open session once with the text, and what was reasoned so far appears as it is.
    /// </summary>
    private void OnReasoningVisibilityChanged(object? sender, Missum.App.Services.SettingsChangedEventArgs e)
    {
        if (e.Previous.IsReasoningVisible == e.Current.IsReasoningVisible || _disposed) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_disposed) return;
            if (e.Current.IsReasoningVisible && !IsMessageFooterSmoke)
            {
                // Subagent transcripts were loaded without the text too. The open tab gets it before it is drawn again,
                // so that it appears as it is; the other tabs load it when they are opened.
                // A load that is still under way began without the text: wait for it, then load again.
                var active = ActiveSubagent;
                if (active?.HydrationTask is { } loading) await loading;
                foreach (var child in _subagents.Values.Where(child => child.Messages.Count > 0)) child.TranscriptDeferred = true;
                if (active is not null) await EnsureSubagentTranscriptAsync(active);
                if (_disposed) return;
            }
            // One render for all messages: one per message rendered a long conversation once per message in a
            // single step. The reasoning that is already there then appears as it is (PublishMessageSections).
            InvalidateAllMessagePresentations();
            if (e.Current.IsReasoningVisible && !IsMessageFooterSmoke) await RefreshForExternalActivationAsync();
        });
    }

    private readonly Dictionary<string, VirtualMessageState> _virtualMessages = new(StringComparer.Ordinal);
    private sealed record NativeSourceAnchor(string MessageId, int Start, string Source, string? StepId = null);
    internal sealed record LogicalBlock(string Key, string Kind, string Text, int Start, JsonElement Data,
        JsonElement[]? Artifacts = null, int Number = 0, string? ReplacesKey = null,
        bool OwnsActivitySlot = false, NativeStreamingMarkdown.PreparedSource? Prepared = null, string? SpeechStepId = null,
        bool Muted = false, string? Group = null, bool WholeText = true);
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
        /// <summary>"Denkprozess anzeigen" as the last publication showed it; a change brings in or removes text that was written before.</summary>
        internal bool? PublishedReasoning { get; set; }
        internal bool Preparing { get; set; }
        internal long Generation { get; set; }
        internal IReadOnlyList<LogicalBlock> Blocks { get; set; } = [];
    }

    /// <summary>A message this small is laid out at once; a larger one is prepared off the UI thread first.</summary>
    private static bool PreparesInline(NativeChatRenderInput input) => input.Content.Length <= 8192 && input.Steps.Length <= 128
        && !input.Steps.Any(step => S(step, "tool") == "assistant.narration" && S(step, "detail").Length > 8192);

    private void UpdateMessageSections(string id, JsonElement message, StackPanel body, StackPanel footer)
    {
        var content = PlanDisplayContent(message);
        var steps = MessageSteps(message);
        var hasOlder = _toolStepWindows.TryGetValue(id, out var window) && S(window, "hasMore") == "True";
        if (!_virtualMessages.TryGetValue(id, out var state))
        {
            var panel = new NativeVirtualizingBlockPanel
            {
                // Measured heights belong to the message and outlive this view (session switch, history page).
                HeightScope = id,
                ScrollOwner = ConversationScroll,
                Arranged = () => OnConversationContentArranged(null, "panel:" + id[..Math.Min(4, id.Length)]),
                Project = projection => RunUiCallback("Conversation.VirtualViewport", projection),
                PinSelection = () => _conversationSelection?.IsSelecting == true,
                EarlierRequested = () => { if (!_scrollNewSessionToLatest) _ = LoadEarlierToolBlocksAsync(id); },
                LayoutChanged = () => _conversationSelection?.TrackSelectionWithin(body),
            };
            panel.ViewportSource = () => SectionViewport(panel, id);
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
            _messageBlocks[id] = new(StringComparer.Ordinal);
            _virtualMessages[id] = state = new(panel);
        }
        if (!body.Children.Contains(state.Panel))
        {
            // The footer is outside the recycling window: it never unloads or reparents.
            foreach (var child in body.Children.Where(child => !ReferenceEquals(child, footer)).ToArray())
                body.Children.Remove(child);
            body.Children.Insert(0, state.Panel);
        }
        var version = MessageVersion(message);
        var input = new NativeChatRenderInput(content, steps, VisibleNativeMessageArtifacts(Items(message, "artifacts")),
            S(message, "status"), hasOlder, WaitingForModel(id, message), S(message, "error"), ShowsReasoning);
        if (state.Input?.Equivalent(input) == true) { state.Version = version; return; }
        if (state.Preparing) return;
        if (PreparesInline(input) && _conversationSelection?.IsSelecting != true)
        {
            // Small messages are laid out together with their card: nothing appears empty first and fills in later.
            var logical = BuildLogicalBlocks(message, input.Content, input.Steps, input.Artifacts, input.HasOlder, state.TextIndices,
                input.Waiting, state.PreparedSources, input.ShowReasoning);
            PublishMessageSections(id, message, input, version, state, logical);
            return;
        }
        state.Preparing = true;
        var generation = ++state.Generation;
        var owner = ConversationViewKey;
        _ = PrepareVirtualMessageAsync(id, message, input, version, generation, owner, state);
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
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => RunUiCallback("Conversation.PublishSections", () =>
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
                InvalidateMessagePresentation(id);
                return;
            }
            PublishMessageSections(id, current, input, version, state, logical);
            if (!input.Equivalent(latest)) InvalidateMessagePresentation(id);
        }));
    }

    /// <summary>Smokes: measure the former behavior, where a switch replayed the reasoning from its start.</summary>
    private bool _replayReasoningOnSwitch;

    /// <summary>
    /// When a section became known to the reader. Negative infinity means it was written before the reader could
    /// watch it: it is shown as it is. Only a section that appears while the answer is watched reveals at reading
    /// pace and fades in. Text that a display switch brings in all at once is not replayed: revealing a long
    /// reasoning from its start started a fade for every piece of it at the same time.
    /// </summary>
    internal static double KnownSinceStamp(bool firstPublication, bool joining, double now) =>
        firstPublication || joining ? double.NegativeInfinity : now;

    /// <summary>Hands the prepared sections to the message's panel. A card that waited for them appears now.</summary>
    private void PublishMessageSections(string id, JsonElement message, NativeChatRenderInput input, long version,
        VirtualMessageState state, IReadOnlyList<LogicalBlock> logical)
    {
        state.Version = version;
        state.Input = input;
        state.Blocks = logical;
        // Blocks that appear while the reader watches the answer run fade in; the first publication and blocks
        // realized later by scrolling do not.
        state.FreshKeys.Clear();
        var now = NativeTextFade.Now;
        // The publication that follows a switch of "Denkprozess anzeigen" carries the whole reasoning so far.
        var joining = state.PublishedReasoning is { } shown && shown != input.ShowReasoning && !_replayReasoningOnSwitch;
        state.PublishedReasoning = input.ShowReasoning;
        if (!joining && state.FirstPublishedAt is not null && (IsLiveAnswer(message) || JustFinished(id, message)))
            foreach (var block in logical)
                if (block.Kind != "text" && !state.KnownKeys.Contains(block.Key)) state.FreshKeys.Add(block.Key);
        state.KnownKeys.UnionWith(logical.Select(block => block.Key));
        foreach (var block in logical)
            state.KnownSince.TryAdd(block.Key, KnownSinceStamp(state.FirstPublishedAt is null, joining, now));
        state.Panel.SetRows(logical.Select(block => VirtualRow(id, message, block)).ToArray());
        var first = state.FirstPublishedAt is null;
        state.FirstPublishedAt ??= NativeTextFade.Now;
        _conversationSelection?.TrackSelectionWithin(state.Panel);
        if (first && _messageViews.TryGetValue(id, out var card) && card.View.Visibility != Visibility.Visible)
        {
            // A long message prepared off the UI thread: its card waited, complete, and now fades in.
            card.View.Visibility = Visibility.Visible;
            if (NativeTextFade.AnimationsEnabled) { NativeTextFade.FadeElement(card.View); MessagesFadedIn++; }
        }
        RefreshThinkingIndicators();
        QueueConversationLayoutProjection(ShouldFollowConversationTail);
    }

    internal static List<LogicalBlock> BuildLogicalBlocks(JsonElement message, string content,
        JsonElement[] steps, JsonElement[] artifacts, bool hasOlder, Dictionary<string, NativeTextBlockIndex> indices,
        bool waitingForModel = false, Dictionary<string, NativeStreamingMarkdown.PreparedSource>? preparedSources = null,
        bool showReasoning = false)
    {
        var result = new List<LogicalBlock>();
        var assistant = S(message, "role") == "assistant";
        // A live receipt can arrive after a newer saved one: its place in the text is its offset, not its place in
        // the list (otherwise it and its images are pushed behind the later receipt).
        if (assistant) steps = OrderNativeArtifactSteps(steps);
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
            var whole = index.Blocks.Count(block => !string.IsNullOrWhiteSpace(block.Source)) == 1;
            foreach (var block in index.Blocks)
            {
                if (string.IsNullOrWhiteSpace(block.Source)) continue;
                var blockKey = activitySlot && block.Start == 0 ? key : key + ":" + block.Start;
                NativeStreamingMarkdown.PreparedSource? prepared = null;
                if (preparedSources is not null && block.Source.Length <= 16384)
                {
                    if (!preparedSources.TryGetValue(blockKey, out prepared) || prepared.Source != block.Source)
                    {
                        preparedSources[blockKey] = prepared = NativeStreamingMarkdown.PrepareSource(block.Source);
                        NativeStreamingMarkdown.MeasureFormulas(block.Source);
                    }
                }
                result.Add(new(blockKey, "text", block.Source, offset < 0 ? offset : offset + block.Start, default,
                    // Only the first section takes the activity's place (as the whole text did when it was one block).
                    ReplacesKey: firstVisibleBlock ? replacesKey : null, OwnsActivitySlot: activitySlot && firstVisibleBlock, Prepared: prepared,
                    SpeechStepId: speechStepId, Muted: muted, Group: key, WholeText: whole));
                firstVisibleBlock = false;
            }
        }
        // One file that several steps or calls brought is shown once.
        static JsonElement[] Distinct(IEnumerable<JsonElement> files) =>
            [.. files.DistinctBy(file => S(file, "sha256") is { Length: > 0 } hash ? hash + "\n" + S(file, "fileName") : S(file, "id"))];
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
                    result.Add(new("artifacts:step:" + anchor.Key, "artifacts", "", 0, default, Distinct(anchor.Images)));
                }
                Text(activityKey ?? "text:" + offset, content[offset..next], offset, activitySlot: activityKey is not null, replacesKey);
                offset = next;
            }
            foreach (var activity in NativeActivityProjection.Build(VisibleSteps(steps, content, showReasoning),
                S(message, "status") is "streaming" or "pending", content.Length, waitingForModel, showReasoning))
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
                var files = MediaStepBundling.Parts(step)
                    .SelectMany(part => artifactGroups.Remove(S(part, "id"), out var own) ? own : []).ToArray();
                if (files.Length > 0) result.Add(new("artifacts:step:" + stepId, "artifacts", "", 0, default, Distinct(files)));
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

    /// <summary>
    /// The steps a message shows: without those another row stands for, and every run of media steps as one.
    /// </summary>
    private static IEnumerable<JsonElement> VisibleSteps(JsonElement[] steps, string content, bool showReasoning)
    {
        var receipts = steps.Where(step => S(step, "tool") is "subagent" or "subagent.completed").ToArray();
        return MediaStepBundling.Bundle(steps.Where(step => !IsDeepResearchReceipt(step)
            && !IsAcceptedSubagentManagementStep(step, receipts)
            && (S(step, "tool") != "assistant.continuation" || S(step, "status") == "completed")), content, showReasoning);
    }

    /// <summary>An assistant answer that the model is still writing: its text blocks reveal at reading pace.</summary>
    private static bool IsLiveAnswer(JsonElement message) =>
        S(message, "role") == "assistant" && S(message, "status") is "streaming" or "pending";

    // When each message was last seen streaming.
    private readonly Dictionary<string, double> _streamingSeenAt = new(StringComparer.Ordinal);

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

    /// <summary>The files of a step begin where its title does and keep a little distance to the text after them.</summary>
    private static Thickness ArtifactMargin(string key) =>
        key.StartsWith("artifacts:step:", StringComparison.Ordinal) ? new(ToolStepView.TitleOffset, 0, 0, 8) : default;

    private NativeVirtualizingBlockPanel.Row VirtualRow(string messageId, JsonElement message, LogicalBlock block)
    {
        object version = block.Kind switch
        {
            // The live flag is part of the version: completion must reach a paced block even without new text.
            "text" => (block.Text, block.Start, block.SpeechStepId, IsLiveAnswer(message), block.Muted, block.WholeText),
            "steering" => block.Text,
            "tool" or "subagent" or "continuationReceipt" or "compactionReceipt" => block.Data,
            _ => MessageVersion(message),
        };
        var files = block.Artifacts?.Length ?? 0;
        var estimate = block.Kind switch { "text" => Math.Max(38, block.Text.Length / 85d * 26 + 12),
            "steering" => Math.Max(38, block.Text.Length / 85d * 26 + 12) + 36,
            "artifacts" => ArtifactHeight(720), "header" => 18, _ => 44 };
        Func<double, double>? estimator = block.Kind switch
        {
            "text" or "steering" => width => NativeSectionEstimate.Text(block.Text, width) + (block.Kind == "steering" ? 36 : 0),
            "artifacts" => ArtifactHeight,
            _ => null,
        };
        double ArtifactHeight(double width)
        {
            var margin = ArtifactMargin(block.Key);
            return NativeArtifactLinks.EstimatedHeight(files, width - margin.Left) + margin.Bottom;
        }
        return new(block.Key, version, estimate,
            () => CreateVirtualBlock(messageId, message, block), view => UpdateVirtualBlock(view, messageId, message, block), block.ReplacesKey,
            block.Kind == "tool" && S(block.Data, "tool") == "assistant.activity" ? "thinking" : block.Kind, estimator, block.Group);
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
                // Text published with the message's first sections was written before the reader arrived, and a
                // section realized later by scrolling was written long ago: both are shown as they are. Only a section
                // that appeared while the reader watched (or whose reveal is still running) reveals at reading pace.
                var since = _virtualMessages.TryGetValue(id, out var owner)
                    ? owner.KnownSince.GetValueOrDefault(block.Key, double.NegativeInfinity) : double.NegativeInfinity;
                var showInitial = double.IsNegativeInfinity(since) || NativeTextFade.Now - since >= 1_500
                    && NativeRevealRegistry.ShownPrefix(RevealKey(id, block.Key), block.Text) < 0;
                var finishing = JustFinished(id, message);
                view = new ContentControl { Content = NativeVirtualizingTextView.CreateSourceBlock(block.Text, anchor, block.Prepared,
                        RevealKey(id, block.Key), IsLiveAnswer(message) || finishing, showInitial, block.Start),
                    Tag = anchor, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                if (finishing && ((ContentControl)view).Content is NativeStreamingMarkdown finishingMarkdown) finishingMarkdown.IsLive = false;
                if (((ContentControl)view).Content is NativeStreamingMarkdown createdMarkdown) createdMarkdown.Muted = block.Muted;
                break;
            case "steering": view = CreateSteeringPromptView(id, message, block.Data); break;
            case "artifacts":
                view = new NativeArtifactLinks(block.Artifacts ?? [], Guid.TryParse(id, out var guid) ? guid : null) { Margin = ArtifactMargin(block.Key) };
                break;
            case "subagent":
                var lifecycle = new SubagentLifecycleView(SubagentPlanetFor);
                lifecycle.SubagentRequested += async agent => { if (_subagents.TryGetValue(agent, out var child)) await ActivateSubagentTabAsync(child); };
                view = lifecycle;
                break;
            case "tool":
                var toolState = _virtualMessages[id];
                // A step the reader opened stays open when it is realized again.
                var expanded = toolState.ExpandedSteps.GetValueOrDefault(block.Key);
                var tool = new ToolStepView(expanded)
                {
                    OpenDetails = () => OpenToolTabAsync(id, S(block.Data, "id")),
                    LoadDetails = () => LoadStepDetailsAsync(id, block.Data), ScrollOwner = ConversationScroll,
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
        return wrap && block.OwnsActivitySlot ? new ActivitySlotView { Content = view, MinHeight = SlotMinHeight(block) } : view;
    }

    /// <summary>
    /// An activity's place keeps at least the activity row's height. A text that took it over keeps it only while it
    /// is one section: a longer text is taller anyway, and its first section is not stretched.
    /// </summary>
    private static double SlotMinHeight(LogicalBlock block) => block.Kind == "text" && !block.WholeText ? 0 : ActivitySlotView.RowHeight;

    private void UpdateVirtualBlock(FrameworkElement view, string id, JsonElement message, LogicalBlock block)
    {
        if (view is ActivitySlotView slot)
        {
            slot.MinHeight = SlotMinHeight(block);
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
                tool.LoadDetails = () => LoadStepDetailsAsync(id, block.Data);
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


    /// <summary>
    /// Where the reader looks, relative to a message's sections: the drawn viewport top (the scroll offset and a held
    /// correction) minus the panel's place in the content from the arrangement. A card that was never arranged starts
    /// after the cards before it (their arranged place, or their measured height when they are new as well).
    /// </summary>
    private Windows.Foundation.Rect? SectionViewport(NativeVirtualizingBlockPanel panel, string id)
    {
        if (!_messageViews.TryGetValue(id, out var entry) || entry.View.Visibility != Visibility.Visible
            || !MessagesPanel.Children.Contains(entry.View) || !IsWithin(panel, entry.View)) return null;
        try
        {
            var card = entry.View;
            double top;
            if (Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(card).Height > 0) top = ContentY(panel);
            else
            {
                top = 0;
                for (var index = MessagesPanel.Children.IndexOf(card) - 1; index >= 0; index--)
                {
                    if (MessagesPanel.Children[index] is not FrameworkElement sibling || sibling.Visibility != Visibility.Visible) continue;
                    if (Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(sibling).Height > 0)
                    {
                        top += ContentY(sibling) + sibling.ActualHeight + MessagesPanel.Spacing;
                        break;
                    }
                    top += sibling.DesiredSize.Height + MessagesPanel.Spacing;
                }
            }
            return new Windows.Foundation.Rect(0, DrawnViewportTop - top, Math.Max(1, ConversationScroll.ViewportWidth),
                Math.Max(1, ConversationScroll.ViewportHeight));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { return null; }
    }

    private void RefreshVirtualConversationViewport()
    {
        foreach (var (id, state) in _virtualMessages)
            if (DisplayMessages.ContainsKey(id)) state.Panel.QueueRefresh();
    }
}
