using Missum.App.Controls;
using Missum.App.Services;
using Missum.Core.Company;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

/// <summary>
/// The projects of a company: the groups ChatGPT, Codex and Claude Science in the sidebar (each row opens the
/// project's fixed session in its mode), and the choice of the user's projects in the settings and the setup dialog.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private IReadOnlyList<CompanyProject> _companyProjects = [];
    private string _companyProjectsSignature = "";
    private IReadOnlyList<CompanyProjectChoice>? _companyProjectChoices;
    private string? _companyProjectChoicesFolder;
    private long _companyProjectChoicesAt;
    private StackPanel? _companyProjectsPanel;
    private int _companyProjectLoad;
    // Ticks changed in the settings but not saved yet: (mode, folder) → released. „Speichern“ applies them with name
    // and goal in one step; until then nothing changes for the company.
    private readonly Dictionary<(ChatMode Mode, string Path), bool> _companyProjectPending = [];


    private static (string Glyph, string Palette) CompanyModeIcon(ChatMode mode) => mode switch
    {
        ChatMode.General => ("", "research"),
        ChatMode.Coding => ("", "code"),
        _ => ("", "documents"),
    };

    // ---- Seitenleiste ----

    /// <summary>The company's released and own projects for the sidebar, reloaded with every refresh of the company.</summary>
    private async Task RefreshCompanyProjectsAsync(string workspace)
    {
        try
        {
            var projects = await Task.Run(() => Companies.ListProjectsForAsync(workspace, _lifetime.Token));
            if (_disposed || workspace != _companyWorkspace) return;
            var signature = string.Join('|', projects.Select(static project => $"{project.Id}:{project.Mode}:{project.Name}:{project.SessionId}"));
            if (signature == _companyProjectsSignature) return;
            _companyProjects = projects;
            _companyProjectsSignature = signature;
            RenderSidebar();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    /// <summary>
    /// Below the company folders: the groups ChatGPT, Codex and Claude Science with the company's projects. A row shows
    /// the mode's icon and the project's name, turns its ring while the project's session runs and opens that session
    /// in its mode.
    /// </summary>
    private void AppendCompanyProjectGroups(string search)
    {
        if (!IsCompanyMode || _companyWorkspace is null || _companyProjects.Count == 0) return;
        foreach (var mode in CompanyService.ProjectModes)
        {
            var projects = _companyProjects.Where(project => project.Mode == mode
                && (search.Length == 0 || project.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))).ToArray();
            if (projects.Length == 0) continue;
            var group = new StackPanel { Spacing = 1, Margin = new Thickness(0, 2, 0, 8) };
            var title = CompanyService.ModeName(mode);
            group.Children.Add(new TextBlock
            {
                Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeBrush("MissumTextBrush", 230), Margin = new Thickness(10, 6, 8, 3),
            });
            AutomationProperties.SetAutomationId(group, "CompanyProjects_" + title.Replace(" ", "", StringComparison.Ordinal));
            var (glyph, palette) = CompanyModeIcon(mode);
            foreach (var project in projects) group.Children.Add(CreateCompanyProjectRow(project, glyph, palette));
            ProjectsPanel.Children.Add(group);
        }
    }

    private Button CreateCompanyProjectRow(CompanyProject project, string glyph, string palette)
    {
        var button = SidebarButton(glyph, project.Name);
        var row = (Grid)button.Content;
        if (row.Children.Count > 0 && row.Children[0] is FontIcon icon) icon.Foreground = NativeIconPalette.BrushFor(palette);
        if (project.SessionId is { } current && current == _session) button.Background = ThemeBrush("MissumSelectionBrush", 46);
        ToolTipService.SetToolTip(button, project.WorkspacePath);
        AutomationProperties.SetAutomationId(button, "CompanyProject_" + project.Id.ToString("N"));
        // A narrow indicator column, so a starting run does not move the name.
        var indicatorColumn = row.ColumnDefinitions.Count;
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        var ring = new ProgressRing
        {
            Width = 14, Height = 14, MinWidth = 14, MinHeight = 14,
            Foreground = NativeIconPalette.BrushFor("navigation"), IsActive = false, Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right,
        };
        AutomationProperties.SetName(ring, NativeText.Get("Antwort wird erstellt"));
        Grid.SetColumn(ring, indicatorColumn);
        row.Children.Add(ring);
        if (project.SessionId is { } sessionId)
        {
            if (!_sidebarActivityRings.TryGetValue(sessionId, out var rings)) _sidebarActivityRings[sessionId] = rings = [];
            rings.Add(ring);
        }
        button.Click += async (_, _) => await OpenCompanyProjectAsync(project);
        return button;
    }

    /// <summary>Opens the project's fixed session in its mode; a deleted one is created again (exactly one).</summary>
    private async Task OpenCompanyProjectAsync(CompanyProject project)
    {
        if (_companyWorkspace is not { } workspace) return;
        try
        {
            var sessionId = await Task.Run(() => Companies.EnsureProjectSessionForAsync(workspace, project.Id, _lifetime.Token));
            await NavigateAsync("session.open", new { sessionId });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    // ---- Einstellungen ----

    /// <summary>
    /// „Projekte“ in the settings: per mode the user's projects with a folder, ticked when the company may give them
    /// orders. Own projects of the company are always released and marked „eigen“. A tick takes effect with „Speichern“.
    /// </summary>
    private void AppendCompanyProjectSettings()
    {
        var heading = new StackPanel { Spacing = 2, Margin = new Thickness(4, 16, 4, 0) };
        heading.Children.Add(new TextBlock { Text = NativeText.Select("Projekte", "Projects"), FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = NativeThemeBrushes.Text });
        heading.Children.Add(new TextBlock
        {
            Text = NativeText.Select(
                "Hake vorhandene Projekte an, die das Unternehmen beauftragen darf. Jedes freigegebene Projekt bekommt genau eine Sitzung „Unternehmensname - Projektname“. Eigene Projekte legt das Unternehmen selbst an; sie sind immer freigegeben.",
                "Tick the existing projects the company may give orders to. Each released project gets exactly one session „Company name - Project name“. The company creates its own projects itself; they are always released."),
            FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText,
        });
        _companyContent.Children.Add(heading);
        _companyProjectsPanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _companyContent.Children.Add(_companyProjectsPanel);
        var fresh = _companyProjectChoices is not null && _companyProjectChoicesFolder == _companyWorkspace;
        if (fresh) FillCompanyProjectSettings();
        else _companyProjectsPanel.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left });
        // The list follows new projects of the user; a background refresh reloads it at most every few seconds.
        if (!fresh || Environment.TickCount64 - _companyProjectChoicesAt > 5_000) _ = LoadCompanyProjectChoicesAsync();
    }

    private async Task LoadCompanyProjectChoicesAsync()
    {
        if (_companyWorkspace is not { } workspace) return;
        var load = ++_companyProjectLoad;
        try
        {
            var choices = await Task.Run(() => Companies.ListProjectChoicesAsync(workspace, _lifetime.Token));
            if (_disposed || load != _companyProjectLoad || workspace != _companyWorkspace) return;
            _companyProjectChoices = choices;
            _companyProjectChoicesFolder = workspace;
            _companyProjectChoicesAt = Environment.TickCount64;
            FillCompanyProjectSettings();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    private void FillCompanyProjectSettings()
    {
        if (_companyProjectsPanel is not { } panel || _companyProjectChoices is not { } choices) return;
        panel.Children.Clear();
        var columns = (_companyTileWidth <= 0 ? 1000 : _companyTileWidth) < 720 ? 1 : 3;
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        for (var column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var index = 0;
        foreach (var mode in CompanyService.ProjectModes)
        {
            var list = new StackPanel { Spacing = 2 };
            var items = choices.Where(choice => choice.Mode == mode).ToArray();
            if (items.Length == 0)
                list.Children.Add(new TextBlock
                {
                    Text = NativeText.Select("Noch keine Projekte mit Ordner.", "No projects with a folder yet."),
                    FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText,
                });
            foreach (var choice in items) list.Children.Add(CompanyProjectCheckBox(choice));
            var tile = CompanyTile(CompanyService.ModeName(mode), list);
            AutomationProperties.SetAutomationId(tile, "CompanyProjectChoices_" + CompanyService.ModeName(mode).Replace(" ", "", StringComparison.Ordinal));
            if (columns == 1) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(tile, columns == 1 ? 0 : index);
            Grid.SetRow(tile, columns == 1 ? index : 0);
            grid.Children.Add(tile);
            index++;
        }
        panel.Children.Add(grid);
    }

    private CheckBox CompanyProjectCheckBox(CompanyProjectChoice choice)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        label.Children.Add(new TextBlock { Text = choice.Name, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        if (choice.IsOwned)
            label.Children.Add(new Border
            {
                Child = new TextBlock { Text = NativeText.Select("eigen", "own"), FontSize = 11, Foreground = NativeThemeBrushes.MutedText },
                Padding = new Thickness(6, 1, 6, 2), CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center,
                Background = ThemeBrush("MissumLayerStrongBrush", 40),
            });
        var key = (choice.Mode, CompanyService.Normalize(choice.WorkspacePath));
        var box = new CheckBox { Content = label, IsChecked = _companyProjectPending.TryGetValue(key, out var pending) ? pending : choice.IsApproved,
            IsEnabled = !choice.IsOwned, MinWidth = 0 };
        ToolTipService.SetToolTip(box, choice.WorkspacePath);
        AutomationProperties.SetName(box, choice.Name);
        AutomationProperties.SetAutomationId(box, "CompanyProjectChoice_" + Path.GetFileName(choice.WorkspacePath));
        box.Checked += (_, _) => MarkCompanyProject(choice, approved: true);
        box.Unchecked += (_, _) => MarkCompanyProject(choice, approved: false);
        return box;
    }

    /// <summary>A tick only marks the change; the save button and the note beside it follow it.</summary>
    private void MarkCompanyProject(CompanyProjectChoice choice, bool approved)
    {
        var key = (choice.Mode, CompanyService.Normalize(choice.WorkspacePath));
        if (approved == choice.IsApproved) _companyProjectPending.Remove(key);
        else _companyProjectPending[key] = approved;
        UpdateCompanySettingsState();
    }

    /// <summary>The marked ticks as the settings command takes them.</summary>
    private object[] PendingCompanyProjects() => _companyProjectPending
        .Select(static item => (object)new { mode = item.Key.Mode.ToString(), path = item.Key.Path, approved = item.Value }).ToArray();

    // ---- Einrichtung ----

    /// <summary>The setup dialog's project choice: per mode the user's projects, none ticked; the ticked ones are released on „Anlegen“.</summary>
    private static (FrameworkElement View, Func<IReadOnlyList<(ChatMode Mode, string Path, bool Approved)>> Selected) CompanyProjectPicker(
        IReadOnlyList<CompanyProjectChoice> choices, bool scroll = true)
    {
        var boxes = new List<(CompanyProjectChoice Choice, CheckBox Box)>();
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = NativeText.Select("Projekte, die das Unternehmen beauftragen darf", "Projects the company may give orders to"), FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        foreach (var mode in CompanyService.ProjectModes)
        {
            var items = choices.Where(choice => choice.Mode == mode && !choice.IsOwned).ToArray();
            var group = new StackPanel { Spacing = 2 };
            group.Children.Add(new TextBlock { Text = CompanyService.ModeName(mode), FontSize = 13, Foreground = NativeThemeBrushes.MutedText });
            if (items.Length == 0)
                group.Children.Add(new TextBlock { Text = NativeText.Select("Noch keine Projekte mit Ordner.", "No projects with a folder yet."), FontSize = 13,
                    Foreground = NativeThemeBrushes.MutedText, Margin = new Thickness(0, 0, 0, 2) });
            foreach (var choice in items)
            {
                var box = new CheckBox { Content = choice.Name, IsChecked = choice.IsApproved, MinWidth = 0 };
                ToolTipService.SetToolTip(box, choice.WorkspacePath);
                AutomationProperties.SetAutomationId(box, "CompanySetupProject_" + Path.GetFileName(choice.WorkspacePath));
                boxes.Add((choice, box));
                group.Children.Add(box);
            }
            panel.Children.Add(group);
        }
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Select("Eigene Projekte legt das Unternehmen später selbst an. Die Auswahl lässt sich in den Einstellungen jederzeit ändern.",
                "The company creates its own projects later. The choice can be changed in the settings at any time."),
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText,
        });
        // Inside a page that scrolls as a whole (the setup) the list takes the room it needs.
        FrameworkElement view = scroll
            ? new ScrollViewer { Content = panel, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0) }
            : panel;
        return (view, () => boxes.Where(item => (item.Box.IsChecked == true) != item.Choice.IsApproved)
            .Select(item => (item.Choice.Mode, item.Choice.WorkspacePath, item.Box.IsChecked == true)).ToArray());
    }
}
