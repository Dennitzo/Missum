using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Controls;
using Missum.App.Services;

namespace Missum.App.Pages;

/// <summary>
/// Right sidebar entry "Hintergrundprozesse" with the session's running processes listed below it: the local ones
/// (detachable tools such as coding.command or math.formalProof) and the images that are being drawn. A row opens
/// the process's own live tool tab; its stop button appears under the pointer. The list follows tool-step events
/// only, so a finished process disappears at once.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private readonly BackgroundProcessList _backgroundProcesses = new();
    private readonly Dictionary<string, ProcessRowView> _processRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stoppingProcesses = new(StringComparer.Ordinal);

    private DispatcherTimer? _processesDue;

    private sealed class ProcessRowView(BackgroundProcessEntry entry, Grid root, TextBlock title, Button open, Button stop)
    {
        internal BackgroundProcessEntry Entry { get; set; } = entry;
        internal Grid Root { get; } = root;
        internal TextBlock Title { get; } = title;
        internal Button Open { get; } = open;
        internal Button Stop { get; } = stop;
        internal bool PointerOver { get; set; }
        internal bool Focused { get; set; }
    }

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
        var now = DateTimeOffset.UtcNow;
        var current = CurrentBackgroundProcesses();
        var processes = current.Where(entry => entry.TimeUntilShown(now) <= TimeSpan.Zero).ToArray();
        ShowNextProcessWhenDue(current.Select(entry => entry.TimeUntilShown(now)).Where(static wait => wait > TimeSpan.Zero).DefaultIfEmpty().Min());
        // The entry is always shown, also with 0 running processes.
        BackgroundProcessesPanel.Visibility = Visibility.Visible;
        var count = processes.Length.ToString("N0", CultureInfo.CurrentCulture);
        if (BackgroundProcessesSummaryCount.Text != count) BackgroundProcessesSummaryCount.Text = count;
        // Rows are kept while their process runs, so one that ends never takes the button away under the pointer.
        var running = processes.Select(static entry => entry.StepId).ToHashSet(StringComparer.Ordinal);
        foreach (var (stepId, row) in _processRows.Where(pair => !running.Contains(pair.Key)).ToArray())
        {
            BackgroundProcessesList.Children.Remove(row.Root);
            _processRows.Remove(stepId);
            _stoppingProcesses.Remove(stepId);
        }
        for (var index = 0; index < processes.Length; index++)
        {
            var entry = processes[index];
            if (_processRows.TryGetValue(entry.StepId, out var row))
            {
                if (row.Entry == entry) continue;
                row.Entry = entry;
            }
            else
            {
                row = CreateProcessRow(entry);
                _processRows[entry.StepId] = row;
                BackgroundProcessesList.Children.Insert(Math.Min(index, BackgroundProcessesList.Children.Count), row.Root);
            }
            ShowProcessRow(row);
        }
        BackgroundProcessesList.Visibility = processes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A quiet process sends no further event, so the list looks again when the next one has run long enough.</summary>
    private void ShowNextProcessWhenDue(TimeSpan wait)
    {
        if (wait <= TimeSpan.Zero) { _processesDue?.Stop(); return; }
        if (_processesDue is null)
        {
            _processesDue = new DispatcherTimer();
            _processesDue.Tick += (_, _) => { _processesDue.Stop(); RunUiCallback("BackgroundProcesses.Due", RenderBackgroundProcesses); };
        }
        _processesDue.Stop();
        _processesDue.Interval = wait + TimeSpan.FromMilliseconds(20);
        _processesDue.Start();
    }

    /// <summary>One line in the size of the plan entries: the process, cut off at the edge, and its stop button.</summary>
    private ProcessRowView CreateProcessRow(BackgroundProcessEntry entry)
    {
        var root = new Grid { ColumnSpacing = 4, MinHeight = 26, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        root.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = new TextBlock { FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI Variable Text"), FontSize = 13, LineHeight = 19,
            MaxLines = 1, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = NativeThemeBrushes.Text };
        var open = TabButton();
        open.Content = title; open.Padding = new(0, 3, 0, 3); open.MinWidth = 0; open.MinHeight = 0; open.Height = double.NaN;
        open.HorizontalAlignment = HorizontalAlignment.Stretch; open.HorizontalContentAlignment = HorizontalAlignment.Left;
        root.Children.Add(open);
        var stop = TabButton();
        // A filled square in the text colour (white on dark, black on light), flush right with the counts above.
        stop.Content = new Border { Width = 11, Height = 11, CornerRadius = new(2.5), Background = NativeThemeBrushes.Text };
        stop.Width = 20; stop.Height = 20; stop.HorizontalContentAlignment = HorizontalAlignment.Right;
        stop.HorizontalAlignment = HorizontalAlignment.Right; stop.VerticalAlignment = VerticalAlignment.Center; stop.Visibility = Visibility.Collapsed;
        Grid.SetColumn(stop, 1); root.Children.Add(stop);
        var row = new ProcessRowView(entry, root, title, open, stop);
        // Running time and progress are read when the hint opens, so nothing has to tick in the sidebar.
        var hint = new ToolTip();
        hint.Opened += (_, _) => hint.Content = ProcessTitle(row.Entry) + "\n" + ProcessStatusText(row.Entry, DateTimeOffset.UtcNow);
        ToolTipService.SetToolTip(open, hint);
        void ShowStop() => stop.Visibility = row.PointerOver || row.Focused || _stoppingProcesses.Contains(row.Entry.StepId)
            ? Visibility.Visible : Visibility.Collapsed;
        root.PointerEntered += (_, _) => { row.PointerOver = true; ShowStop(); };
        root.PointerExited += (_, _) => { row.PointerOver = false; ShowStop(); };
        root.PointerCanceled += (_, _) => { row.PointerOver = false; ShowStop(); };
        root.PointerCaptureLost += (_, _) => ShowStop();
        // The keyboard reaches the button the same way: it appears with the focus of its row.
        root.GotFocus += (_, args) =>
        {
            row.Focused = args.OriginalSource is Control { FocusState: FocusState.Keyboard };
            ShowStop();
        };
        root.LostFocus += (_, _) => { row.Focused = false; if (!row.PointerOver) DispatcherQueue.TryEnqueue(ShowStop); };
        open.Click += (_, _) => OpenBackgroundProcess(row.Entry);
        stop.Click += async (_, _) =>
        {
            var current = row.Entry;
            if (!_stoppingProcesses.Add(current.StepId)) return;
            ShowProcessRow(row);
            // The row leaves the list with the step's own end; only a refused stop gives the button back.
            if (await CommandAsync("process.stop", new { sessionId = current.SessionId, stepId = current.StepId, tool = current.Tool })) return;
            _stoppingProcesses.Remove(current.StepId);
            ShowProcessRow(row); ShowStop();
        };
        return row;
    }

    private void ShowProcessRow(ProcessRowView row)
    {
        var name = ProcessName(row.Entry);
        if (row.Title.Text != name) row.Title.Text = name;
        AutomationProperties.SetName(row.Open, ProcessTitle(row.Entry));
        var stopping = _stoppingProcesses.Contains(row.Entry.StepId);
        row.Stop.IsEnabled = !stopping;
        row.Stop.Opacity = stopping ? 0.4 : 1;
        AutomationProperties.SetName(row.Stop, NativeText.Get(stopping ? "Wird gestoppt …" : "Stoppen") + ": " + ProcessTitle(row.Entry));
        ToolTipService.SetToolTip(row.Stop, NativeText.Get(stopping ? "Wird gestoppt …" : "Beendet nur diesen Prozess. Der AI-Lauf arbeitet ohne ihn weiter."));
    }

    /// <summary>The name in the list: a command is its own name, every other process keeps its title. Always one line.</summary>
    private static string ProcessName(BackgroundProcessEntry entry) =>
        (entry.Tool == Missum.Ai.Contracts.ClientToolNames.CodingCommand && entry.Summary.Length > 0 ? entry.Summary : ProcessTitle(entry)).ReplaceLineEndings(" ");

    /// <summary>Full title in the interface language: tool label and command line.</summary>
    private static string ProcessTitle(BackgroundProcessEntry entry)
    {
        var label = NativeText.Get(Missum.Core.Coding.BackgroundProcessTools.Label(entry.Tool));
        return entry.Summary.Length > 0 ? label + ": " + entry.Summary : label;
    }

    private static string ProcessStatusText(BackgroundProcessEntry entry, DateTimeOffset now)
    {
        if (!NativeText.IsEnglish) return entry.StatusText(now);
        var progress = entry.IsWaiting ? "waiting for the previous image"
            : entry.Progress.Replace("Bildmodell wird geladen", "loading the image model", StringComparison.Ordinal)
                .Replace("Bild ", "Image ", StringComparison.Ordinal).Replace("Schritt ", "Step ", StringComparison.Ordinal)
                .Replace(" von ", " of ", StringComparison.Ordinal);
        if (entry.IsWaiting) return progress;
        var running = entry.StartedAt is { } started ? "running for " + Missum.Core.Coding.BackgroundProcessTools.FormatClock(now - started) : "running …";
        return progress.Length > 0 ? running + " · " + progress : running;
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
}
