using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Missum.Core.Company;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// The operation card (start, stop) directly below the mode title „Unternehmensführung“, and below the
    /// company's projects and sessions the projects the owner approved for the company, grouped by mode.
    /// </summary>
    private void RenderManagementSidebar()
    {
        ManagementOperationHost.Children.Clear();
        _mgmtAreaRings.Clear();
        if (!IsManagementMode || _mgmtLedger is null) return;
        var ledger = _mgmtLedger;
        ManagementOperationHost.Children.Add(OperationCard(ledger));
        var groups = _mgmtAreas.GroupBy(static area => area.Text("modus") ?? "codex")
            .OrderBy(static group => Enumerable.Range(0, CompanyKinds.ProjectModes.Count).FirstOrDefault(index => CompanyKinds.ProjectModes[index] == group.Key, 99));
        foreach (var group in groups)
        {
            ProjectsPanel.Children.Add(new TextBlock { Text = Services.Company.CompanyProjects.ModeTitle(group.Key), FontSize = 13, Foreground = ThemeBrush("MissumMutedTextBrush", 160), Margin = new Thickness(10, 14, 0, 4) });
            foreach (var area in group.OrderByDescending(static item => item.Flag("inhaber_angeheftet")).ThenBy(static item => item.Number("reihenfolge") ?? 1000).ThenBy(static item => item.CreatedSeq))
                ProjectsPanel.Children.Add(AreaButton(ledger, area));
        }
    }

    private Button AreaButton(Infrastructure.Company.SqliteCompanyLedger ledger, CompanyObject area)
    {
        var glyph = CompanyLayout.Glyph(area.Text("symbol"), area.Text("rechte") == "lesen" ? "" : "");
        var button = SidebarButton(glyph, area.Title);
        var row = (Grid)button.Content;
        // Only icon, name and a spinner at the right edge like in the session list: the project whose session is working right now.
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        var ring = SidebarRing();
        AutomationProperties.SetName(ring, NativeText.Get("AI-Lauf aktiv"));
        Grid.SetColumn(ring, row.ColumnDefinitions.Count - 1);
        row.Children.Add(ring);
        _mgmtAreaRings[area.Id] = ring;
        ToolTipService.SetToolTip(button, area.Text("zweck") ?? area.Text("pfad") ?? area.Title);
        button.Click += (_, _) =>
        {
            var target = area.Text("bindung");
            SelectManagementView(target is not null && CompanyKinds.FromId(target)?.Kind == CompanyKinds.Ansicht ? target : ManagementObjectPrefix + (target ?? area.Id));
        };
        var menu = new MenuFlyout();
        var pinned = area.Flag("inhaber_angeheftet");
        var pin = new MenuFlyoutItem { Text = NativeText.Get(pinned ? "Lösen" : "Anheften") };
        pin.Click += async (_, _) => await ManagementActionAsync(() => Companies.SetOwnerFlagAsync(ledger, area.Id, "inhaber_angeheftet", !pinned));
        var hide = new MenuFlyoutItem { Text = NativeText.Get("Ausblenden") };
        hide.Click += async (_, _) => await ManagementActionAsync(() => Companies.SetOwnerFlagAsync(ledger, area.Id, "inhaber_ausgeblendet", true));
        var origin = new MenuFlyoutItem { Text = NativeText.Get("Herkunft anzeigen") };
        origin.Click += (_, _) => SelectManagementView(ManagementObjectPrefix + area.Id);
        menu.Items.Add(pin);
        menu.Items.Add(hide);
        menu.Items.Add(origin);
        if (area.Text("pfad") is { } path)
        {
            var open = new MenuFlyoutItem { Text = NativeText.Get("Ordner öffnen") };
            open.Click += (_, _) => OpenFolder(path);
            menu.Items.Add(open);
        }
        button.ContextFlyout = menu;
        return button;
    }

    private Border OperationCard(Infrastructure.Company.SqliteCompanyLedger ledger)
    {
        var running = CompanyOperations.IsRunning(ledger.CompanyId);
        var state = CompanyOperations.State(ledger.CompanyId);
        // The owner's Weisung from the session window runs even while the operation is stopped.
        var directive = !running && Companies.OwnerDirectiveRunActive(ledger.CompanyId);
        var panel = new StackPanel { Spacing = 6 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(5), Background = running || directive ? ThemeBrush("MissumAccentBrush", 255) : ThemeBrush("MissumMutedTextBrush", 140), VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(new TextBlock { Text = running ? OperationLabel(state.Status) : NativeText.Get(directive ? "Deine Weisung wird bearbeitet" : "Betrieb angehalten"), FontSize = 13.5, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(title);
        panel.Children.Add(new TextBlock
        {
            Text = running
                ? $"seit {state.Since?.ToString("dd.MM. HH:mm", CultureInfo.CurrentCulture)} · {state.TasksToday.ToString(CultureInfo.InvariantCulture)} Aufgaben heute\nPausiert automatisch, wenn du arbeitest"
                : NativeText.Get(directive
                    ? "Weisungen aus dem Sitzungsfenster laufen auch bei angehaltenem Betrieb. „Betrieb starten“ lässt die Firma danach selbstständig weiterarbeiten (Aufgaben, Planung)."
                    : "Läuft nach dem Start durchgängig, solange Missum geöffnet ist."),
            FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap,
        });
        // The button sits centred in the card, whatever the state.
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
        if (running)
        {
            // „Anhalten“ stops everything of the company at once: the loop, every company run and queued prompt.
            var stop = new Button { Content = NativeText.Get("Anhalten"), CornerRadius = new CornerRadius(8) };
            AutomationProperties.SetName(stop, NativeText.Get("Anhalten: alle Läufe der Firma sofort abbrechen"));
            stop.Click += async (_, _) =>
            {
                stop.IsEnabled = false;
                stop.Content = NativeText.Get("Wird angehalten …");
                await ManagementActionAsync(async () =>
                {
                    await CompanyOperations.StopAsync(ledger.CompanyId, CancellationToken.None);
                    // The prompt window and the sidebar show the stopped runs at once, not only after a tab change.
                    await RefreshForExternalActivationAsync();
                });
            };
            buttons.Children.Add(stop);
        }
        else
        {
            var start = new Button { Content = NativeText.Get("Betrieb starten"), CornerRadius = new CornerRadius(8), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            start.Click += async (_, _) => await ManagementActionAsync(() => CompanyOperations.StartAsync(ledger.CompanyId, CancellationToken.None));
            buttons.Children.Add(start);
        }
        panel.Children.Add(buttons);
        return new Border
        {
            Child = panel, Padding = new Thickness(12), Margin = new Thickness(0, 2, 0, 2), CornerRadius = new CornerRadius(12),
            // One look for running and paused; only the status dot carries the state.
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(16, 128, 128, 128)),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(50, 128, 128, 128)), BorderThickness = new Thickness(1),
        };
    }
}
