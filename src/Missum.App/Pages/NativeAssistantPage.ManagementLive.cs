using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Missum.App.Controls;
using Missum.App.Services;
using Missum.Core.Company;
using Missum.Core.Models;

namespace Missum.App.Pages;

/// <summary>
/// Live view of the AI run in management mode: which session works right now (spinner on the project in the
/// sidebar) and what it answers (session card at the top of the „Übersicht“ view). Fed by every run update, whoever
/// started the run, so the owner never has to switch modes to follow the company.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private sealed record LiveRunOwner(string CompanyId, string? AreaId, string Label);

    private bool _liveHooked;
    /// <summary>Session of the run that is working right now (any mode), or null.</summary>
    private Guid? _liveRunSession;
    private ChatMessage? _liveMessage;
    private string? _liveStatus;
    private readonly Dictionary<Guid, LiveRunOwner?> _liveOwners = [];
    private readonly Dictionary<string, ProgressRing> _mgmtAreaRings = new(StringComparer.Ordinal);
    private Border? _liveCard;
    private TextBlock? _liveTitle;
    private StackPanel? _liveBlocks;
    private readonly Dictionary<string, FrameworkElement> _liveBlockCache = new(StringComparer.Ordinal);
    private ScrollViewer? _liveScroll;
    private Guid? _liveCardMessage;
    private DateTimeOffset _liveUpdatedAt;

    private static MissumAiAssistantService LiveAssistant => App.Current.GetService<MissumAiAssistantService>();

    private void EnsureLiveFeed()
    {
        if (_liveHooked) return;
        _liveHooked = true;
        LiveAssistant.LiveUpdate += update => DispatcherQueue.TryEnqueue(() => OnLiveUpdate(update));
        // A run that was already working when the cockpit opened.
        SyncLiveRunState();
    }

    private void OnLiveUpdate(MissumAiAssistantUpdate update)
    {
        var sessionId = update.Message.SessionId;
        _liveUpdatedAt = DateTimeOffset.UtcNow;
        var ended = update.Kind is MissumAiAssistantUpdateKind.Completed or MissumAiAssistantUpdateKind.Cancelled or MissumAiAssistantUpdateKind.Failed;
        var changedSession = _liveRunSession != sessionId;
        _liveRunSession = ended ? null : sessionId;
        if (update.Kind != MissumAiAssistantUpdateKind.SubagentChanged) _liveMessage = update.Message;
        _liveStatus = update.Kind switch
        {
            MissumAiAssistantUpdateKind.Completed => "Abgeschlossen",
            MissumAiAssistantUpdateKind.Cancelled => "Abgebrochen",
            MissumAiAssistantUpdateKind.Failed => "Fehlgeschlagen",
            _ => update.Status is { Length: > 0 } status ? status : _liveStatus,
        };
        if (changedSession || ended) UpdateSidebarActivity();
        if (!_liveOwners.ContainsKey(sessionId)) _ = ResolveLiveOwnerAsync(sessionId);
        else UpdateLiveCard();
    }

    /// <summary>Re-reads the authoritative state: no active run means nothing is spinning (also after a missed end).</summary>
    private void SyncLiveRunState()
    {
        // A fresh update wins over the polled state; a run that ended without its last update is cleared.
        if (LiveAssistant.ActiveSessionId is { } active) _liveRunSession = active;
        else if (DateTimeOffset.UtcNow - _liveUpdatedAt > TimeSpan.FromSeconds(10)) _liveRunSession = null;
        if (_liveRunSession is not { } session) return;
        if (!_liveOwners.ContainsKey(session)) _ = ResolveLiveOwnerAsync(session);
        // Opened during a run (or after a restart): show its current state now, not only from its next update.
        if (_liveMessage?.SessionId != session) _ = LoadLiveMessageAsync(session);
    }

    private Guid? _liveLoading;

    /// <summary>The newest assistant message of the working session from the database; later updates replace it.</summary>
    private async Task LoadLiveMessageAsync(Guid sessionId)
    {
        if (_liveLoading == sessionId) return;
        _liveLoading = sessionId;
        try
        {
            var chats = App.Current.GetService<Missum.Core.Contracts.IChatRepository>();
            var messages = await Task.Run(() => chats.ListMessagesAsync(sessionId));
            var newest = messages.Where(static message => message.Role == ChatRole.Assistant).MaxBy(static message => message.CreatedAt);
            // A live update that arrived meanwhile is newer than the stored state.
            if (newest is null || _liveMessage?.SessionId == sessionId) return;
            _liveMessage = newest;
            UpdateLiveCard();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
        finally
        {
            if (_liveLoading == sessionId) _liveLoading = null;
        }
    }

    private async Task ResolveLiveOwnerAsync(Guid sessionId)
    {
        _liveOwners[sessionId] = null;
        try
        {
            var context = await Task.Run(() => Companies.ResolveSessionAsync(sessionId));
            LiveRunOwner? owner = null;
            if (context is not null)
            {
                var label = context.IsManagement ? "Geschäftsführung" : context.Area?.Name ?? context.Company.Name;
                if (context.TaskId is { } taskId && await context.Ledger.GetAsync(taskId) is { } task) label = taskId + " · " + task.Title + " · " + label;
                // The sidebar lists approved projects (BER), the session context knows the same area by its id.
                owner = new LiveRunOwner(context.Company.Id, context.IsManagement ? null : context.Area?.Id, label);
            }
            _liveOwners[sessionId] = owner;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or CompanyValidationException or Microsoft.Data.Sqlite.SqliteException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
        UpdateSidebarActivity();
        UpdateLiveCard();
    }

    /// <summary>The area (approved project) whose session is working right now, in the shown company.</summary>
    private string? LiveAreaId =>
        _liveRunSession is { } session && _liveOwners.GetValueOrDefault(session) is { } owner && owner.CompanyId == _mgmtLedger?.CompanyId ? owner.AreaId : null;

    private void UpdateManagementAreaRings()
    {
        var active = LiveAreaId;
        foreach (var (areaId, ring) in _mgmtAreaRings)
        {
            var busy = areaId == active;
            ring.IsActive = busy;
            ring.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static ProgressRing SidebarRing() => new()
    {
        Width = 14, Height = 14, MinWidth = 14, MinHeight = 14,
        Foreground = NativeIconPalette.BrushFor("navigation"), IsActive = false, Visibility = Visibility.Collapsed,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right,
    };

    // ── Session card in the „Übersicht“ view ────────────────────────────────────

    /// <summary>The view with the session card: the one titled „Übersicht“, otherwise the first view of the cockpit.</summary>
    private string? LiveCardViewId =>
        (_mgmtViews.FirstOrDefault(static view => view.Title.Trim().Equals("Übersicht", StringComparison.OrdinalIgnoreCase)) ?? _mgmtViews.FirstOrDefault())?.Id;

    /// <summary>Visible height of the session card: five lines of the chat's body text.</summary>
    private const double LiveCardLines = 5;

    private static readonly System.Text.Json.JsonSerializerOptions LiveStepJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>
    /// The card „Sitzung“: the course of the working session with the chat window's own building blocks (answer
    /// text and tool steps), five lines high, following the newest line. One instance for the page lifetime.
    /// </summary>
    private Border LiveCard()
    {
        if (_liveCard is not null)
        {
            if (_liveCard.Parent is Panel parent) parent.Children.Remove(_liveCard);
            UpdateLiveCard();
            return _liveCard;
        }
        var panel = new StackPanel { Spacing = 8 };
        _liveTitle = new TextBlock { Text = NativeText.Get("Sitzung"), FontSize = 15, FontWeight = FontWeights.SemiBold };
        panel.Children.Add(_liveTitle);
        _liveBlocks = new StackPanel { Spacing = 10 };
        _liveScroll = new ScrollViewer
        {
            Content = _liveBlocks, Height = LiveCardLines * NativeStreamingMarkdown.BodyLineHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled,
        };
        panel.Children.Add(_liveScroll);
        _liveCard = ManagementCard(panel);
        AutomationProperties.SetName(_liveCard, NativeText.Get("Sitzung"));
        UpdateLiveCard();
        return _liveCard;
    }

    private void UpdateLiveCard()
    {
        UpdateManagementAreaRings();
        if (_liveCard is null || _liveBlocks is null || _liveScroll is null) return;
        var message = _liveMessage;
        var owner = message is null ? null : _liveOwners.GetValueOrDefault(message.SessionId);
        if (message is null || owner is null || owner.CompanyId != _mgmtLedger?.CompanyId) return;
        if (_liveCardMessage != message.Id)
        {
            _liveCardMessage = message.Id;
            _liveBlockCache.Clear();
            _liveBlocks.Children.Clear();
        }
        var atEnd = _liveScroll.ScrollableHeight - _liveScroll.VerticalOffset < 24;
        RenderLiveBlocks(message);
        if (atEnd) DispatcherQueue.TryEnqueue(() => _liveScroll?.ChangeView(null, _liveScroll.ScrollableHeight, null, true));
    }

    /// <summary>
    /// Answer text and tool steps in the order of the chat window, with its controls: text sections as streaming
    /// markdown, tool steps as the chat's step rows. Existing blocks are updated, not rebuilt.
    /// </summary>
    private void RenderLiveBlocks(ChatMessage message)
    {
        var content = message.Content ?? string.Empty;
        var desired = new List<FrameworkElement>();
        var offset = 0;
        var number = 0;
        void Text(string key, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (!_liveBlockCache.TryGetValue(key, out var element) || element is not NativeStreamingMarkdown markdown)
                _liveBlockCache[key] = element = new NativeStreamingMarkdown(text);
            else if (markdown.Source != text) markdown.UpdateText(text);
            desired.Add(element);
        }
        foreach (var step in message.ToolSteps ?? [])
        {
            if (step.Tool is "assistant.continuation" or "context.compact" or "assistant.steering" or "assistant.answer" or "subagent" or "subagent.completed") continue;
            var next = Math.Clamp(step.ContentOffset ?? offset, offset, content.Length);
            Text("text:" + offset, content[offset..next]);
            offset = next;
            if (step.Tool == "assistant.narration") { Text("narration:" + step.Id, step.Detail ?? string.Empty); continue; }
            var key = "step:" + step.Id;
            if (!_liveBlockCache.TryGetValue(key, out var view) || view is not ToolStepView)
                _liveBlockCache[key] = view = new ToolStepView { ScrollOwner = _liveScroll, DefaultExpanded = false };
            var display = step with { DisplayHeader = AssistantToolStepHeaders.Create(step), DetailsDeferred = false };
            ((ToolStepView)view).Update(System.Text.Json.JsonSerializer.SerializeToElement(display, LiveStepJson), step.Tool == "assistant.activity" ? number : ++number);
            desired.Add(view);
        }
        Text("text:" + offset, content[offset..]);
        var keep = desired.ToHashSet();
        foreach (var old in _liveBlocks!.Children.OfType<FrameworkElement>().Where(child => !keep.Contains(child)).ToArray()) _liveBlocks.Children.Remove(old);
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < _liveBlocks.Children.Count && ReferenceEquals(_liveBlocks.Children[index], desired[index])) continue;
            _liveBlocks.Children.Remove(desired[index]);
            _liveBlocks.Children.Insert(index, desired[index]);
        }
        foreach (var stale in _liveBlockCache.Where(pair => !keep.Contains(pair.Value)).Select(pair => pair.Key).ToArray()) _liveBlockCache.Remove(stale);
    }
}
