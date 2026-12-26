using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Missum.App.Controls;
using Missum.App.Services;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private readonly Dictionary<string, Dictionary<string, FrameworkElement>> _messageBlocks = new(StringComparer.Ordinal);

    private long _lastHeaderSecond = -1;

    private void UpdateRunDurations()
    {
        var second = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_lastHeaderSecond == second) return;
        if (_conversationSelection?.IsSelecting == true) return;
        _lastHeaderSecond = second;
        EnforceInactiveProjectionBudget();
        foreach (var (id, blocks) in _messageBlocks)
            if (blocks.TryGetValue("header", out var header) && DisplayMessages.TryGetValue(id, out var message)
                && S(message, "status") is "streaming" or "pending")
                UpdateMessageHeader(header, message);
        RefreshContextDisplay();
        RefreshThinkingIndicators(refreshTokens: true);
        RefreshChatNotices();
        RefreshContinuationSteps();
    }

    private void UpdateMessageHeader(FrameworkElement header, JsonElement message)
    {
        var start = MessageCreatedAt(message);
        if (start == DateTimeOffset.MinValue) return;
        var active = S(message, "status") is "streaming" or "pending";
        var end = active ? DateTimeOffset.UtcNow : DateTimeOffset.TryParse(S(message, "updatedAt"), out var finished) ? finished : start;
        var duration = FormatMessageDuration(MessageActiveDuration(message, end), afterSince: active);
        var text = active
            ? NativeText.Format("In Bearbeitung seit {0}", "Working for {0}", duration)
            : NativeText.Format("{0} · {1} lang gearbeitet", "{0} · {1} of work",
                start.ToLocalTime().ToString(NativeText.Select("dd.MM.yyyy · HH:mm 'Uhr'", "MMM d, yyyy · h:mm tt"),
                    NativeText.FormatCulture), duration);
        if (active && (header.Tag is not double displayedTokens || displayedTokens != DisplayContextUsed)) header.Tag = DisplayContextUsed;
        var label = (TextBlock)((StackPanel)header).Children[0];
        if (label.Text != text) label.Text = text;
    }

    private void UpdateMessageBlocks(string messageId, JsonElement message, StackPanel panel)
    {
        // The message owns its footer, independently of mutable/recycled content.
        // Keep its visual parent and controls throughout streaming and virtualization.
        var messageActions = MessageActionsFor(messageId, message);
        if (!panel.Children.Contains(messageActions)) panel.Children.Add(messageActions);
        if (IsLiveAnswer(message)) _streamingSeenAt[messageId] = NativeTextFade.Now;
        // Every message, short or long, is one list of sections: it never switches between two presentations.
        UpdateMessageSections(messageId, message, panel, messageActions);
        UpdatePlanInteraction(messageId, message, panel, messageActions);
    }

    private sealed class ActivitySlotView : ContentControl
    {
        /// <summary>The height of an activity row: its place never gets shorter while it changes.</summary>
        internal const double RowHeight = 32;

        public ActivitySlotView() { HorizontalContentAlignment = HorizontalAlignment.Stretch; MinHeight = RowHeight; }
    }

    /// <summary>
    /// What a realized section shows: the row without its activity slot (the place a live activity, tool or answer
    /// keeps) and without the plain host of a text section.
    /// </summary>
    private static FrameworkElement BlockContent(FrameworkElement view)
    {
        if (view is ActivitySlotView { Content: FrameworkElement slotted }) view = slotted;
        return view.GetType() == typeof(ContentControl) && ((ContentControl)view).Content is FrameworkElement hosted ? hosted : view;
    }

    /// <summary>The content of a message's realized section, or null while it is not realized.</summary>
    private FrameworkElement? MessageBlock(string messageId, string key) =>
        _messageBlocks.TryGetValue(messageId, out var blocks) && blocks.TryGetValue(key, out var view) ? BlockContent(view) : null;

    /// <summary>
    /// The place of a realized section among the realized sections of its message, in reading order; -1 while it is
    /// not realized (smokes).
    /// </summary>
    private int MessageBlockIndex(string messageId, string key)
    {
        if (!_virtualMessages.TryGetValue(messageId, out var state)
            || !_messageBlocks.TryGetValue(messageId, out var blocks) || !blocks.TryGetValue(key, out var view)) return -1;
        var realized = state.Panel.RealizedViews;
        for (var index = 0; index < realized.Count; index++)
            if (ReferenceEquals(realized[index], view)) return index;
        return -1;
    }

    /// <summary>The keys of a message's realized sections in reading order (smoke diagnostics).</summary>
    private string MessageBlockKeys(string messageId) => !_virtualMessages.TryGetValue(messageId, out var state) ? ""
        : string.Join(" | ", state.Panel.RealizedViews.Select(view => state.Panel.KeyOf(view) ?? "?"))
            + $" ({state.Panel.RealizedCount}/{state.Panel.LogicalCount})";

    /// <summary>The contents of all realized sections of a message.</summary>
    private FrameworkElement[] MessageBlockContents(string messageId) =>
        _messageBlocks.TryGetValue(messageId, out var blocks) ? blocks.Values.Select(BlockContent).ToArray() : [];

    private static JsonElement[] VisibleNativeMessageArtifacts(JsonElement[] artifacts)
    {
        var unique = artifacts.Where(artifact => Guid.TryParse(S(artifact, "id"), out var id) && id != Guid.Empty)
            .DistinctBy(artifact => Guid.Parse(S(artifact, "id"))).ToArray();
        var replaced = unique.Where(artifact => string.Equals(S(ResearchObject(artifact, "metadata"), "role"), "original", StringComparison.OrdinalIgnoreCase))
            .Select(artifact => S(ResearchObject(artifact, "metadata"), "replacesArtifactId"))
            .Where(id => Guid.TryParse(id, out _)).Select(Guid.Parse).ToHashSet();
        // A snapshot can briefly carry both the recovered original and its
        // legacy thumbnail. Their explicit relationship prevents a second card.
        return unique.Where(artifact => !replaced.Contains(Guid.Parse(S(artifact, "id")))
            || !string.Equals(S(ResearchObject(artifact, "metadata"), "role"), "thumbnail", StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static bool TryNativeStepOffset(JsonElement step, out int offset)
    {
        offset = 0;
        return step.ValueKind == JsonValueKind.Object && step.TryGetProperty("contentOffset", out var position)
            && position.ValueKind == JsonValueKind.Number && position.TryGetInt32(out offset) && offset >= 0;
    }

    private static JsonElement[] OrderNativeArtifactSteps(JsonElement[] steps)
    {
        // Live receipts can be appended after newer persisted receipts. Sort
        // only positioned slots, so their offsets cannot be clamped forward by
        // an unrelated later receipt. Unpositioned slots and offset ties retain
        // their existing order; no chronology is invented for unknown offsets.
        var positioned = steps.Select((step, index) => (Step: step, Index: index,
            Offset: TryNativeStepOffset(step, out var offset) ? (int?)offset : null))
            .Where(item => item.Offset is not null).ToArray();
        if (positioned.Length < 2) return steps;
        var sorted = positioned.OrderBy(item => item.Offset).ThenBy(item => item.Index).ToArray();
        var result = steps.ToArray();
        for (var index = 0; index < positioned.Length; index++) result[positioned[index].Index] = sorted[index].Step;
        return result;
    }

    private sealed class ToolStepView : Grid
    {
        /// <summary>Where the title begins: after the padding, the icon and the gap to it.</summary>
        internal const double TitleOffset = 28;
        internal Func<Task<bool>>? LoadDetails { get; set; }
        internal ScrollViewer? ScrollOwner { get; set; }
        internal Func<bool>? PinSelection { get; set; }
        internal Action<Action>? Project { get; set; }
        internal Action? DisclosureInvoked { get; set; }
        private NativeVirtualizingTextView? _largeReasoning;
        private bool _loadingDetails;
        private bool _detailsInViewport;
        internal event Action<string>? SubagentRequested;
        internal Func<Task<bool>>? OpenResearch { get; set; }
        internal Func<JsonElement, ResearchHeaderPresentation>? ResearchHeader { get; set; }
        internal Func<Task>? OpenDetails { get; set; }
        internal string HeaderTitle => _title.Text;
        private bool _detailsOnly;
        internal void ShowHeaderOnly(JsonElement step)
        {
            _detailsOnly = false;
            SetExpanded(false);
            Update(step);
        }
        internal void ShowDetailsOnly(JsonElement step)
        {
            _detailsOnly = true;
            Update(step);
            _toggle.Visibility = _activityHeader.Visibility = Visibility.Collapsed;
            _details.Margin = new(0);
            _details.Visibility = Visibility.Visible;
            if (IsTrue(step, "detailsDeferred")) _ = LoadDetailsAsync(force: true);
            else RenderDetails();
        }
        internal Func<bool>? CanOpenResearch { get; set; }
        internal Task? NavigationTask { get; private set; }
        internal event Action<bool>? ExpansionChanged;
        private readonly TextBlock _title = new() { FontSize = 14, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _added = new() { FontSize = 13, Foreground = ThemeBrush("MissumSuccessBrush", 160) };
        private readonly TextBlock _removed = new() { FontSize = 13, Foreground = ThemeBrush("MissumDangerBrush", 160) };
        private readonly StackPanel _counts = new() { Orientation = Orientation.Horizontal, Spacing = 7, Visibility = Visibility.Collapsed };
        private readonly FontIcon _chevron = new() { Glyph = "\uE76C", FontSize = 10, Foreground = NativeIconPalette.BrushFor("navigation") };
        private readonly TextBlock _status = new();
        private readonly FontIcon _compactIcon = new() { Glyph = "\uE70F", FontSize = 14, Foreground = ToolGlyphBrush("tool", ""), VerticalAlignment = VerticalAlignment.Center };
        private NativeSubagentAvatar? _researchIcon;
        private readonly Grid _headerRow = new() { ColumnSpacing = 8 };
        private JsonElement _step;
        private string _diff = "";
        private bool _detailsDirty;
        private bool _initiallyExpanded;
        internal bool DefaultExpanded { get => _initiallyExpanded; set => _initiallyExpanded = value; }
        internal bool IsExpanded => _details.Visibility == Visibility.Visible;
        private bool _reasoning;
        private readonly StackPanel _details = new() { Spacing = 8, Visibility = Visibility.Collapsed };
        private readonly Button _toggle;
        private bool _hasStep;
        private string _label = "";
        private string _filePath = "";
        private string _summary = "";
        private bool _fileMutation;
        private bool _running;
        private bool _hasCounts;
        private bool _activity;
        internal bool IsActivity => _activity;
        internal string ActivityLabel => _thinkingLabel.Text;
        internal bool HasActivityDisclosure => _toggle.Visibility == Visibility.Visible;
        /// <summary>The icon the step shows: that of its activity row, or of its header row (smokes).</summary>
        internal FontIcon HeaderIcon => _activity ? _activityHeader.Children.OfType<FontIcon>().First() : _compactIcon;
        private readonly TextBlock _thinkingLabel = new() { Text = NativeText.Get(NativeChatActivityState.DefaultThinkingLabel), FontSize = 14,
            Foreground = ThemeBrush("MissumMutedTextBrush", 160), VerticalAlignment = VerticalAlignment.Center };
        internal void SetThinkingLabel(string label)
        {
            if (NativeText.IsEnglish && label.StartsWith("Denke nach · ", StringComparison.Ordinal)
                && label.EndsWith("% verarbeitet", StringComparison.Ordinal))
                label = "Thinking · " + label["Denke nach · ".Length..^" verarbeitet".Length] + " processed";
            else label = NativeText.Get(label);
            if (_activity && _thinkingLabel.Text != label) _thinkingLabel.Text = label;
        }
        private readonly StackPanel _activityHeader = new() { Orientation = Orientation.Horizontal, Spacing = 8,
            Margin = new(6, 5, 6, 5), Visibility = Visibility.Collapsed };
        private Microsoft.UI.Xaml.Media.Animation.Storyboard? _shimmer;
        private void UpdateShimmer()
        {
            _shimmer?.Stop();
            _thinkingLabel.Opacity = 1;
            if (!_activity || !_running || !IsLoaded || !_detailsInViewport) return;
            _shimmer ??= CreateShimmer();
            _shimmer.Begin();
        }
        private Microsoft.UI.Xaml.Media.Animation.Storyboard CreateShimmer()
        {
            var animation = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = .42, To = 1,
                Duration = TimeSpan.FromSeconds(1.25), AutoReverse = true,
                RepeatBehavior = Microsoft.UI.Xaml.Media.Animation.RepeatBehavior.Forever, EnableDependentAnimation = false };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, _thinkingLabel);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, "Opacity");
            var story = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            story.Children.Add(animation);
            return story;
        }

        public ToolStepView(bool initiallyExpanded = false)
        {
            _initiallyExpanded = initiallyExpanded;
            var row = _headerRow;
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(_compactIcon);
            Grid.SetColumn(_title, 1); row.Children.Add(_title);
            _counts.Children.Add(_added); _counts.Children.Add(_removed);
            Grid.SetColumn(_counts, 2); row.Children.Add(_counts);
            Grid.SetColumn(_chevron, 3); row.Children.Add(_chevron);
            _toggle = new Button { Content = row, HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new(6, 5, 6, 5), BorderThickness = new(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            _toggle.Click += async (_, _) =>
            {
                if (IsResearchNavigation)
                {
                    NavigationTask = OpenResearch?.Invoke() ?? Task.FromResult(false);
                    await NavigationTask;
                }
                else if (OpenDetails is not null)
                {
                    NavigationTask = OpenDetails();
                    await NavigationTask;
                }
            };
            var content = new StackPanel { Spacing = 10 };
            _details.Margin = new(24, 0, 0, 4);
            _activityHeader.Children.Add(new FontIcon { Glyph = ToolIconGlyph("research"), FontSize = 14,
                Foreground = ToolGlyphBrush("research", "assistant.reasoning"), VerticalAlignment = VerticalAlignment.Center });
            _activityHeader.Children.Add(_thinkingLabel);
            content.Children.Add(_activityHeader);
            content.Children.Add(_toggle); content.Children.Add(_details);
            Loaded += (_, _) => UpdateShimmer();
            Unloaded += (_, _) => { _shimmer?.Stop(); _thinkingLabel.Opacity = 1; };
            Children.Add(content);
            EffectiveViewportChanged += (sender, args) =>
            {
                var viewport = args.EffectiveViewport;
                _detailsInViewport = viewport.Width > 0 && viewport.Height > 0
                    && viewport.Right > 0 && viewport.Bottom > 0 && viewport.X < ActualWidth && viewport.Y < ActualHeight;
                UpdateShimmer();
                if (_detailsInViewport && IsExpanded && IsTrue(_step, "detailsDeferred")) _ = LoadDetailsAsync();
            };
        }

        internal void SetExpanded(bool expanded, bool forceDetails = true)
        {
            if (_activity || IsResearchNavigation) { _details.Visibility = Visibility.Collapsed; UpdateHeader(); return; }
            var changed = IsExpanded != expanded;
            _details.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            if (expanded && IsTrue(_step, "detailsDeferred")) _ = LoadDetailsAsync(force: forceDetails);
            else if (expanded) RenderDetails();
            else { _details.Children.Clear(); _largeReasoning = null; _detailsDirty = true; }
            UpdateHeader();
            if (changed) ExpansionChanged?.Invoke(expanded);
        }

        public void Update(JsonElement step, int number = 1)
        {
            if (_step.Equals(step))
            {
                if (S(step, "tool") == "web.deepResearch") UpdateHeader();
                return;
            }
            var firstUpdate = !_hasStep || S(_step, "id") != S(step, "id");
            // Stable receipt identity is sufficient: a changed JsonElement must
            // be projected even if it has no timestamp or its text length stays
            // the same. Never duplicate a megabyte reasoning/output as raw JSON.
            _hasStep = true;
            var wasActivity = _activity;
            _activity = S(step, "tool") is "assistant.activity" or "assistant.reasoning" or "assistant.progress";
            _running = S(step, "status") is "running" or "pending";
            _activityHeader.Visibility = _activity ? Visibility.Visible : Visibility.Collapsed;
            _toggle.Visibility = _activity || _detailsOnly ? Visibility.Collapsed : Visibility.Visible;
            UpdateShimmer();
            _step = step;
            if (_activity)
            {
                _details.Visibility = Visibility.Collapsed;
                _details.Children.Clear();
                return;
            }
            if (wasActivity) firstUpdate = true;
            _detailsDirty = true;
            var tool = S(step, "tool");
            _fileMutation = tool is "coding.write" or "coding.edit" or "coding.undo";
            _label = NativeText.Get(tool switch {
                "subagent" => "Subagent", "subagent.wait" => "Subagent-Ergebnis",
                Missum.Ai.Contracts.SubagentTools.Spawn or Missum.Ai.Contracts.FormerAgents.RunTool =>
                    SubagentPresentation.StepLabel(tool, S(ReadMetadata(S(step, "inputJson")), "agent")),
                "coding.read" => "Datei lesen", "coding.write" or "coding.edit" or "coding.undo" => "Datei bearbeiten",
                "coding.command" => "Befehl ausgeführt", "coding.list" => "Dateien aufgelistet", "coding.search" => "Dateien durchsucht",
                "coding.gitDiff" => "Änderungen geprüft", "coding.updatePlan" => NativeWorkingPlanProjection.ReceiptTitle(step), "assistant.reasoning" => "Denkprozess",
                // Document receipts carry their own readable titles inside the tab; the card and the
                // tool tab still need a human name instead of the raw machine tool id.
                "document.read" => "Dokument lesen", "documents.list" => "Dokumente aufgelistet",
                "document.search" or "documents.search" => "Dokument durchsucht", "documents.readPages" => "Seiten gelesen",
                "research.code.write" => "Python-Datei vorbereiten", "research.code.execute" => "Python-Analyse ausführen",
                "research.code.test" => "Berechnung prüfen", "research.code.benchmark" => "Berechnung vergleichen",
                "research.deliverables.verify" => "Forschungsergebnisse prüfen",
                "research.read" => "Forschungsstand lesen", "research.update" => "Forschungsstand ergänzen",
                "research.plan" => "Recherche planen", "research.synthesize" => "Rechercheergebnis aufarbeiten",
                "research.skeptic" => "Ergebnisse kritisch prüfen", "research.verify" => "Belege bewerten",
                "research.model" => "Recherche bearbeiten", "research.operation" => "Rechercheauftrag",
                "math.formalProof" => "Lean-Beweis prüfen", "assistant.progress" => "Fortschritt",
                "process.status" => "Prozessstatus", "process.output" => "Prozessausgabe",
                "process.stop" => "Prozess stoppen", "process.wait" => "Auf Hintergrundprozess warten",
                "context.compact" => CompactionReceiptLabel(step),
                "assistant.continuation" => S(step, "status") switch
                {
                    "completed" => "Lauf fortgesetzt", "failed" or "denied" => "Fortsetzen fehlgeschlagen",
                    "cancelled" or "interrupted" => "Fortsetzung abgebrochen", _ => "Fortsetzung wird vorbereitet",
                },
                "web.search" => "Websuche", "web.fetch" => "Webseite lesen", "web.deepResearch" => "Deep Research",
                "image.generate" => "Bild erstellen", "image.edit" => "Bild bearbeiten", "video.generate" => "Video erstellen",
                "media.analyze" or "media.inspect" => "Medien analysieren", "image.input" => "Medien laden",
                "computer.observe" or "computer.act" => "Computer-Use",
                Missum.Ai.Contracts.MemoryNoteToolContract.Name => "Gedächtnis",
                Missum.Ai.Contracts.SessionMemoryToolContract.Name => "Frühere Chats durchsuchen",
                _ => S(step, "label", tool) });
            _running = S(step, "status") is "running" or "pending";
            var iconKey = ToolStepIconKey(tool);
            _compactIcon.Glyph = ToolIconGlyph(iconKey);
            _compactIcon.Foreground = ToolGlyphBrush(iconKey, tool);
            _reasoning = tool == "assistant.reasoning";
            _status.Text = NativeText.Get(S(step, "status") switch { "completed" => "Abgeschlossen", "failed" => "Fehlgeschlagen", "denied" => "Abgelehnt", "cancelled" => "Abgebrochen", "interrupted" => "Unterbrochen", "steered" => "Umgelenkt", "pending" => "Wartet", _ => "In Bearbeitung" });
            if (IsResearchNavigation)
            {
                // This receipt opens the real research transcript. Its nested
                // operations use the same normal message/tool renderer there.
                _details.Visibility = Visibility.Collapsed;
                _filePath = _diff = _summary = ""; _hasCounts = false;
                UpdateHeader(); return;
            }
            if (firstUpdate) _details.Visibility = _detailsOnly || _initiallyExpanded ? Visibility.Visible : Visibility.Collapsed;
            if (IsTrue(step, "detailsDeferred"))
            {
                _filePath = _diff = "";
                _hasCounts = false;
                _summary = "";
                // Header metadata is intentionally independent of the lazy
                // code/output bodies, including receipts loaded from history.
                if (step.TryGetProperty("displayHeader", out var headerJson)
                    && headerJson.ValueKind == JsonValueKind.Object
                    && headerJson.Deserialize<ToolStepDisplayHeader>(JsonOptions) is { Version: AssistantToolStepHeaders.CurrentVersion } header)
                {
                    _filePath = header.FilePath ?? "";
                    _summary = tool == "coding.updatePlan" ? "" : header.Summary ?? "";
                    if (tool is Missum.Ai.Contracts.SubagentTools.Spawn or Missum.Ai.Contracts.FormerAgents.RunTool)
                    {
                        if (header.Agent is not null) _label = SubagentPresentation.StepLabel(tool, header.Agent);
                        AppendSummary(SubagentPresentation.StepFacts(tool, header.Agent, header.Access, header.Mode));
                    }
                    if (_fileMutation && header.AddedLines is { } added && header.RemovedLines is { } removed)
                    {
                        _hasCounts = true;
                        _added.Text = $"+{added:N0}";
                        _removed.Text = $"−{removed:N0}";
                    }
                }
                if (IsExpanded) _ = LoadDetailsAsync();
                UpdateHeader();
                return;
            }
            if (_reasoning)
            {
                _filePath = _diff = _summary = "";
                _hasCounts = false;
                if (_running) _status.Text = NativeText.Get("Denkt nach");
                if (IsExpanded) RenderDetails();
                UpdateHeader();
                return;
            }
            var detail = S(step, "detail", S(step, "explanation"));
            var diffs = Regex.Matches(detail, @"```diff\s*\n(?<diff>[\s\S]*?)(?:```|\z)", RegexOptions.CultureInvariant);
            var output = ReadMetadata(S(step, "outputJson"));
            var diff = diffs.Count > 0 ? diffs[^1].Groups["diff"].Value : "";
            if (diff.Length == 0 && output.ValueKind == JsonValueKind.Object && output.TryGetProperty("diff", out var storedDiff))
                diff = storedDiff.ValueKind == JsonValueKind.String ? storedDiff.GetString() ?? "" : S(storedDiff, "stdout");
            var hasDiff = diff.Length > 0;
            _filePath = Regex.Match(detail, @"(?m)^Datei:\s*(.+)$", RegexOptions.CultureInvariant).Groups[1].Value.Trim();
            if (_filePath.Length == 0) _filePath = S(output, "path", S(output, "file"));
            if (_filePath.Length == 0) _filePath = S(ReadMetadata(S(step, "inputJson")), "path");
            if (_filePath.Length == 0 && hasDiff) _filePath = DiffPath(diff);
            _hasCounts = false;
            if (_fileMutation && hasDiff && !IsTrue(output, "diffTruncated") && !IsTrue(output, "isBinary")
                && UnifiedDiffCounts(diff) is { } counts)
            {
                _hasCounts = true;
                _added.Text = $"+{counts.Added:N0}";
                _removed.Text = $"−{counts.Removed:N0}";
            }
            _diff = diff;
            var input = ReadMetadata(S(step, "inputJson"));
            // A receipt made of several steps brings its own summary.
            _summary = MediaStepBundling.IsJoined(step) ? S(step, "summary")
                : AssistantToolStepHeaders.Summary(tool, input, output, _filePath);
            AppendSummary(SubagentPresentation.StepFacts(tool, S(output, "agent", S(input, "agent")),
                S(output, "access", S(input, "access")), S(output, "mode")));
            if (_details.Visibility == Visibility.Visible) RenderDetails();
            // Updates never change the user's fold state or open a completed file operation automatically.
            UpdateHeader();
        }

        private void AppendSummary(string facts)
        {
            if (facts.Length > 0) _summary += (_summary.Length > 0 ? " · " : "") + facts;
        }

        private async Task LoadDetailsAsync(bool force = false)
        {
            if (_loadingDetails || LoadDetails is null || !IsExpanded || !force && !_detailsInViewport) return;
            _loadingDetails = true;
            var requestedAt = S(_step, "updatedAt");
            var requestedStatus = S(_step, "status");
            if (S(_step, "tool") == "math.formalProof" && !_running) _leanSourceRequested = true;
            // A newer receipt may need a refresh while this detail is being
            // read. Retain its height and controls until replacement arrives.
            if (_details.Children.Count == 0)
                _details.Children.Add(new TextBlock { Text = NativeText.Get("Werkzeugschritt wird geladen …"), FontSize = 14,
                    Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap });
            try
            {
                if (!await LoadDetails() && IsExpanded)
                {
                    _details.Children.Clear();
                    _details.Children.Add(new TextBlock { Text = NativeText.Get("Details konnten nicht geladen werden. Den Werkzeug-Tab zum Wiederholen erneut öffnen."), TextWrapping = TextWrapping.Wrap });
                }
            }
            finally
            {
                _loadingDetails = false;
                if (_leanSourceRequested && !IsTrue(_step, "detailsDeferred") && IsExpanded)
                { _detailsDirty = true; RenderDetails(); }
                // A result for A may be rejected because B streamed in while
                // the request was pending. Fetch B even if no further tick
                // arrives; unchanged failures must not create a retry loop.
                if (IsExpanded && IsTrue(_step, "detailsDeferred")
                    && (S(_step, "updatedAt") != requestedAt || S(_step, "status") != requestedStatus))
                    _ = LoadDetailsAsync(force);
            }
        }

        private void UpdateHeader()
        {
            var expanded = _details.Visibility == Visibility.Visible;
            var isPlan = S(_step, "tool") == "coding.updatePlan";
            // A Computer-Use row is often longer than the window is wide: that its step failed stands where it is always seen.
            var failed = S(_step, "status") is "failed" or "denied" or "cancelled" or "interrupted";
            var failedFirst = failed && S(_step, "tool") is "computer.observe" or "computer.act";
            _title.Text = _label + (failedFirst ? " · " + _status.Text : "") + (!isPlan && _summary.Length > 0 ? " · " + _summary : "");
            var research = S(_step, "tool") == "web.deepResearch";
            _compactIcon.Visibility = research ? Visibility.Collapsed : Visibility.Visible;
            if (research)
            {
                var presentation = ResearchHeader?.Invoke(_step);
                var agentId = presentation?.AgentId ?? "deep-research:" + S(_step, "id");
                if (_researchIcon is null)
                {
                    _researchIcon = SubagentIcon(agentId, 14, presentation?.PlanetIndex);
                    _headerRow.Children.Add(_researchIcon);
                }
                _researchIcon.SetAgentId(agentId, presentation?.PlanetIndex);
                _researchIcon.Visibility = Visibility.Visible;
                if (presentation is not null) _title.Text = presentation.Title;
            }
            else if (_researchIcon is not null) _researchIcon.Visibility = Visibility.Collapsed;
            if (_running && !_title.Text.EndsWith('…')) _title.Text += " …";
            if (failed && !failedFirst && !isPlan && S(_step, "tool") != "context.compact") _title.Text += " · " + _status.Text;
            _counts.Visibility = _fileMutation && _hasCounts ? Visibility.Visible : Visibility.Collapsed;
            _title.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            _title.Foreground = ThemeBrush("MissumMutedTextBrush", 160);
            _chevron.Glyph = "\uE76C";
            var plan = isPlan && NativeWorkingPlanProjection.OpensCurrentPlan(_step);
            ToolTipService.SetToolTip(_toggle, IsResearchNavigation ? _title.Text + "\nDeep-Research-Tab öffnen"
                : plan ? "Aktuellen Arbeitsplan öffnen" : _title.Text);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_toggle,
                _title.Text + (_counts.Visibility == Visibility.Visible ? " " + _added.Text + " " + _removed.Text : "")
                + (IsResearchNavigation ? ", Recherchearbeit öffnen" : plan ? ", Arbeitsplan öffnen" : ", Werkzeugdetails im Tab öffnen"));
        }

        private bool IsResearchNavigation => S(_step, "tool") == "web.deepResearch"
            && OpenResearch is not null && CanOpenResearch?.Invoke() != false;

        internal void RefreshResearchNavigation()
        {
            if (S(_step, "tool") != "web.deepResearch") return;
            if (IsResearchNavigation) { _details.Visibility = Visibility.Collapsed; _details.Children.Clear(); }
            UpdateHeader();
        }

        private bool _leanSourceRequested;

        private void RenderDetails()
        {
            if (IsTrue(_step, "detailsDeferred")) { _ = LoadDetailsAsync(); return; }
            if (!_detailsDirty) return;
            _detailsDirty = false;
            if (_reasoning || S(_step, "tool") == "assistant.continuation")
            {
                var text = S(_step, "detail", S(_step, "explanation"));
                if (text.Length > 8192 && ScrollOwner is { } scroll)
                {
                    if (_largeReasoning is null)
                    {
                        _largeReasoning = new NativeVirtualizingTextView(scroll, PinSelection, Project);
                        _details.Children.Clear(); _details.Children.Add(_largeReasoning);
                    }
                    _largeReasoning.UpdateText(text);
                    return;
                }
                _largeReasoning = null;
                if (_details.Children.FirstOrDefault() is NativeStreamingMarkdown existing) existing.UpdateText(text);
                else { _details.Children.Clear(); _details.Children.Add(new NativeStreamingMarkdown(text)); }
                return;
            }
            _details.Children.Clear();
            var input = ReadMetadata(S(_step, "inputJson"));
            var output = ReadMetadata(S(_step, "outputJson"));
            var tool = S(_step, "tool");
            if (tool == "math.formalProof" && !_leanSourceRequested && LoadDetails is not null
                && !_running && S(input, "source").Length == 0)
            {
                _leanSourceRequested = true;
                _ = LoadDetailsAsync(force: true);
                return;
            }
            _details.Children.Add(new NativeToolResultView(MediaStepBundling.IsJoined(_step)
                ? MediaStepBundling.Shown(_step).SelectMany(static part => NativeToolResultFormatter.Receipt(S(part, "tool"),
                    ReadMetadata(S(part, "inputJson")), ReadMetadata(S(part, "outputJson")), S(part, "status"), detail: S(part, "detail")))
                : NativeToolResultFormatter.Receipt(tool, input, output, S(_step, "status"), _filePath, _diff, S(_step, "detail")), embedded: _detailsOnly));
            if (tool is "subagent" or "subagent.spawn" or "subagent.wait" or Missum.Ai.Contracts.FormerAgents.RunTool)
            {
                var agentId = S(output, "agentId", S(input, "agentId", S(_step, "agentId")));
                if (agentId.Length > 0 && SubagentRequested is not null)
                {
                    var open = new Button { Content = NativeText.Get("Subagent öffnen"), HorizontalAlignment = HorizontalAlignment.Left };
                    open.Click += (_, _) => SubagentRequested?.Invoke(agentId);
                    _details.Children.Add(open);
                }
            }
        }

        internal static string ToolSummary(string tool, JsonElement input, JsonElement output)
            => AssistantToolStepHeaders.Summary(tool, input, output);

        internal static JsonElement ReadMetadata(string json)
        {
            if (json.Length == 0) return default;
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : default;
            }
            catch (JsonException) { return default; }
        }

        private static bool IsTrue(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(property, out var flag) && flag.ValueKind == JsonValueKind.True;

        private static string DiffPath(string diff)
        {
            foreach (var prefix in new[] { "+++ ", "--- " })
                foreach (var line in diff.ReplaceLineEndings("\n").Split('\n'))
                    if (line.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        var path = line[prefix.Length..].Split('\t')[0].Trim('"');
                        if (path == "/dev/null") continue;
                        return path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;
                    }
            return "";
        }

        private static (long Added, long Removed)? UnifiedDiffCounts(string diff)
        {
            long added = 0, removed = 0, oldRemaining = 0, newRemaining = 0;
            var hasHunk = false;
            foreach (var line in diff.ReplaceLineEndings("\n").Split('\n'))
            {
                // A proposal consisting only of +/- lines has no Git hunk and is not a measured change.
                var hunk = Regex.Match(line, @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant);
                if (hunk.Success)
                {
                    if (oldRemaining != 0 || newRemaining != 0) return null;
                    if (!long.TryParse(hunk.Groups[2].Success ? hunk.Groups[2].Value : "1", NumberStyles.None, CultureInfo.InvariantCulture, out oldRemaining)
                        || !long.TryParse(hunk.Groups[4].Success ? hunk.Groups[4].Value : "1", NumberStyles.None, CultureInfo.InvariantCulture, out newRemaining)) return null;
                    hasHunk = true;
                    continue;
                }
                if (line.StartsWith("Binary files ", StringComparison.Ordinal) || line.StartsWith("GIT binary patch", StringComparison.Ordinal)) return null;
                if (line.StartsWith("\\ No newline", StringComparison.Ordinal)) continue;
                if (oldRemaining == 0 && newRemaining == 0) continue;
                if (line.StartsWith('+')) { if (newRemaining == 0) return null; added++; newRemaining--; }
                else if (line.StartsWith('-')) { if (oldRemaining == 0) return null; removed++; oldRemaining--; }
                else if (line.StartsWith(' '))
                {
                    if (oldRemaining == 0 || newRemaining == 0) return null;
                    oldRemaining--; newRemaining--;
                }
                else return null;
            }
            return hasHunk && oldRemaining == 0 && newRemaining == 0 ? (added, removed) : null;
        }
    }
}
