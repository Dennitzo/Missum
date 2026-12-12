using System.Text.Json;
using System.Runtime.CompilerServices;
using Missum.App.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private readonly List<SessionTabState> _sessionTabs = [];
    private bool _sessionTabNavigationBusy;
    private static readonly ConditionalWeakTable<FrameworkElement, TabAppearanceState> TabAppearanceStates = new();

    // Tabs describe views inside the current session. New session views can be
    // added per mode without turning other chats into tabs.
    private static readonly Dictionary<string, SessionViewKind[]> SessionViewLayouts =
        new Dictionary<string, SessionViewKind[]>(StringComparer.Ordinal)
        {
            ["general"] = [SessionViewKind.Chat],
            ["coding"] = [SessionViewKind.Chat],
            ["claudescience"] = [SessionViewKind.Chat, SessionViewKind.Research, SessionViewKind.Lean],
            ["claudemeetings"] = [SessionViewKind.Meeting, SessionViewKind.Transcript, SessionViewKind.Notes, SessionViewKind.Whiteboard],
            ["modelhub"] = [],
            ["company"] = [SessionViewKind.CompanyOverview, SessionViewKind.Chat, SessionViewKind.CompanyDatabase, SessionViewKind.CompanySettings],
        };

    // The Science publication uses the full width: opening it hides the right sidebar until the chat is shown
    // again. The saved sidebar preference stays untouched.
    private bool _fullWidthHidesInspector = true;

    private bool FullWidthViewActive => (_activeResearchSessionId is { } research && research == _session)
        || (_activeLeanSession is { } lean && lean == _session);

    private SessionViewKind[] CurrentSessionViewLayout() =>
        SessionViewLayouts.TryGetValue(_mode, out var configured) ? configured : SessionViewLayouts["general"];

    /// <summary>Call after assigning the active session and its complete coordinator snapshot.</summary>
    private void SyncSessionTabs()
    {
        if (_disposed) return;
        SyncReviewSession();
        SyncToolTabsSession();
        SyncPlanModeTabsSession();
        var snapshotMode = S(_snapshot, "chatMode", _mode);
        var knownSessions = new Dictionary<Guid, string>();
        foreach (var session in Items(_snapshot, "sessions"))
        {
            if (!Guid.TryParse(S(session, "id"), out var id)) continue;
            knownSessions[id] = S(session, "title", "Neue Sitzung");
        }

        // A tab bar belongs to one session. The sidebar remains the place where
        // users switch between sessions inside their fixed project.
        foreach (var removed in _sessionTabs.Where(tab => tab.Id != _session || tab.Mode != snapshotMode).ToArray())
        {
            SessionTabsPanel.Children.Remove(removed.Container);
            _sessionTabs.Remove(removed);
        }

        foreach (var tab in _sessionTabs)
        {
            if (knownSessions.TryGetValue(tab.Id, out var title)) tab.Title = NormalizeTabTitle(title);
        }
        if (_session != Guid.Empty && _sessionTabs.All(tab => tab.Id != _session))
            _sessionTabs.Add(CreateSessionTab(_session, NormalizeTabTitle(knownSessions.GetValueOrDefault(_session)), snapshotMode));

        RenderSessionTabs();
    }

    private SessionTabState CreateSessionTab(Guid sessionId, string title, string mode)
    {
        var label = new TextBlock
        {
            Text = title,
            FontFamily = new FontFamily("Segoe UI Variable Text"),
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 184,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(CreateTabIcon("\uE8F2"));
        content.Children.Add(label);
        var select = TabButton();
        select.Content = content;
        select.Padding = new Thickness(10, 0, 10, 0);
        select.HorizontalContentAlignment = HorizontalAlignment.Left;
        select.MinWidth = 72;
        select.Height = 30;
        var border = new Border
        {
            Height = 32,
            MaxWidth = 258,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(0),
            Child = select,
        };
        var tab = new SessionTabState(sessionId, title, mode, border, label, select);
        select.Click += async (_, _) => await ActivateSessionTabAsync(tab.Id);
        return tab;
    }

    private void RenderSessionTabs()
    {
        if (SessionTabsPanel.Spacing != 6) SessionTabsPanel.Spacing = 6;
        var layout = CurrentSessionViewLayout();
        if (!layout.Contains(SessionViewKind.Research) && _researchTabButton is not null)
            SessionTabsPanel.Children.Remove(_researchTabButton);
        if (!layout.Contains(SessionViewKind.Lean) && _leanTabButton is not null)
            SessionTabsPanel.Children.Remove(_leanTabButton);

        if (!layout.Contains(SessionViewKind.Meeting))
            foreach (var button in _meetingTabButtons.Values) SessionTabsPanel.Children.Remove(button);
        else
            foreach (var tab in _sessionTabs) SessionTabsPanel.Children.Remove(tab.Container);

        if (!layout.Contains(SessionViewKind.CompanyOverview)) RemoveCompanyTabs();
        var position = 0;
        foreach (var view in layout)
        {
            if (view is SessionViewKind.CompanyOverview or SessionViewKind.CompanyDatabase or SessionViewKind.CompanySettings)
            {
                if (_session != Guid.Empty) position = RenderCompanyTab(view, position);
                continue;
            }
            if (view is SessionViewKind.Meeting or SessionViewKind.Transcript or SessionViewKind.Notes or SessionViewKind.Whiteboard)
            {
                position = RenderMeetingTab(view, position);
                continue;
            }
            if (view == SessionViewKind.Research)
            {
                if (_session != Guid.Empty)
                {
                    RenderResearchTab(position);
                    position++;
                }
                continue;
            }
            if (view == SessionViewKind.Lean)
            {
                if (_session != Guid.Empty)
                {
                    RenderLeanTab(position);
                    position++;
                }
                continue;
            }

            var tab = _sessionTabs.FirstOrDefault(item => item.Id == _session);
            if (tab is null) continue;
            var active = ActiveSubagent is null && tab.Id == _session && _activeReviewRunId is null && _activeResearchSessionId is null && _activeLeanSession is null && _activeSourcesSession is null && _activeProcessesSession is null && _activeSubagentOverviewSession is null && _activeToolTab is null && _activeWorkingPlanSession is null && _activePlanModeTab is null && _activeCompanyView is null;
            SetTabText(tab.Label, IsCompanyMode ? "Chat" : DisplaySessionTitle(tab.Title));
            ApplyTabAppearance(tab.Container, tab.Select, active);
            SetTabEnabled(tab.Select, !_sessionTabNavigationBusy);
            SetTabToolTip(tab.Select, tab.Title);
            SetTabName(tab.Select, NativeText.Format("Chat-Tab: {0}", "Chat tab: {0}", DisplaySessionTitle(tab.Title)));
            SetTabHelp(tab.Select, active ? "Aktiver Chat" : "Chat öffnen");
            PositionTab(tab.Container, position);
            position++;
        }
        RenderReviewTabs(RenderPublicationSectionTabs(RenderToolTabs(RenderSubagentOverviewTab(RenderSourcesTab(RenderProcessesTab(RenderSubagentTabs(RenderPlanModeTabs(RenderWorkingPlanTab(position)))))))));
    }

    private async Task ActivateSessionTabAsync(Guid sessionId)
    {
        if (_sessionTabNavigationBusy || _disposed) return;
        ShowChatView();
        ShowParentConversation();
        if (sessionId == _session) { RenderSessionTabs(); return; }
        _sessionTabNavigationBusy = true;
        RenderSessionTabs();
        try
        {
            await NavigateAsync("session.open", new { sessionId });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { ShowError(exception.Message); }
        finally
        {
            _sessionTabNavigationBusy = false;
            if (!_disposed) SyncSessionTabs();
        }
    }

    private static void ApplyTabAppearance(Button control, bool active)
    {
        var state = TabAppearanceStates.GetValue(control, static _ => new TabAppearanceState());
        if (state.Initialized && state.Active == active) return;
        if (!state.Initialized)
        {
            control.Height = 32;
            control.CornerRadius = new CornerRadius(8);
            control.BorderThickness = new Thickness(App.Current.IsLiquidGlassEnabled ? 1 : 0);
            control.FontFamily = new FontFamily("Segoe UI Variable Text");
            control.FontSize = 13;
        }
        // Match the selected project session; selection is a filled surface,
        // never an accent outline. The shared brush also tracks live theme changes.
        control.Background = active ? ThemeBrush("MissumSelectionBrush", 46) : GlassControlOr(ThemeBrush("MissumLayerStrongBrush", 29));
        control.BorderBrush = GlassRimOr(state.TransparentBorder);
        control.Foreground = ThemeBrush(active ? "MissumTextBrush" : "MissumMutedTextBrush", active ? (byte)242 : (byte)170);
        state.Initialized = true;
        state.Active = active;
    }

    private static void ApplyTabAppearance(Border container, Button select, bool active)
    {
        var state = TabAppearanceStates.GetValue(container, static _ => new TabAppearanceState());
        if (state.Initialized && state.Active == active) return;
        if (!state.Initialized)
        {
            container.Height = 32;
            container.CornerRadius = new CornerRadius(8);
            container.BorderThickness = new Thickness(App.Current.IsLiquidGlassEnabled ? 1 : 0);
            select.FontFamily = new FontFamily("Segoe UI Variable Text");
            select.FontSize = 13;
        }
        container.Background = active ? ThemeBrush("MissumSelectionBrush", 46) : GlassControlOr(ThemeBrush("MissumLayerStrongBrush", 29));
        container.BorderBrush = GlassRimOr(state.TransparentBorder);
        select.Foreground = ThemeBrush(active ? "MissumTextBrush" : "MissumMutedTextBrush", active ? (byte)242 : (byte)170);
        state.Initialized = true;
        state.Active = active;
    }

    // Retain controls at an unchanged position. Detaching an already visible
    // tab discards WinUI's hover/focus state on every background projection.
    private void PositionTab(FrameworkElement tab, int index)
    {
        var position = Math.Clamp(index, 0, SessionTabsPanel.Children.Count);
        if (position < SessionTabsPanel.Children.Count && ReferenceEquals(SessionTabsPanel.Children[position], tab)) return;
        SessionTabsPanel.Children.Remove(tab);
        SessionTabsPanel.Children.Insert(Math.Min(position, SessionTabsPanel.Children.Count), tab);
    }

    private static void SetTabText(TextBlock label, string value) { if (label.Text != value) label.Text = value; }
    private static void SetTabEnabled(Button control, bool enabled) { if (control.IsEnabled != enabled) control.IsEnabled = enabled; }
    private static void SetTabToolTip(Button target, string value) { if (ToolTipService.GetToolTip(target) as string != value) ToolTipService.SetToolTip(target, value); }
    private static void SetTabName(Button target, string value) { if (AutomationProperties.GetName(target) != value) AutomationProperties.SetName(target, value); }
    private static void SetTabHelp(Button target, string value) { if (AutomationProperties.GetHelpText(target) != value) AutomationProperties.SetHelpText(target, value); }
    private static FontIcon CreateTabIcon(string glyph, double fontSize = 13) => new()
    {
        Glyph = glyph,
        FontSize = fontSize,
        Foreground = NativeIconPalette.BrushFor("navigation"),
    };

    private static void SetTabCloseForeground(Button close)
    {
        var brush = NativeIconPalette.BrushFor("navigation");
        if (!ReferenceEquals(close.Foreground, brush)) close.Foreground = brush;
    }

    private sealed class TabAppearanceState
    {
        public bool Initialized { get; set; }
        public bool Active { get; set; }
        public SolidColorBrush TransparentBorder { get; } = new(Microsoft.UI.Colors.Transparent);
    }

    private static Button TabButton()
    {
        var button = new Button
        {
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            CornerRadius = new CornerRadius(6),
        };
        button.Resources["ButtonBackgroundPointerOver"] = ThemeBrush("MissumHoverBrush", 53);
        button.Resources["ButtonBackgroundPressed"] = ThemeBrush("MissumPressedBrush", 62);
        return button;
    }

    private static string NormalizeTabTitle(string? title) => string.IsNullOrWhiteSpace(title) ? "Neue Sitzung" : title;

    private static string DisplaySessionTitle(string title) => title == "Neue Sitzung" ? NativeText.Get(title) : title;

    private enum SessionViewKind
    {
        Chat,
        Research,
        Meeting,
        Notes,
        Whiteboard,
        Transcript,
        Lean,
        CompanyOverview,
        CompanyDatabase,
        CompanySettings,
    }

    private sealed class SessionTabState(Guid id, string title, string mode, Border container, TextBlock label, Button select)
    {
        public Guid Id { get; } = id;
        public string Title { get; set; } = title;
        public string Mode { get; } = mode;
        public Border Container { get; } = container;
        public TextBlock Label { get; } = label;
        public Button Select { get; } = select;
    }
}
