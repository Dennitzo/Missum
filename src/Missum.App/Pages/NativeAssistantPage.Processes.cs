using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Services;

namespace Missum.App.Pages;

/// <summary>
/// Right sidebar entry and session tab "Hintergrundprozesse": the session's running local processes
/// (detachable tools such as coding.command or math.formalProof). Each row opens the process's own
/// live tool tab. The list follows tool-step events only, so a finished process disappears at once.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private readonly BackgroundProcessList _backgroundProcesses = new();
    private readonly HashSet<Guid> _processTabs = [];
    private readonly Dictionary<string, (BackgroundProcessEntry Entry, TextBlock Status, Button Row)> _processRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stoppingProcesses = new(StringComparer.Ordinal);
    private Button? _processesTabButton;
    private Border? _processesTabContainer;
    private Guid? _activeProcessesSession;
    private Guid? _processesContentOwner;
    private string? _processesContentSignature;
    private string? _processesSummarySignature;
    private DispatcherTimer? _processesClock;
    private readonly ContentControl _processesHost = new() { Visibility = Visibility.Collapsed, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };

    /// <summary>Observes tool steps of every session before the active-session filter. Returns true on a list change.</summary>
    private bool ObserveBackgroundProcessEvent(string type, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return false;
        var session = Guid.TryParse(S(data, "sessionId", S(data, "activeSessionId")), out var parsed) ? parsed : Guid.Empty;
        var changed = false;
        if (type == "subagent.snapshot")
        {
            var child = data.TryGetProperty("subagent", out var nested) ? nested : data;
            changed |= ObserveSubagentProcesses(child, session);
            return changed;
        }
        if (type is "chat.completed" or "chat.cancelled" or "chat.failed" && session != Guid.Empty)
            changed |= _backgroundProcesses.EndRun(session);
        if (data.TryGetProperty("toolStep", out var step) && step.ValueKind == JsonValueKind.Object)
        {
            changed |= _backgroundProcesses.Observe(session, S(data, "messageId"), step);
            if (session == _session) RefreshDetachedProcessTab(S(data, "messageId"), step);
        }
        if (data.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            changed |= _backgroundProcesses.ObserveMessage(MessageSession(message, session), message);
        foreach (var item in Items(data, "messages")) changed |= _backgroundProcesses.ObserveMessage(MessageSession(item, session), item);
        foreach (var child in Items(data, "subagents")) changed |= ObserveSubagentProcesses(child, session);
        return changed;
    }

    private static Guid MessageSession(JsonElement message, Guid fallback) =>
        Guid.TryParse(S(message, "sessionId"), out var owner) ? owner : fallback;

    private bool ObserveSubagentProcesses(JsonElement child, Guid fallback)
    {
        if (child.ValueKind != JsonValueKind.Object) return false;
        var agentId = S(child, "agentId", S(child, "runId"));
        if (agentId.Length == 0) return false;
        var session = Guid.TryParse(S(child, "sessionId"), out var owner) ? owner : fallback;
        var changed = false;
        foreach (var message in Items(child, "messages")) changed |= _backgroundProcesses.ObserveMessage(session, message, agentId);
        var status = S(child, "status", S(child, "isRunning") == "True" ? "running" : "unknown");
        if (!SubagentChatState.HasActiveRun(status, S(child, "isRunning") == "True")) changed |= _backgroundProcesses.EndRun(session, agentId);
        return changed;
    }

    /// <summary>Only processes of a run that is still active are shown; a stale stored step is never a process.</summary>
    private IReadOnlyList<BackgroundProcessEntry> CurrentBackgroundProcesses() => _session == Guid.Empty || !_running
        ? []
        : _backgroundProcesses.Running(_session, entry => entry.AgentId is not { } agentId
            || !_subagents.TryGetValue(agentId, out var child) || child.IsRunning);

    private void RenderBackgroundProcesses()
    {
        if (_disposed) return;
        var processes = CurrentBackgroundProcesses();
        var count = processes.Count;
        var signature = _session + ":" + count.ToString(CultureInfo.InvariantCulture);
        if (_processesSummarySignature != signature)
        {
            _processesSummarySignature = signature;
            // Always shown, also with 0 running processes; the tab then says that none are running.
            BackgroundProcessesPanel.Visibility = Visibility.Visible;
            BackgroundProcessesSummaryCount.Text = count.ToString("N0", CultureInfo.CurrentCulture);
            BackgroundProcessesSummaryButton.IsEnabled = _session != Guid.Empty;
            var description = count == 1 ? NativeText.Get("1 laufender Hintergrundprozess · Übersicht öffnen")
                : NativeText.Format("{0:N0} laufende Hintergrundprozesse · Übersicht öffnen", "{0:N0} running background processes · Open overview", count);
            AutomationProperties.SetName(BackgroundProcessesSummaryButton, description);
            ToolTipService.SetToolTip(BackgroundProcessesSummaryButton, description);
        }
        if (_activeProcessesSession == _session) RenderProcessesContent(processes);
        UpdateProcessesClock();
    }

    private void OnBackgroundProcessesSummaryClick(object sender, RoutedEventArgs e) => OpenProcessesTab();

    private void OpenProcessesTab()
    {
        if (_disposed || _session == Guid.Empty || _sessionTabNavigationBusy) return;
        if (ActiveSubagent is not null) ShowParentConversation();
        else SaveConversationOffset();
        ShowChatView(); BodyGrid.Visibility = Visibility.Collapsed;
        _processTabs.Add(_session); _activeProcessesSession = _session;
        if (_processesHost.Parent is null)
        {
            var parent = (Panel)ResearchHost.Parent; parent.Children.Add(_processesHost);
            Grid.SetRow(_processesHost, Grid.GetRow(ResearchHost)); Grid.SetColumn(_processesHost, Grid.GetColumn(ResearchHost));
        }
        _processesHost.Visibility = Visibility.Visible;
        _processesContentSignature = null;
        RenderProcessesContent(CurrentBackgroundProcesses());
        RenderSessionTabs();
        UpdateProcessesClock();
    }

    private void HideProcessesView()
    {
        _activeProcessesSession = null;
        _processesHost.Visibility = Visibility.Collapsed;
        UpdateProcessesClock();
    }

    private void RenderProcessesContent(IReadOnlyList<BackgroundProcessEntry> processes)
    {
        var signature = _session + "|" + string.Join("|", processes.Select(entry => entry.StepId + "\u001f" + entry.Title + "\u001f" + entry.StartedAt?.ToString("O", CultureInfo.InvariantCulture)));
        if (_processesContentSignature == signature)
        {
            RefreshProcessStatusTexts();
            return;
        }
        var offset = _processesContentOwner == _session && _processesHost.Content is ScrollViewer previous ? previous.VerticalOffset : 0;
        _processesContentSignature = signature; _processesContentOwner = _session;
        _processRows.Clear();
        var body = new StackPanel { Spacing = 16, Padding = new Thickness(24) };
        body.Children.Add(new TextBlock { Text = NativeText.Get("Hintergrundprozesse"), FontSize = 24 });
        if (processes.Count == 0)
            body.Children.Add(new TextBlock { Text = NativeText.Get("Derzeit laufen keine Hintergrundprozesse."), Foreground = ThemeBrush("MissumMutedTextBrush", 145), TextWrapping = TextWrapping.Wrap });
        else
        {
            var rows = new StackPanel { Spacing = 4 };
            var now = DateTimeOffset.UtcNow;
            foreach (var entry in processes) rows.Children.Add(ProcessRow(entry, now));
            body.Children.Add(rows);
        }
        var scroll = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (offset > 0) scroll.Loaded += (_, _) => scroll.ChangeView(null, offset, null, disableAnimation: true);
        _processesHost.Content = scroll;
    }

    /// <summary>The process itself opens its live tab; the button beside it ends only this process.</summary>
    private Grid ProcessRow(BackgroundProcessEntry entry, DateTimeOffset now)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(ProcessButton(entry, now));
        // The same round button as the prompt window's stop; the bindings keep its colours equal in every theme.
        var icon = new FontIcon { Glyph = "\uE71A", FontSize = 17 };
        icon.SetBinding(IconElement.ForegroundProperty, new Microsoft.UI.Xaml.Data.Binding { Source = SendIcon, Path = new PropertyPath("Foreground") });
        var stop = new Button { Style = (Style)Resources["ComposerRoundIconButtonStyle"], Content = icon, VerticalAlignment = VerticalAlignment.Center };
        stop.SetBinding(BackgroundProperty, new Microsoft.UI.Xaml.Data.Binding { Source = SendButton, Path = new PropertyPath("Background") });
        void ShowState()
        {
            var stopping = _stoppingProcesses.Contains(entry.StepId);
            stop.IsEnabled = !stopping;
            AutomationProperties.SetName(stop, NativeText.Get(stopping ? "Wird gestoppt …" : "Stoppen") + ": " + ProcessTitle(entry));
            ToolTipService.SetToolTip(stop, NativeText.Get(stopping ? "Wird gestoppt …" : "Beendet nur diesen Prozess. Der AI-Lauf arbeitet ohne ihn weiter."));
        }
        ShowState();
        stop.Click += async (_, _) =>
        {
            if (!_stoppingProcesses.Add(entry.StepId)) return;
            ShowState();
            // The row leaves the list with the step's own end; only a refused stop gives the button back.
            if (await CommandAsync("process.stop", new { sessionId = entry.SessionId, stepId = entry.StepId })) return;
            _stoppingProcesses.Remove(entry.StepId);
            ShowState();
        };
        Grid.SetColumn(stop, 1); row.Children.Add(stop);
        return row;
    }

    /// <summary>A row like a source link, without an icon: process title and its running time.</summary>
    private Button ProcessButton(BackgroundProcessEntry entry, DateTimeOffset now)
    {
        var button = SidebarButton(null, ProcessTitle(entry)); button.Padding = new(0, 6, 0, 6); button.MinHeight = 48; button.Height = double.NaN;
        var row = (Grid)button.Content;
        var oldTitle = row.Children.OfType<TextBlock>().Single();
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = ProcessTitle(entry), FontSize = 14, Foreground = ThemeBrush("MissumTextBrush", 230), TextTrimming = TextTrimming.CharacterEllipsis });
        var status = new TextBlock { Text = ProcessStatusText(entry, now), FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 145), TextTrimming = TextTrimming.CharacterEllipsis };
        labels.Children.Add(status);
        Grid.SetColumn(labels, Grid.GetColumn(oldTitle)); row.Children.Remove(oldTitle); row.Children.Add(labels);
        SetProcessRowDescription(button, entry, status.Text);
        button.Click += (_, _) => OpenBackgroundProcess(entry);
        _processRows[entry.StepId] = (entry, status, button);
        return button;
    }

    /// <summary>Row title in the interface language: tool label and command line.</summary>
    private static string ProcessTitle(BackgroundProcessEntry entry)
    {
        var label = NativeText.Get(Missum.Core.Coding.BackgroundProcessTools.Label(entry.Tool));
        return entry.Summary.Length > 0 ? label + ": " + entry.Summary : label;
    }

    private static string ProcessStatusText(BackgroundProcessEntry entry, DateTimeOffset now) => !NativeText.IsEnglish
        ? entry.StatusText(now)
        : entry.StartedAt is { } started ? "running for " + Missum.Core.Coding.BackgroundProcessTools.FormatClock(now - started) : "running …";

    private static void SetProcessRowDescription(Button button, BackgroundProcessEntry entry, string status)
    {
        AutomationProperties.SetName(button, ProcessTitle(entry) + " · " + status);
        ToolTipService.SetToolTip(button, ProcessTitle(entry) + "\n" + status);
    }

    private void RefreshProcessStatusTexts()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (entry, status, row) in _processRows.Values)
        {
            var text = ProcessStatusText(entry, now);
            if (status.Text == text) continue;
            status.Text = text;
            SetProcessRowDescription(row, entry, text);
        }
    }

    private void UpdateProcessesClock()
    {
        var needed = !_disposed && _activeProcessesSession == _session && _processRows.Count > 0;
        if (!needed) { _processesClock?.Stop(); return; }
        if (_processesClock is null)
        {
            _processesClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _processesClock.Tick += (_, _) => RunUiCallback("BackgroundProcesses.Clock", () =>
            {
                if (_disposed || _activeProcessesSession != _session) { _processesClock?.Stop(); return; }
                RefreshProcessStatusTexts();
            });
        }
        if (!_processesClock.IsEnabled) _processesClock.Start();
    }

    /// <summary>Opens the process's own tool tab with its live receipt (the readable command view).</summary>
    private void OpenBackgroundProcess(BackgroundProcessEntry entry)
    {
        if (_disposed || entry.SessionId != _session || _sessionTabNavigationBusy) return;
        var owner = entry.AgentId is { } agentId && _subagents.TryGetValue(agentId, out var child) ? child.Messages : _messages;
        if (owner.TryGetValue(entry.MessageId, out var message) && MessageSteps(message).Any(step => S(step, "id") == entry.StepId))
        {
            _ = OpenToolTabAsync(entry.MessageId, entry.StepId);
            return;
        }
        // A long-running step can lie outside the loaded tool window of its message. Its tab opens from the
        // compact header; the complete receipt is then loaded on demand like any deferred step.
        var tab = _toolTabs.FirstOrDefault(item => item.SessionId == _session && item.MessageId == entry.MessageId
            && item.StepId == entry.StepId && item.AgentId == entry.AgentId);
        if (tab is null)
        {
            tab = CreateToolTab(_session, entry.MessageId, entry.StepId, entry.AgentId);
            _toolTabs.Add(tab);
        }
        SetToolTabStep(tab, JsonSerializer.SerializeToElement(new
        {
            id = entry.StepId, tool = entry.Tool, status = "running", startedAt = entry.StartedAt, updatedAt = entry.UpdatedAt,
            agentId = entry.AgentId, detailsDeferred = true, displayHeader = new { version = 1, summary = entry.Summary },
        }));
        ShowToolTab(tab);
    }

    /// <summary>Live updates for a process tab whose step is outside the loaded message window.</summary>
    private void RefreshDetachedProcessTab(string messageId, JsonElement step)
    {
        if (_toolTabs.Count == 0) return;
        var stepId = S(step, "id");
        foreach (var tab in _toolTabs.Where(item => item.SessionId == _session && item.MessageId == messageId && item.StepId == stepId))
        {
            var owner = tab.AgentId is { } agentId && _subagents.TryGetValue(agentId, out var child) ? child.Messages : _messages;
            if (owner.TryGetValue(messageId, out var message) && MessageSteps(message).Any(item => S(item, "id") == stepId)) continue;
            SetToolTabStep(tab, step.Clone());
        }
    }

    private int RenderProcessesTab(int index)
    {
        if (!_processTabs.Contains(_session))
        {
            if (_processesTabContainer is not null) SessionTabsPanel.Children.Remove(_processesTabContainer);
            return index;
        }
        if (_processesTabContainer is null)
        {
            _processesTabButton = TabButton();
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(CreateTabIcon(""));
            content.Children.Add(new TextBlock { Text = NativeText.Get("Hintergrundprozesse"), FontSize = 13 });
            _processesTabButton.Content = content;
            _processesTabButton.Height = 30;
            _processesTabButton.Padding = new Thickness(10, 0, 5, 0);
            _processesTabButton.Click += (_, _) => OpenProcessesTab();
            var close = TabButton();
            close.Content = CreateTabIcon("", 11);
            close.Width = 24; close.Height = 24;
            close.Margin = new Thickness(0, 0, 3, 0);
            close.VerticalAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(close, NativeText.Get("Hintergrundprozesse-Tab schließen"));
            AutomationProperties.SetName(close, NativeText.Get("Hintergrundprozesse-Tab schließen"));
            close.Click += (_, _) =>
            {
                _processTabs.Remove(_session);
                if (_activeProcessesSession == _session) ShowChatView();
                RenderSessionTabs();
            };
            var row = new Grid();
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(_processesTabButton); Grid.SetColumn(close, 1); row.Children.Add(close);
            _processesTabContainer = new Border { Child = row };
            AutomationProperties.SetName(_processesTabButton, NativeText.Get("Hintergrundprozesse"));
        }
        ApplyTabAppearance(_processesTabContainer, _processesTabButton!, _activeProcessesSession == _session);
        PositionTab(_processesTabContainer, index);
        return index + 1;
    }
}
