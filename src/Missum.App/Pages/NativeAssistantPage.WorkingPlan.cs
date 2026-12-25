using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NoteIcon = Microsoft.UI.Xaml.Shapes.Path;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private DateTimeOffset _workingPlanUpdatedAt;
    private NativeWorkingPlanProjection.Snapshot _workingPlan = NativeWorkingPlanProjection.Snapshot.Empty;
    private NativeWorkingPlanProjection.Snapshot? _renderedWorkingPlan;
    private readonly NativeWorkingPlanView _workingPlanView = new();
    private readonly ContentControl _workingPlanHost = new() { Visibility = Visibility.Collapsed,
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ScrollViewer _workingPlanScroll = new() { Padding = new(28, 20, 28, 28),
        HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _workingPlanScope = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap,
        Foreground = ThemeBrush("MissumMutedTextBrush", 160), Visibility = Visibility.Collapsed };
    private Button? _workingPlanTabButton;
    private Button? _workingPlanTabCloseButton;
    private Border? _workingPlanTabContainer;
    private bool _workingPlanTabOpen;
    private readonly NativeWorkingPlanView _inspectorWorkingPlanView = new(compact: true);
    private NativeWorkingPlanProjection.Snapshot? _renderedInspectorWorkingPlan;
    private Button? _inspectorWorkingPlanHeader;
    private Guid? _activeWorkingPlanSession;
    private string? _workingPlanAgentId;
    private long _workingPlanNavigation;
    private string? _workingPlanScrollOwner;

    private bool HasWorkingPlanTab => _session != Guid.Empty && _workingPlanTabOpen;

    private void ObserveWorkingPlan(JsonElement data, bool sessionChanged = false)
    {
        if (sessionChanged)
        {
            _workingPlanUpdatedAt = default;
            _workingPlan = NativeWorkingPlanProjection.Snapshot.Empty;
            _renderedWorkingPlan = null;
            _workingPlanTabOpen = false;
            HideWorkingPlanView();
        }
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("workingPlan", out var plan))
        {
            var updated = DateTimeOffset.TryParse(S(plan, "updatedAt"), out var time) ? time : default;
            // An asynchronous durable read can finish after a newer live receipt.
            if (sessionChanged || updated >= _workingPlanUpdatedAt)
            {
                _workingPlanUpdatedAt = updated;
                _workingPlan = NativeWorkingPlanProjection.Read(plan);
            }
        }
        RefreshWorkingPlanTab();
        if (!sessionChanged) RenderSessionTabs();
    }

    private int RenderWorkingPlanTab(int position)
    {
        if (!HasWorkingPlanTab)
        {
            if (_workingPlanTabContainer is not null) SessionTabsPanel.Children.Remove(_workingPlanTabContainer);
            if (_activeWorkingPlanSession is not null) ShowChatView();
            return position;
        }
        if (_workingPlanTabButton is null)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(CreateWorkingPlanTabIcon());
            row.Children.Add(new TextBlock { Text = NativeText.Get("Arbeitsplan"), FontSize = 13 });
            _workingPlanTabButton = TabButton();
            _workingPlanTabButton.Content = row;
            _workingPlanTabButton.Height = 30;
            _workingPlanTabButton.Padding = new(10, 0, 5, 0);
            _workingPlanTabButton.Click += async (_, _) => await OpenWorkingPlanTabAsync(_workingPlanAgentId);
            SetTabName(_workingPlanTabButton, "Arbeitsplan öffnen");
            SetTabToolTip(_workingPlanTabButton, "Aktueller vollständiger Arbeitsplan");
            _workingPlanTabCloseButton = TabButton();
            _workingPlanTabCloseButton.Content = CreateTabIcon("\uE711", 11);
            _workingPlanTabCloseButton.Width = _workingPlanTabCloseButton.Height = 24;
            _workingPlanTabCloseButton.Margin = new(0, 0, 3, 0);
            _workingPlanTabCloseButton.VerticalAlignment = VerticalAlignment.Center;
            _workingPlanTabCloseButton.Click += (_, _) => CloseWorkingPlanTab();
            SetTabName(_workingPlanTabCloseButton, "Arbeitsplan-Tab schließen");
            SetTabToolTip(_workingPlanTabCloseButton, "Arbeitsplan-Tab schließen");
            var tab = new Grid();
            tab.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            tab.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            tab.Children.Add(_workingPlanTabButton);
            Grid.SetColumn(_workingPlanTabCloseButton, 1);
            tab.Children.Add(_workingPlanTabCloseButton);
            _workingPlanTabContainer = new Border { Child = tab, MaxWidth = 284 };
        }
        if (_activeWorkingPlanSession is { } owner && owner != _session) HideWorkingPlanView();
        var active = _activeWorkingPlanSession == _session;
        ApplyTabAppearance(_workingPlanTabContainer!, _workingPlanTabButton, active);
        SetTabCloseForeground(_workingPlanTabCloseButton!);
        SetTabEnabled(_workingPlanTabButton, !_sessionTabNavigationBusy);
        SetTabEnabled(_workingPlanTabCloseButton!, !_sessionTabNavigationBusy);
        SetTabHelp(_workingPlanTabButton, active ? "Aktiver Arbeitsplan" : "Arbeitsplan der geöffneten Sitzung");
        PositionTab(_workingPlanTabContainer!, position);
        return position + 1;
    }

    private async Task OpenWorkingPlanTabAsync(string? agentId = null)
    {
        if (_disposed || _session == Guid.Empty || _sessionTabNavigationBusy) return;
        SaveConversationOffset();
        ShowChatView();
        var navigation = ++_workingPlanNavigation;
        var session = _session;
        _workingPlanTabOpen = true;
        _workingPlanAgentId = agentId;
        _renderedWorkingPlan = null;
        if (agentId is not null && _subagents.TryGetValue(agentId, out var opened)) opened.PlanReceipt = null; // Opening reads the plan afresh.
        _activeWorkingPlanSession = session;
        if (_workingPlanHost.Parent is null)
        {
            var parent = (Panel)ResearchHost.Parent;
            parent.Children.Add(_workingPlanHost);
            Grid.SetRow(_workingPlanHost, Grid.GetRow(ResearchHost));
            Grid.SetColumn(_workingPlanHost, Grid.GetColumn(ResearchHost));
            var content = new StackPanel { Spacing = 14 };
            content.Children.Add(_workingPlanScope);
            content.Children.Add(_workingPlanView);
            _workingPlanScroll.Content = content;
            _workingPlanHost.Content = _workingPlanScroll;
        }
        BodyGrid.Visibility = Visibility.Collapsed;
        _workingPlanHost.Visibility = Visibility.Visible;
        RefreshWorkingPlanTab();
        RenderSessionTabs();
        var scrollOwner = session + ":" + agentId;
        if (_workingPlanScrollOwner != scrollOwner)
        {
            _workingPlanScrollOwner = scrollOwner;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_disposed && navigation == _workingPlanNavigation)
                    _workingPlanScroll.ChangeView(null, 0, null, disableAnimation: true);
            });
        }
        if (agentId is not null && _subagents.TryGetValue(agentId, out var child) && child.SessionId == session)
        {
            if (!await EnsureSubagentTranscriptAsync(child) || navigation != _workingPlanNavigation || session != _session) return;
            RefreshWorkingPlanTab();
        }
    }

    private void HideWorkingPlanView()
    {
        _workingPlanNavigation++;
        _activeWorkingPlanSession = null;
        _workingPlanHost.Visibility = Visibility.Collapsed;
        _workingPlanView.SetViewActive(false);
    }

    private void CloseWorkingPlanTab()
    {
        if (_disposed || _sessionTabNavigationBusy) return;
        _workingPlanTabOpen = false;
        if (_activeWorkingPlanSession == _session) ShowChatView();
        else HideWorkingPlanView();
        if (_workingPlanTabContainer is not null) SessionTabsPanel.Children.Remove(_workingPlanTabContainer);
        _workingPlanAgentId = null;
        _renderedWorkingPlan = null;
        _workingPlanView.Update(NativeWorkingPlanProjection.Snapshot.Empty);
        RenderSessionTabs();
    }

    private void RefreshInspectorWorkingPlan()
    {
        if (InspectorWorkingPlanHost is null || Inspector is null) return;
        // The sidebar belongs to the conversation on screen: a subagent's tab shows the plan of this subagent, or none.
        var plan = ActiveSubagent is { } child ? SubagentPlan(child) : _workingPlan;
        var hasPlan = _session != Guid.Empty && plan.Steps.Count > 0;
        InspectorWorkingPlanHost.Visibility = hasPlan ? Visibility.Visible : Visibility.Collapsed;
        _inspectorWorkingPlanView.SetRunActive(DisplayRunning);
        var visible = hasPlan && Inspector.Visibility == Visibility.Visible;
        _inspectorWorkingPlanView.SetViewActive(visible);
        if (!hasPlan)
        {
            if (_renderedInspectorWorkingPlan is not null)
                _inspectorWorkingPlanView.Update(NativeWorkingPlanProjection.Snapshot.Empty);
            _renderedInspectorWorkingPlan = null;
            return;
        }
        // Hidden sidebars keep only the compact snapshot; their rows are
        // reconciled on opening without hydrating the historical tool log.
        if (!visible) return;
        if (_inspectorWorkingPlanHeader is null)
        {
            _inspectorWorkingPlanHeader = TabButton();
            _inspectorWorkingPlanHeader.HorizontalAlignment = HorizontalAlignment.Stretch;
            _inspectorWorkingPlanHeader.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            _inspectorWorkingPlanHeader.Padding = new(0);
            _inspectorWorkingPlanHeader.MinHeight = 32;
            _inspectorWorkingPlanHeader.Content = new TextBlock { Text = NativeText.Get("Arbeitsplan"), FontSize = 13,
                MinHeight = 32, Padding = new(0, 6, 0, 6),
                FontWeight = Microsoft.UI.Text.FontWeights.Normal, Foreground = NativeThemeBrushes.Text };
            _inspectorWorkingPlanHeader.Click += async (_, _) => await OpenWorkingPlanTabAsync(ActiveSubagent?.AgentId);
            SetTabName(_inspectorWorkingPlanHeader, "Arbeitsplan im Tab öffnen");
            SetTabToolTip(_inspectorWorkingPlanHeader, "Vollständigen Arbeitsplan öffnen");
            InspectorWorkingPlanHost.Children.Add(_inspectorWorkingPlanHeader);
            InspectorWorkingPlanHost.Children.Add(_inspectorWorkingPlanView);
        }
        if (!ReferenceEquals(plan, _renderedInspectorWorkingPlan))
        {
            _inspectorWorkingPlanView.Update(plan);
            _renderedInspectorWorkingPlan = plan;
        }
    }

    private void RefreshWorkingPlanTab()
    {
        RefreshInspectorWorkingPlan();
        var active = _activeWorkingPlanSession == _session && _workingPlanHost.Visibility == Visibility.Visible;
        _workingPlanView.SetViewActive(active);
        var child = _workingPlanAgentId is { } id && _subagents.TryGetValue(id, out var found) && found.SessionId == _session ? found : null;
        _workingPlanView.SetRunActive(child is not null ? child.IsRunning : _running);
        if (!active) return;
        var plan = child is not null ? SubagentPlan(child)
            : _workingPlanAgentId is null ? _workingPlan : NativeWorkingPlanProjection.Snapshot.Empty;
        _workingPlanScope.Text = child is not null ? "Subagent · " + child.Title : "";
        _workingPlanScope.Visibility = child is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(plan, _renderedWorkingPlan))
        {
            _workingPlanView.Update(plan);
            _renderedWorkingPlan = plan;
        }
    }

    /// <summary>
    /// The subagent's own plan. Its compact copy comes with every snapshot and does not depend on the paged tool history;
    /// snapshots without one show the most recent receipt of the transcript, whose details load on demand.
    /// </summary>
    private NativeWorkingPlanProjection.Snapshot SubagentPlan(NativeSubagentState child)
    {
        if (child.Snapshot.ValueKind == JsonValueKind.Object && child.Snapshot.TryGetProperty("workingPlan", out var compact)
            && compact.ValueKind == JsonValueKind.Object)
        {
            if (IsNew(S(compact, "stepId") + ":" + S(compact, "updatedAt"))) child.Plan = NativeWorkingPlanProjection.Read(compact);
            return child.Plan;
        }
        var (messageId, step) = LatestSubagentPlan(child);
        var deferred = ToolTabDetailsDeferred(step);
        if (IsNew(messageId + ":" + S(step, "id") + ":" + S(step, "updatedAt") + ":" + deferred))
        {
            child.Plan = deferred ? NativeWorkingPlanProjection.Snapshot.Empty
                : NativeWorkingPlanProjection.Read(ToolStepView.ReadMetadata(S(step, "outputJson")), ToolStepView.ReadMetadata(S(step, "inputJson")));
            if (deferred) _ = LoadWorkingPlanDetailsAsync(messageId, S(step, "id"));
        }
        return child.Plan;

        // Progress snapshots repeat the same plan; only a new receipt is read again.
        bool IsNew(string receipt)
        {
            if (child.PlanReceipt == receipt) return false;
            child.PlanReceipt = receipt;
            return true;
        }
    }

    private async Task LoadWorkingPlanDetailsAsync(string messageId, string stepId)
    {
        try { await LoadToolStepDetailsAsync(messageId, stepId); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { if (!_disposed) ShowError(exception.Message); }
        finally { if (!_disposed) RefreshWorkingPlanTab(); }
    }

    private (string MessageId, JsonElement Step) LatestSubagentPlan(NativeSubagentState child) =>
        child.Messages.Values.OrderBy(MessageCreatedAt)
            .SelectMany(message => MessageSteps(message).Where(step => S(step, "tool") == "coding.updatePlan" && S(step, "status") == "completed"
                && NativeWorkingPlanProjection.OpensCurrentPlan(step))
                .Select(step => (MessageId: S(message, "id"), Step: step))).LastOrDefault();

    private static Viewbox CreateWorkingPlanTabIcon(double size = 13)
    {
        // A folded note, using the same mutable icon brush as all native tabs.
        var geometry = new PathGeometry();
        geometry.Figures.Add(new PathFigure { StartPoint = new(2, 1), IsClosed = true, IsFilled = false,
            Segments = { new PolyLineSegment { Points = new PointCollection { new(10, 1), new(14, 5), new(14, 15), new(2, 15) } } } });
        geometry.Figures.Add(new PathFigure { StartPoint = new(10, 1), IsFilled = false,
            Segments = { new PolyLineSegment { Points = new PointCollection { new(10, 5), new(14, 5) } } } });
        geometry.Figures.Add(new PathFigure { StartPoint = new(5, 8), IsFilled = false, Segments = { new LineSegment { Point = new(11, 8) } } });
        geometry.Figures.Add(new PathFigure { StartPoint = new(5, 11), IsFilled = false, Segments = { new LineSegment { Point = new(10, 11) } } });
        var canvas = new Canvas { Width = 16, Height = 16,
            Clip = new RectangleGeometry { Rect = new(0, 0, 16, 16) } };
        canvas.Children.Add(new NoteIcon { Data = geometry, Stretch = Stretch.None,
            Stroke = NativeIconPalette.BrushFor("navigation"), StrokeThickness = 1.2 });
        return new Viewbox { Child = canvas, Width = size, Height = size, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center };
    }
}
