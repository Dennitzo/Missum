using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Controls;
using Missum.App.Services;

namespace Missum.App.Pages;

/// <summary>
/// Setup of a new company folder (name, general goal, released projects) as a page of the main area instead of a
/// dialog: it uses the whole width of the chat area, scrolls as one page however long the goal grows, and keeps
/// „Abbrechen“ and „Anlegen“ visible below the page.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private readonly ContentControl _companySetupHost = new()
    {
        Visibility = Visibility.Collapsed, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
    };
    private TaskCompletionSource<bool>? _companySetup;
    // What the main area showed before the setup opened, restored when it closes (before any other view opens).
    private readonly List<(UIElement Element, Visibility Visibility)> _companySetupCovered = [];
    private ScrollViewer? _companySetupScroll;

    private bool IsCompanySetupOpen => _companySetup is not null;

    /// <summary>Setup of a new company folder: name and general goal. False when the user cancels.</summary>
    private async Task<bool> SetUpCompanyAsync(string folder)
    {
        CloseCompanySetup(result: false);
        var existing = await Companies.FindAsync(folder, _lifetime.Token);
        // The user's projects of the three modes: the ticked ones are released for the company on „Anlegen“.
        var choices = await Task.Run(() => Companies.ListProjectChoicesAsync(folder, _lifetime.Token));
        if (_disposed) return false;

        var nameLabel = NativeText.Get("Name des Unternehmens");
        var name = CompanyPromptBox(nameLabel, existing?.Name ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), 120, multiline: false);
        AutomationProperties.SetAutomationId(name, "CompanySetupName");
        var goalLabel = NativeText.Get("Allgemeines Ziel des Unternehmens");
        var goal = CompanyPromptBox(goalLabel, existing?.Goal ?? "", 4000, multiline: true);
        goal.PlaceholderText = NativeText.Get("Wofür steht das Unternehmen, was soll es aufbauen?");
        AutomationProperties.SetAutomationId(goal, "CompanySetupGoal");
        var count = new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 12, 2),
            Foreground = NativeThemeBrushes.MutedText };
        void Count() => count.Text = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{goal.Text.Length} / {goal.MaxLength}");
        goal.TextChanged += (_, _) => Count();
        Count();
        var (projects, selected) = CompanyProjectPicker(choices, scroll: false);

        var content = new StackPanel { Spacing = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
        content.Children.Add(CompanyPageHeader(NativeText.Get("Unternehmen einrichten"), folder, back: null));
        content.Children.Add(CompanyField(nameLabel, hint: null, name, footer: null));
        content.Children.Add(CompanyField(goalLabel,
            NativeText.Select("Die lokale AI richtet ihre eigenen Ziele danach aus. Absätze, Zeilenumbrüche und Listen bleiben so erhalten, wie du sie schreibst.",
                "The local AI aligns its own goals with it. Paragraphs, line breaks and lists stay as you write them."),
            goal, count));
        projects.Margin = new Thickness(4, 8, 4, 0);
        content.Children.Add(projects);

        var scroll = _companySetupScroll = new ScrollViewer
        {
            Content = content, Padding = new Thickness(28, 20, 28, 20),
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(scroll, "CompanySetupScroll");
        // The goal grows with its text up to most of the visible height and scrolls inside after that; the page
        // around it scrolls as a whole, so neither field nor buttons are ever cut off, at any window size or scale.
        scroll.SizeChanged += (_, args) => goal.MaxHeight = Math.Max(goal.MinHeight, args.NewSize.Height * 0.6);
        // A caret moved below the visible part (typing at the end of a long goal) is brought back into view.
        goal.SelectionChanged += (_, _) => KeepCompanySetupCaretVisible(goal);

        var cancel = new Button { Content = NativeText.Get("Abbrechen"), MinWidth = 96 };
        AutomationProperties.SetAutomationId(cancel, "CompanySetupCancel");
        var create = new Button { Content = NativeText.Get("Anlegen"), MinWidth = 96, Style = (Style)Application.Current.Resources["MissumPrimaryButtonStyle"] };
        AutomationProperties.SetAutomationId(create, "CompanySetupCreate");
        void Enable() => create.IsEnabled = name.Text.Trim().Length > 0;
        name.TextChanged += (_, _) => Enable();
        Enable();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancel.Click += (_, _) => CloseCompanySetup(result: false);
        create.Click += (_, _) => { if (create.IsEnabled) CloseCompanySetup(result: true); };
        name.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter && create.IsEnabled) { args.Handled = true; CloseCompanySetup(result: true); } };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(cancel);
        actions.Children.Add(create);
        var bar = new Border { Child = actions, Padding = new Thickness(28, 12, 28, 16), BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = ThemeBrush("MissumStrokeBrush", 0x3D) };
        var page = new Grid();
        page.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.Children.Add(scroll);
        Grid.SetRow(bar, 1);
        page.Children.Add(bar);
        page.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Escape) { args.Handled = true; CloseCompanySetup(result: false); } };

        _companySetup = done;
        ShowCompanySetup(page);
        name.Focus(FocusState.Programmatic);
        name.SelectAll();
        if (!await done.Task || _disposed) return false;

        await Companies.UpdateSettingsAsync(folder, name.Text, goal.Text, _lifetime.Token);
        if (selected() is { Count: > 0 } released)
        {
            try { await Task.Run(() => Companies.SaveProjectChoicesAsync(folder, released, _lifetime.Token)); }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException)) { ShowError(exception.Message); }
        }
        return true;
    }

    /// <summary>Puts the setup page in the place of the chat area: every view of that cell is covered until it closes.</summary>
    private void ShowCompanySetup(UIElement page)
    {
        var parent = (Panel)ResearchHost.Parent;
        if (_companySetupHost.Parent is null)
        {
            parent.Children.Add(_companySetupHost);
            Grid.SetRow(_companySetupHost, Grid.GetRow(ResearchHost));
            Grid.SetColumn(_companySetupHost, Grid.GetColumn(ResearchHost));
        }
        _companySetupCovered.Clear();
        var row = Grid.GetRow(ResearchHost);
        var column = Grid.GetColumn(ResearchHost);
        foreach (var child in parent.Children)
        {
            if (ReferenceEquals(child, _companySetupHost) || Grid.GetRow((FrameworkElement)child) != row || Grid.GetColumn((FrameworkElement)child) != column) continue;
            _companySetupCovered.Add((child, child.Visibility));
            child.Visibility = Visibility.Collapsed;
        }
        _companySetupHost.Content = page;
        _companySetupHost.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Ends the setup with its result and brings back what the main area showed. Every change of view, session or
    /// mode closes an open setup first (as cancelled), so the view that opens next finds the area as it left it.
    /// </summary>
    private void CloseCompanySetup(bool result)
    {
        if (_companySetup is not { } setup) return;
        _companySetup = null;
        _companySetupHost.Visibility = Visibility.Collapsed;
        _companySetupHost.Content = null;
        _companySetupScroll = null;
        foreach (var (element, visibility) in _companySetupCovered) element.Visibility = visibility;
        _companySetupCovered.Clear();
        setup.TrySetResult(result);
    }

    private void KeepCompanySetupCaretVisible(TextBox goal)
    {
        if (_companySetupScroll is not { } scroll || goal.FocusState == FocusState.Unfocused) return;
        try
        {
            var caret = goal.GetRectFromCharacterIndex(Math.Max(0, goal.SelectionStart - (goal.SelectionStart > 0 ? 1 : 0)), trailingEdge: goal.SelectionStart > 0);
            var top = goal.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point(0, caret.Top)).Y;
            var bottom = top + caret.Height;
            if (bottom > scroll.ViewportHeight - 12) scroll.ChangeView(null, scroll.VerticalOffset + bottom - scroll.ViewportHeight + 24, null);
            else if (top < 12) scroll.ChangeView(null, Math.Max(0, scroll.VerticalOffset + top - 24), null);
        }
        catch (ArgumentException) { }
    }
}
