using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private readonly Dictionary<string, NativeSubagentState> _subagents = new(StringComparer.Ordinal);
    private long _subagentObservationOrder;
    private long _subagentProjectionAccessOrder;
    private long _subagentActivationGeneration;
    private readonly Dictionary<string, double> _conversationOffsets = new(StringComparer.Ordinal);
    private string? _activeSubagentId;
    private string? _parentComposerDraft;
    private string? _parentComposerPlaceholder;
    private string? _subagentOverlaySignature;
    private Button? _subagentSummaryButton;
    private StackPanel? _subagentSummaryIcons;
    private TextBlock? _subagentSummaryLabel;
    private TextBlock? _subagentSummaryFinished;
    private readonly Dictionary<int, NativeSubagentAvatar> _subagentSummaryAvatars = [];
    private SubagentPlanetIdentityStore? _subagentPlanetIdentities;
    private SubagentPlanetIdentityStore PlanetIdentities => _subagentPlanetIdentities ??= new(App.Current.DataDirectory);
    private SubagentTabStateStore? _subagentTabStates;
    private SubagentTabStateStore SubagentTabStates => _subagentTabStates ??= new(App.Current.DataDirectory);

    // Coordinator events always update _messages, the parent transcript. A tab is
    // a projection, so a child delta cannot replace or navigate its parent's run.
    private NativeSubagentState? ActiveSubagent => _activeSubagentId is { } id
        && _subagents.TryGetValue(id, out var child) && child.SessionId == _session ? child : null;
    private IReadOnlyDictionary<string, JsonElement> DisplayMessages => ActiveSubagent?.Messages ?? _messages;
    // A delegation creates the assignment and answer at the same timestamp.
    // Preserve request-before-answer order instead of ordering random message IDs.
    private string? _orderedDisplayOwner;
    private string[] _orderedMessageIds = [];
    private IEnumerable<JsonElement> OrderedDisplayMessages()
    {
        var messages = DisplayMessages;
        if (_orderedDisplayOwner != ConversationViewKey || _orderedMessageIds.Length != messages.Count
            || _orderedMessageIds.Any(id => !messages.ContainsKey(id)))
        {
            _orderedDisplayOwner = ConversationViewKey;
            _orderedMessageIds = messages.Values.OrderBy(MessageCreatedAt)
                .ThenBy(message => S(message, "role") == "user" ? 0 : 1).Select(message => S(message, "id")).ToArray();
        }
        return _orderedMessageIds.Select(id => messages[id]);
    }

    private bool DisplayRunning => ActiveSubagent is { } child ? child.IsRunning : _running;
    private double DisplayContextUsed => ActiveSubagent is { } child ? child.ContextUsed : _contextUsed;
    private double DisplayContextLimit => ActiveSubagent is { } child ? child.ContextLimit : _contextLimit;
    private string ConversationViewKey => _session + ":" + (_activeSubagentId ?? "parent");

    private void RefreshComposerModelDisplay()
    {
        var child = ActiveSubagent;
        var selectedModel = _settings.Current.SelectedModel;
        var modelId = child is not null ? S(child.Snapshot, "model", S(child.Snapshot, "modelId"))
            : !string.IsNullOrWhiteSpace(selectedModel) ? selectedModel : S(_snapshot, "reasoningModelId");
        ModelLabel.Text = string.IsNullOrWhiteSpace(modelId)
            ? NativeText.Get(child is null ? "Modell auswählen" : child.IsDeepResearch ? "Recherchemodell" : "Subagent-Modell")
            : modelId.Split('/').Last().Split('~')[0];
        // Only explicit child metadata may describe its reasoning. Parent options
        // can arrive asynchronously while this readonly child tab is visible.
        var childEffort = child is null ? "" : S(child.Snapshot, "reasoningEffort");
        ReasoningLabel.Text = child is not null ? childEffort.Length > 0 ? EffortLabel(childEffort) : ""
            : _reasoning?.Available == true ? EffortLabel(_reasoning.Selected) : "";
        ModelButton.IsEnabled = child is null;
        ToolTipService.SetToolTip(ModelButton, child is null ? NativeText.Get("Aufwand auswählen")
            : NativeText.Get(child.IsDeepResearch ? "Modell der Recherche: " : "Modell des Subagenten: ") + ModelLabel.Text);
        RefreshModelPickerTrigger();
    }

    private bool IsKnownConversationMessage(string id) => _messages.ContainsKey(id)
        || _subagents.Values.Any(child => child.SessionId == _session && child.Messages.ContainsKey(id));

    private bool IsConversationMessageRunning(string id) => _messages.TryGetValue(id, out var parent)
        ? _running && S(parent, "status") is "streaming" or "pending"
        : _subagents.Values.Any(child => child.SessionId == _session && child.IsRunning
            && child.Messages.TryGetValue(id, out var message) && S(message, "status") is "streaming" or "pending");

    private bool ApplySubagentEvent(string type, JsonElement data)
    {
        if (type != "subagent.snapshot") return false;
        var snapshot = data.TryGetProperty("subagent", out var nested) ? nested : data;
        ObserveSubagentSnapshot(snapshot);
        RenderSubagentOverlay();
        RenderSessionTabs();
        return true;
    }

    private void SyncSubagents(JsonElement snapshot, bool sessionChanged)
    {
        if (sessionChanged)
        {
            foreach (var previous in _subagents.Values.Where(child => child.SessionId != _session).ToArray())
            {
                ReleaseSubagentProjection(previous);
                if (!previous.IsRunning) { SessionTabsPanel.Children.Remove(previous.Container); _subagents.Remove(previous.AgentId); }
            }
            _subagentActivationGeneration++;
            _activeSubagentId = null;
            _parentComposerDraft = _parentComposerPlaceholder = null;
        }
        var projectedChildren = Items(snapshot, "subagents").ToArray();
        PlanetIdentities.EnsureAssigned(projectedChildren
            .Select(child => S(child, "agentId", S(child, "runId")))
            .Where(id => id.Length > 0));
        foreach (var child in projectedChildren) ObserveSubagentSnapshot(child);
        if (sessionChanged)
            foreach (var historical in _subagents.Values.Where(child => child.SessionId == _session && !child.IsRunning))
                historical.TabOpen = false;
        // The initial UI snapshot contains only the newest message page. Missing
        // children may belong to older messages already loaded in this session.
        // Only an exhaustive snapshot can remove terminal child projections;
        // an active child can arrive after that snapshot's database read.
        var partialHistory = snapshot.TryGetProperty("historyPage", out var historyPage)
            && historyPage.ValueKind == JsonValueKind.Object
            && historyPage.TryGetProperty("hasMore", out var hasMore) && hasMore.ValueKind == JsonValueKind.True;
        if (!partialHistory && snapshot.TryGetProperty("subagents", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            var knownIds = children.EnumerateArray().Select(child => S(child, "agentId", S(child, "runId"))).ToHashSet(StringComparer.Ordinal);
            foreach (var stale in _subagents.Values.Where(child => child.SessionId == _session && !child.IsRunning
                && !knownIds.Contains(child.AgentId)).ToArray())
            {
                if (_activeSubagentId == stale.AgentId) ShowParentConversation();
                SessionTabsPanel.Children.Remove(stale.Container); _subagents.Remove(stale.AgentId);
            }
        }
        RenderSubagentOverlay();
        RefreshSubagentSources();
        UpdateComposerNavigationState();
        RefreshComposerModelDisplay();
    }

    private void ObserveSubagentSnapshot(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object) return;
        var agentId = S(snapshot, "agentId", S(snapshot, "runId"));
        if (agentId.Length == 0) return;
        var owner = Guid.TryParse(S(snapshot, "sessionId"), out var session) ? session : _session;
        var status = S(snapshot, "status", S(snapshot, "isRunning") == "True" ? "running" : "unknown");
        var isRunning = SubagentChatState.HasActiveRun(status, S(snapshot, "isRunning") == "True");
        var runId = S(snapshot, "runId");
        var deferred = S(snapshot, "transcriptDeferred") == "True";
        var created = SubagentCreatedAt(snapshot);
        _ = long.TryParse(S(snapshot, "projectionRevision"), out var projectionRevision);
        long? transcriptRevision = long.TryParse(S(snapshot, "transcriptRevision"), out var contentRevision) ? contentRevision : null;
        var retainHydratedTranscript = false;
        var preserveResearchTranscript = false;
        if (!_subagents.TryGetValue(agentId, out var child))
        {
            _subagents[agentId] = child = CreateSubagentTab(agentId, owner, S(snapshot, "kind") == "deepResearch");
            child.ObservationOrder = ++_subagentObservationOrder;
            child.IsRunning = isRunning;
            // The history is available through the overview; restoring a session
            // must not open one tab for every terminal child in that history.
            child.TabOpen = SubagentChatState.OpenTabOnFirstObservation(status, isRunning,
                SubagentTabStates.WasManuallyClosed(owner, agentId));
        }
        else
        {
            var previousRunId = S(child.Snapshot, "runId");
            if (!SubagentChatState.AcceptSnapshot(previousRunId, child.CreatedAt, child.ProjectionRevision,
                child.PreviousRunIds, runId, created, projectionRevision)) return;
            // Model-progress snapshots carry fresh token/context
            // metadata without changing the source transcript. Retain hydrated
            // details and native owners for both specialized and regular children.
            preserveResearchTranscript = previousRunId == runId && !child.TranscriptDeferred
                && child.Status == status && child.IsRunning == isRunning
                && transcriptRevision.HasValue && child.TranscriptRevision == transcriptRevision;
            retainHydratedTranscript = deferred && !child.TranscriptDeferred && previousRunId == runId
                && (child.ProjectionRevision == projectionRevision || preserveResearchTranscript);
            if (previousRunId.Length > 0 && previousRunId != runId)
            {
                if (deferred) child.Messages.Clear();
                child.PreviousRunIds.Add(previousRunId);
                child.ObservationOrder = ++_subagentObservationOrder;
                child.ContextUsed = child.ContextLimit = 0;
                if (isRunning && !SubagentTabStates.WasManuallyClosed(owner, agentId)) child.TabOpen = true;
            }
        }
        foreach (var previousRun in Items(snapshot, "previousRunIds"))
            if (previousRun.ValueKind == JsonValueKind.String && previousRun.GetString() is { Length: > 0 } previousRunId)
                child.PreviousRunIds.Add(previousRunId);
        ObserveLiveSourceMetadata(snapshot);
        child.ProjectionRevision = projectionRevision;
        child.TranscriptRevision = transcriptRevision;
        if (!retainHydratedTranscript || preserveResearchTranscript) child.Snapshot = snapshot.Clone();
        child.SessionId = owner;
        var planet = SubagentPlanetFor(agentId, runId);
        if (planet != child.PlanetIndex)
        {
            child.PlanetIndex = planet;
            ((StackPanel)child.Select.Content).Children.OfType<Controls.NativeSubagentAvatar>().Single().SetAgentId(agentId, planet);
        }
        child.Title = SubagentChatState.TaskTitle(S(snapshot, "title", "Subagent"));
        child.Status = status;
        child.IsRunning = isRunning;
        if (double.TryParse(S(snapshot, "contextUsed"), out var used)) child.ContextUsed = used;
        if (double.TryParse(S(snapshot, "contextLimit"), out var limit)) child.ContextLimit = limit;
        child.TranscriptDeferred = deferred && !retainHydratedTranscript;
        if (!deferred && !preserveResearchTranscript)
        {
            child.Messages.Clear();
            foreach (var message in Items(snapshot, "messages")) child.Messages[S(message, "id")] = message.Clone();
            child.RetainedBytes = child.Messages.Values.Sum(MessagePayloadBytes);
            child.ProjectionLastAccess = ++_subagentProjectionAccessOrder;
        }
        if (!preserveResearchTranscript) EnforceInactiveProjectionBudget();
        // DTOs without a top-level creation time retain the assigned user
        // message's timestamp. Token and completion updates never change recency.
        if (created is not null) child.CreatedAt = created;
        ObserveThinkingProgress(snapshot);
        if (!preserveResearchTranscript)
        {
            RefreshSubagentLifecycleRows(child);
            RefreshSubagentSources();
        }
        if (ReferenceEquals(ActiveSubagent, child))
        {
            if (child.TranscriptDeferred) _ = EnsureSubagentTranscriptAsync(child);
            if (!preserveResearchTranscript) RenderMessages();
            RefreshContextDisplay();
            RefreshChatNotices();
            RefreshComposerModelDisplay();
        }
    }

    private NativeSubagentState CreateSubagentTab(string agentId, Guid owner, bool research = false)
    {
        var planetIndex = PlanetIdentities.GetOrAssign(agentId);
        var label = new TextBlock { Text = research ? "Deep Research" : "Subagent", FontSize = 13, MaxWidth = 184,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(SubagentIcon(agentId, 13, planetIndex)); row.Children.Add(label);
        var select = TabButton(); select.Content = row; select.Height = 30; select.Padding = new(10, 0, 5, 0);
        var close = TabButton(); close.Content = CreateTabIcon("\uE711", 11);
        close.Width = close.Height = 24; close.Margin = new(0, 0, 3, 0); close.VerticalAlignment = VerticalAlignment.Center;
        var grid = new Grid(); grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.Children.Add(select);
        Grid.SetColumn(close, 1); grid.Children.Add(close);
        var child = new NativeSubagentState(agentId, owner, new Border { Child = grid, MaxWidth = 285 }, select, close, label, planetIndex);
        select.Click += async (_, _) => await ActivateSubagentTabAsync(child);
        close.Click += (_, _) =>
        {
            child.TabOpen = false;
            SubagentTabStates.Close(child.SessionId, child.AgentId);
            if (_activeSubagentId == child.AgentId) ShowParentConversation();
            RenderSessionTabs();
        };
        return child;
    }

    /// <summary>Every run of a subagent has its own planet, also when it continues the work of a cancelled one.</summary>
    private int SubagentPlanetFor(string agentId, string runId) =>
        _subagents.TryGetValue(agentId, out var child) && child.IsDeepResearch
            ? PlanetIdentities.GetOrAssign(agentId) : PlanetIdentities.GetOrAssign(agentId, runId);

    private static NativeSubagentAvatar SubagentIcon(string agentId, double size, int? planetIndex = null) => new(agentId, size, planetIndex);

    private NativeSubagentState? FindSubagentForStep(JsonElement step)
    {
        var output = ToolStepView.ReadMetadata(S(step, "outputJson"));
        var input = ToolStepView.ReadMetadata(S(step, "inputJson"));
        var agentId = S(output, "agentId", S(input, "agentId", S(step, "agentId")));
        if (_subagents.TryGetValue(agentId, out var child) && child.SessionId == _session) return child;
        var runId = S(output, "runId", S(input, "runId"));
        return runId.Length == 0 ? null : _subagents.Values.FirstOrDefault(item => item.SessionId == _session && S(item.Snapshot, "runId") == runId);
    }

    private static bool IsAcceptedSubagentManagementStep(JsonElement step, IReadOnlyList<JsonElement> receipts)
    {
        // A call that started an agent: the agent's lifecycle row and tab stand for it, also while the call still
        // runs because the main agent waits for the result. The row does not tell a failure, so the failed call of an
        // ordinary subagent stays visible with its result, like a failed subagent.wait.
        if (S(step, "tool") is Missum.Ai.Contracts.InlineAgents.SpawnTool or Missum.Ai.Contracts.InlineAgents.RunTool
            && !(S(step, "tool") == Missum.Ai.Contracts.InlineAgents.SpawnTool && S(step, "status") == "failed"
                && !Missum.Ai.Contracts.InlineAgents.IsInline(StartedAgent(step)))
            && S(step, "id") is { Length: > 0 } callId
            && receipts.Any(receipt => S(ToolStepView.ReadMetadata(S(receipt, "outputJson")), "originToolStepId") == callId)) return true;
        // Computer-Use is hidden from the start of its call on and in every projection (compact headers carry no
        // receipt yet). Only a refused or failed call, which never got an agent, stays visible.
        if (S(step, "tool") == Missum.Ai.Contracts.InlineAgents.RunTool
            || S(step, "tool") == Missum.Ai.Contracts.InlineAgents.SpawnTool && Missum.Ai.Contracts.InlineAgents.IsInline(StartedAgent(step)))
            return S(step, "status") is not ("failed" or "denied" or "cancelled" or "interrupted");
        if (S(step, "tool") is not ("subagent.spawn" or "subagent.wait" or "subagent.resume")
            || S(step, "status") is "failed" or "denied" or "cancelled" or "interrupted") return false;
        var output = ToolStepView.ReadMetadata(S(step, "outputJson"));
        var input = ToolStepView.ReadMetadata(S(step, "inputJson"));
        if (S(output, "status") is "failed" or "denied" or "disabled" or "unavailable" or "rejected"
            || output.ValueKind == JsonValueKind.Object && output.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            return false;
        var agentId = S(output, "agentId", S(input, "agentId", S(step, "agentId")));
        var runId = S(output, "runId", S(input, "runId"));
        foreach (var receipt in receipts)
        {
            var accepted = ToolStepView.ReadMetadata(S(receipt, "outputJson"));
            var acceptedAgent = S(accepted, "agentId", S(receipt, "agentId"));
            if (acceptedAgent.Length == 0 || S(accepted, "runId").Length == 0) continue;
            if (agentId.Length > 0 && agentId == acceptedAgent
                || runId.Length > 0 && runId == S(accepted, "runId")) return true;
        }
        return false;
    }

    private static string StartedAgent(JsonElement step) =>
        S(ToolStepView.ReadMetadata(S(step, "inputJson")), "agent",
            step.TryGetProperty("displayHeader", out var header) ? S(header, "agent") : "");

    private void RefreshSubagentLifecycleRows(NativeSubagentState child)
    {
        foreach (var view in _messageBlocks.Values.SelectMany(blocks => blocks.Values).Select(BlockContent).OfType<SubagentLifecycleView>().ToArray())
            if (view.AgentId == child.AgentId && child.SessionId == _session) view.UpdateState(child);
    }

    private sealed class SubagentLifecycleView : Button
    {
        private readonly Func<string, string, int> _planetIndexFor;
        internal event Func<string, Task>? SubagentRequested;
        internal string AgentId { get; private set; } = "";
        private string _runId = "";
        private string _currentRunId = "";
        internal Task? NavigationTask { get; private set; }
        internal long InvocationCount { get; private set; }
        internal TextBlock TaskLabel { get; } = new() { FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        internal TextBlock StateLabel { get; } = new() { FontSize = 14, TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center };
        internal NativeSubagentAvatar Icon { get; } = SubagentIcon("", 14);
        private string _task = "";
        private bool _completion;
        private bool _appearanceChosen;
        private bool _legacyCompletion;
        private bool _deepResearch;
        private string _displayTitle = "";

        internal SubagentLifecycleView(Func<string, string, int> planetIndexFor)
        {
            _planetIndexFor = planetIndexFor;
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(Icon);
            Grid.SetColumn(TaskLabel, 1); row.Children.Add(TaskLabel);
            Grid.SetColumn(StateLabel, 2); row.Children.Add(StateLabel);
            Content = row;
            HorizontalAlignment = HorizontalAlignment.Left;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            MinWidth = 0; MinHeight = Height = 30;
            Padding = new(6, 4, 6, 4); BorderThickness = new(0); CornerRadius = new(6);
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Resources["ButtonBackgroundPointerOver"] = ThemeBrush("MissumHoverBrush", 53);
            Resources["ButtonBackgroundPressed"] = ThemeBrush("MissumPressedBrush", 62);
            TaskLabel.Foreground = StateLabel.Foreground = ThemeBrush("MissumMutedTextBrush", 160);
            Click += async (_, _) =>
            {
                InvocationCount++;
                NavigationTask = SubagentRequested?.Invoke(AgentId) ?? Task.CompletedTask;
                await NavigationTask;
            };
        }

        internal void Update(JsonElement step, NativeSubagentState? child)
        {
            var output = ToolStepView.ReadMetadata(S(step, "outputJson"));
            var input = ToolStepView.ReadMetadata(S(step, "inputJson"));
            _deepResearch = child?.IsDeepResearch == true || S(output, "kind") == "deepResearch" || S(step, "kind") == "deepResearch";
            _completion = S(step, "tool") == SubagentChatState.CompletionTool;
            if (!_appearanceChosen)
            {
                var snapshot = child?.Snapshot ?? output;
                var hasDelivery = snapshot.ValueKind == JsonValueKind.Object && snapshot.TryGetProperty("resultDelivered", out var delivered)
                    && delivered.ValueKind is JsonValueKind.True or JsonValueKind.False;
                _legacyCompletion = !_completion && !hasDelivery && (child?.Status ?? S(output, "status", S(step, "status"))) == "completed";
                _appearanceChosen = true;
            }
            AgentId = S(output, "agentId", S(input, "agentId", S(step, "agentId")));
            _runId = S(output, "runId", S(input, "runId"));
            _task = S(input, "task", S(step, "detail", S(output, "title")));
            if (child is not null) { UpdateState(child); return; }
            UpdateLabels(S(output, "title", _task), canOpen: false);
        }

        internal void UpdateState(NativeSubagentState child)
        {
            AgentId = child.AgentId;
            _currentRunId = S(child.Snapshot, "runId");
            _deepResearch = child.IsDeepResearch;
            if (_runId.Length > 0 && _runId != S(child.Snapshot, "runId"))
            {
                // Historical lifecycle cards keep their original task/attempt;
                // their tab still exposes that attempt's retained transcript.
                UpdateLabels(_displayTitle.Length > 0 ? _displayTitle : _task, canOpen: true);
                return;
            }
            var assigned = child.Messages.Values.LastOrDefault(message => S(message, "role") == "user");
            _task = S(assigned, "content", _task);
            UpdateLabels(child.Title, canOpen: true);
        }

        private void UpdateLabels(string title, bool canOpen)
        {
            if (_displayTitle.Length == 0) _displayTitle = SubagentChatState.TaskTitle(title);
            TaskLabel.Text = ResearchTaskLabel(_displayTitle, _deepResearch);
            StateLabel.Text = _completion || _legacyCompletion
                ? NativeText.Select("hat die Arbeit beendet", "has finished") : NativeText.Select("hat die Arbeit begonnen", "has started");
            Icon.SetAgentId(AgentId, AgentId.Length == 0 ? null : _planetIndexFor(AgentId, _runId.Length > 0 ? _runId : _currentRunId));
            IsEnabled = canOpen;
            var label = TaskLabel.Text + " " + StateLabel.Text;
            AutomationProperties.SetName(this, label);
            AutomationProperties.SetHelpText(this, "Subagent-Aufgabe und Werkzeugschritte öffnen");
            ToolTipService.SetToolTip(this, label + (_task.Length > 0 ? "\n\n" + _task : "") + "\n\n" + NativeText.Get("Subagent öffnen"));
        }
    }

    private int RenderSubagentTabs(int index)
    {
        foreach (var child in _subagents.Values)
        {
            if (child.SessionId != _session || !child.TabOpen)
            { SessionTabsPanel.Children.Remove(child.Container); continue; }
            var active = _activeSubagentId == child.AgentId && BodyGrid.Visibility == Visibility.Visible;
            var kindLabel = SubagentPresentation.KindLabel(child.Kind);
            SetTabText(child.Label, child.IsDeepResearch || child.Title == kindLabel ? kindLabel : kindLabel + " · " + child.Title);
            ApplyTabAppearance(child.Container, child.Select, active);
            SetTabCloseForeground(child.Close);
            SetTabEnabled(child.Select, !_sessionTabNavigationBusy);
            SetTabEnabled(child.Close, !_sessionTabNavigationBusy);
            SetTabName(child.Select, kindLabel + "-Tab: " + child.Title);
            SetTabHelp(child.Select, active ? "Aktiver " + kindLabel + "-Tab" : "Aufgabe und Werkzeugschritte öffnen");
            SetTabName(child.Close, kindLabel + "-Tab schließen: " + child.Title);
            SetTabToolTip(child.Select, child.Title + "\n" + SubagentStatusLabel(child));
            SetTabToolTip(child.Close, kindLabel + "-Tab schließen");
            PositionTab(child.Container, index);
            index++;
        }
        return index;
    }

    private void RenderSubagentOverlay()
    {
        RefreshResearchNavigation();
        var children = SessionSubagents();
        var signature = SubagentListSignature(children);
        if (_subagentOverlaySignature == signature) return;
        _subagentOverlaySignature = signature;
        SubagentsSection.Visibility = children.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (children.Length == 0)
        {
            SubagentsPanel.Children.Clear();
            _subagentSummaryIcons?.Children.Clear(); _subagentSummaryAvatars.Clear();
            if (_activeSubagentOverviewSession == _session) RenderSubagentOverviewContent();
            return;
        }
        EnsureSubagentSummary();
        _subagentSummaryButton!.IsEnabled = _session != Guid.Empty;
        var working = children.Where(child => child.IsRunning).ToArray();
        var active = working.Length;
        var inactive = children.Length - active;
        var caption = active > 0 ? active + (active == 1 ? NativeText.Select(" arbeitet", " working") : NativeText.Select(" arbeiten", " working"))
            : inactive + NativeText.Select(" fertig", " done");
        var finished = active > 0 && inactive > 0 ? inactive + NativeText.Select(" fertig", " done") : "";
        if (_subagentSummaryLabel!.Text != caption) _subagentSummaryLabel.Text = caption;
        _subagentSummaryLabel.Foreground = NativeThemeBrushes.Text;
        if (_subagentSummaryFinished!.Text != finished) _subagentSummaryFinished.Text = finished;
        _subagentSummaryFinished.Visibility = finished.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var representatives = (active > 0 ? working : children).Take(4).ToArray();
        for (var index = 0; index < representatives.Length; index++)
        {
            var child = representatives[index];
            var variant = child.PlanetIndex;
            if (!_subagentSummaryAvatars.TryGetValue(variant, out var icon))
                _subagentSummaryAvatars[variant] = icon = SubagentIcon(child.AgentId, 16, variant);
            icon.SetAgentId(child.AgentId, variant);
            if (index >= _subagentSummaryIcons!.Children.Count || !ReferenceEquals(_subagentSummaryIcons.Children[index], icon))
            {
                _subagentSummaryIcons.Children.Remove(icon);
                _subagentSummaryIcons.Children.Insert(index, icon);
            }
        }
        while (_subagentSummaryIcons!.Children.Count > representatives.Length)
            _subagentSummaryIcons.Children.RemoveAt(_subagentSummaryIcons.Children.Count - 1);
        var visiblePlanets = representatives.Select(child => child.PlanetIndex).ToHashSet();
        foreach (var hidden in _subagentSummaryAvatars.Keys.Where(index => !visiblePlanets.Contains(index)).ToArray())
            _subagentSummaryAvatars.Remove(hidden);
        var label = caption + (finished.Length > 0 ? " · " + finished : "");
        AutomationProperties.SetName(_subagentSummaryButton!, label);
        var exceptions = children.Where(child => !child.IsRunning && child.Status != "completed")
            .GroupBy(SubagentStatusLabel).Select(group => group.Count() + " " + group.Key.ToLowerInvariant());
        ToolTipService.SetToolTip(_subagentSummaryButton!, label + "\nSubagentenübersicht öffnen"
            + string.Concat(exceptions.Select(detail => "\n" + detail)));
        if (SubagentsPanel.Children.Count != 1 || !ReferenceEquals(SubagentsPanel.Children[0], _subagentSummaryButton))
        {
            SubagentsPanel.Children.Clear(); SubagentsPanel.Children.Add(_subagentSummaryButton!);
        }
        if (_activeSubagentOverviewSession == _session) RenderSubagentOverviewContent();
    }

    private void EnsureSubagentSummary()
    {
        if (_subagentSummaryButton is not null) return;
        _subagentSummaryIcons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center };
        _subagentSummaryLabel = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        _subagentSummaryFinished = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Foreground = NativeThemeBrushes.Text, HorizontalAlignment = HorizontalAlignment.Right };
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(_subagentSummaryIcons);
        Grid.SetColumn(_subagentSummaryLabel, 1); row.Children.Add(_subagentSummaryLabel);
        Grid.SetColumn(_subagentSummaryFinished, 2); row.Children.Add(_subagentSummaryFinished);
        _subagentSummaryButton = SidebarButton(null, "Subagentenübersicht öffnen");
        _subagentSummaryButton.Content = row;
        _subagentSummaryButton.Padding = new(0, 6, 0, 6); _subagentSummaryButton.MinHeight = _subagentSummaryButton.Height = 32;
        _subagentSummaryButton.CornerRadius = new(4);
        _subagentSummaryButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        AutomationProperties.SetHelpText(_subagentSummaryButton, "Alle Subagenten dieser Sitzung öffnen");
        _subagentSummaryButton.Click += (_, _) => OpenSubagentOverview();
    }

    private NativeSubagentState[] SessionSubagents() => _subagents.Values.Where(child => child.SessionId == _session)
        .OrderByDescending(child => child.CreatedAt ?? DateTimeOffset.MinValue)
        .ThenByDescending(child => child.ObservationOrder).ToArray();

    private string SubagentListSignature(IEnumerable<NativeSubagentState> children) => _session + string.Join("|",
        children.Select(child => child.AgentId + child.Title + child.Status + child.IsRunning + child.CreatedAt + child.ObservationOrder));

    private static DateTimeOffset? SubagentCreatedAt(JsonElement snapshot)
    {
        if (DateTimeOffset.TryParse(S(snapshot, "attemptStartedAt", S(snapshot, "createdAt", S(snapshot, "startedAt"))), out var time)) return time;
        var assigned = Items(snapshot, "messages").FirstOrDefault(message => S(message, "role") == "user");
        return DateTimeOffset.TryParse(S(assigned, "createdAt"), out time) ? time : null;
    }

    private static string SubagentStatusLabel(NativeSubagentState child) => child.Status.ToLowerInvariant() switch
    {
        "completed" => NativeText.Get("fertig"), "failed" or "denied" => NativeText.Get("Fehlgeschlagen"),
        "cancelled" => NativeText.Get("Abgebrochen"), "interrupted" => NativeText.Get("Unterbrochen"),
        "disabled" or "unavailable" => NativeText.Get("Nicht verfügbar"), _ => NativeText.Get("arbeitet"),
    };

    private void SaveConversationOffset() => _conversationOffsets[ConversationViewKey] = ConversationScroll.VerticalOffset;

    private async Task ActivateSubagentTabAsync(NativeSubagentState child)
    {
        if (_disposed || child.SessionId != _session || _sessionTabNavigationBusy
            || !_subagents.TryGetValue(child.AgentId, out var current) || !ReferenceEquals(current, child)) return;
        var owner = _session;
        var activation = ++_subagentActivationGeneration;
        child.ProjectionLastAccess = ++_subagentProjectionAccessOrder;
        if (!await EnsureSubagentTranscriptAsync(child)) return;
        if (_disposed || child.SessionId != _session || owner != _session || activation != _subagentActivationGeneration) return;
        if (_dictationSession == owner)
            await FinishDictationForNavigationAsync(owner, Composer.Text);
        if (_disposed || child.SessionId != _session || owner != _session) return;
        SaveConversationOffset();
        if (ActiveSubagent is null)
        { _parentComposerDraft = Composer.Text; _parentComposerPlaceholder = Composer.PlaceholderText; _draftTimer.Stop(); }
        ShowChatView();
        child.TabOpen = true; SubagentTabStates.Open(child.SessionId, child.AgentId); _activeSubagentId = child.AgentId;
        _rendering = true; Composer.Text = ""; Composer.PlaceholderText = child.IsDeepResearch
            ? "Deep Research · Nur-Lese-Ansicht. Steuerung im Hauptchat." : "Aufgabe vom Hauptagenten"; _rendering = false;
        RefreshConversationTab();
    }

    private Task<bool> EnsureSubagentTranscriptAsync(NativeSubagentState child)
    {
        if (!child.TranscriptDeferred) return Task.FromResult(true);
        return child.HydrationTask ??= LoadSubagentTranscriptAsync(child);
    }

    private async Task<bool> LoadSubagentTranscriptAsync(NativeSubagentState child)
    {
        try
        {
            return await CommandAsync("subagent.load", new
            {
                sessionId = child.SessionId, child.AgentId,
                parentMessageId = S(child.Snapshot, "parentMessageId"),
                runId = S(child.Snapshot, "runId"),
            }) && !child.TranscriptDeferred;
        }
        finally { child.HydrationTask = null; }
    }

    private void ShowParentConversation()
    {
        if (_activeSubagentId is null) return;
        SaveConversationOffset(); _activeSubagentId = null;
        _rendering = true;
        Composer.Text = _parentComposerDraft ?? S(_snapshot, "draft");
        Composer.PlaceholderText = _parentComposerPlaceholder ?? NativeText.Get(_mode is "coding" ? "Leg einfach los" : "Frag etwas");
        _rendering = false;
        _parentComposerDraft = _parentComposerPlaceholder = null;
        RefreshConversationTab();
    }

    private void RefreshConversationTab()
    {
        _conversationSelection?.Clear();
        // A parent's pending scroll-to-latest must never follow a child tab's
        // expanding details or override the child's saved reading position.
        _scrollNewSessionToLatest = false;
        _readingToolConversation = null;
        _conversationScrollIntent++;
        // Keep the stable message/footer owners while changing the projection.
        // Disclosure choices are transient and reset to the current global
        // default only for the conversation being shown, without rereading KV.
        MessagesPanel.Children.Clear();
        ResetToolDisclosureDefaults(DisplayMessages.Keys);
        _sourcesSignature = null;
        UpdateComposerNavigationState();
        RefreshComposerModelDisplay();
        RenderMessagesNow(); RefreshContextDisplay(); RefreshChatNotices(); RenderSessionTabs();
        var key = ConversationViewKey;
        var scrollIntent = _conversationScrollIntent;
        var offset = _conversationOffsets.GetValueOrDefault(key);
        ConversationScroll.ChangeView(null, offset, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() => RunUiCallback("Subagent.RestoreScroll", () =>
        {
            if (!_disposed && key == ConversationViewKey && scrollIntent == _conversationScrollIntent)
            { ConversationScroll.ChangeView(null, offset, null, disableAnimation: true); SyncOuterScroll(); }
        }));
    }

    private sealed class NativeSubagentState(string agentId, Guid sessionId, Border container, Button select, Button close, TextBlock label, int planetIndex)
    {
        internal string AgentId { get; } = agentId;
        /// <summary>The planet of the current run; a continued subagent gets a new one.</summary>
        internal int PlanetIndex { get; set; } = planetIndex;
        internal Guid SessionId { get; set; } = sessionId;
        internal string Title { get; set; } = "Subagent";
        internal string Status { get; set; } = "running";
        internal DateTimeOffset? CreatedAt { get; set; }
        internal long ObservationOrder { get; set; }
        internal long ProjectionLastAccess { get; set; }
        internal long ProjectionRevision { get; set; }
        internal long? TranscriptRevision { get; set; }
        internal long RetainedBytes { get; set; }
        internal HashSet<string> PreviousRunIds { get; } = new(StringComparer.Ordinal);
        internal bool IsRunning { get; set; } = true;
        internal bool TabOpen { get; set; }
        internal bool TranscriptDeferred { get; set; }
        internal Task<bool>? HydrationTask { get; set; }
        internal double ContextUsed { get; set; }
        internal double ContextLimit { get; set; }
        internal JsonElement Snapshot { get; set; }
        internal string Kind => S(Snapshot, "kind");
        internal bool IsDeepResearch => Kind == SubagentChatState.DeepResearchKind;
        internal bool IsLegacyDeepResearch => IsDeepResearch && IsLegacyResearchIdentity(AgentId, S(Snapshot, "runId"));
        internal Dictionary<string, JsonElement> Messages { get; } = new(StringComparer.Ordinal);
        internal Border Container { get; } = container;
        internal Button Select { get; } = select;
        internal Button Close { get; } = close;
        internal TextBlock Label { get; } = label;
    }
}
