using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Missum.App.Services.Company;
using Missum.Core.Company;
using Missum.Infrastructure.Company;
using Windows.UI;

namespace Missum.App.Pages;

/// <summary>
/// Unternehmensführung (internally "management"): the cockpit of the company the local model runs.
/// Fixed are only the frame (operation card, inbox, journal, provenance, planning chat) and the generic
/// building blocks; views, modules and sidebar areas are objects in the company record that the model
/// creates and maintains. The owner can pin or hide them; those adjustments bind the model.
/// </summary>
public sealed partial class NativeAssistantPage
{
    internal const string ManagementTitle = "Unternehmen";
    private const string ManagementMode = "management";
    private const string ManagementChatView = "chat";
    private const string ManagementInboxView = "posteingang";
    private const string ManagementJournalView = "journal";
    private const string ManagementSettingsView = "einstellungen";
    private const string ManagementStartView = "start";
    private const string ManagementFoundingView = "gruendung";
    private const string ManagementObjectPrefix = "objekt:";

    private bool IsManagementMode => _mode == ManagementMode;

    private Grid? _mgmtHost;
    /// <summary>True while the page shows the mode „Unternehmensführung“; the first sync after leaving restores the chat view.</summary>
    private bool _mgmtWasActive;
    private StackPanel? _mgmtBody;
    private ScrollViewer? _mgmtScroll;
    private string? _mgmtView;
    private string? _mgmtWorkspace;
    private SqliteCompanyLedger? _mgmtLedger;
    private CompanyObject? _mgmtFirm;
    private List<CompanyObject> _mgmtViews = [];
    private List<CompanyObject> _mgmtAreas = [];
    private int _mgmtInboxCount;
    private int _mgmtGeneration;
    private bool _mgmtHooked;
    private bool _mgmtReloadQueued;
    private string _mgmtJournalFilter = "alle";
    private readonly Dictionary<string, Button> _mgmtTabButtons = new(StringComparer.Ordinal);

    private static CompanyService Companies => App.Current.GetService<CompanyService>();
    private static CompanyOperationsService CompanyOperations => App.Current.GetService<CompanyOperationsService>();

    /// <summary>Called after every coordinator snapshot, next to the other mode syncs.</summary>
    private void SyncManagementSession()
    {
        if (!IsManagementMode)
        {
            // Leaving the mode: the cockpit had collapsed the chat body (BodyGrid). Hiding only the cockpit left the
            // other mode without chat and composer until another tab switch called ShowChatView (e.g. after starting
            // Missum in „Unternehmensführung“ and switching mode). Restore the chat view of the new mode at once.
            if (_mgmtWasActive || _mgmtHost is { Visibility: Visibility.Visible })
            {
                _mgmtWasActive = false;
                ShowChatView();
            }
            foreach (var button in _mgmtTabButtons.Values) SessionTabsPanel.Children.Remove(button);
            return;
        }
        _mgmtWasActive = true;
        EnsureManagementHost();
        var workspace = S(_snapshot, "workspacePath");
        if (!string.Equals(workspace, _mgmtWorkspace, StringComparison.OrdinalIgnoreCase) || _mgmtView is null)
        {
            _mgmtWorkspace = workspace;
            _mgmtView = null;
            _ = ReloadManagementAsync();
        }
        ShowChatView();
        RenderSessionTabs();
    }

    private void EnsureManagementHost()
    {
        if (_mgmtHost is not null) return;
        _mgmtHost = new Grid { Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(_mgmtHost, ManagementTitle);
        _mgmtBody = new StackPanel { Spacing = 16, Padding = new Thickness(28, 20, 28, 40), HorizontalAlignment = HorizontalAlignment.Stretch };
        _mgmtScroll = new ScrollViewer
        {
            Content = _mgmtBody,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _mgmtHost.Children.Add(_mgmtScroll);
        var parent = (Panel)MeetingsHost.Parent;
        parent.Children.Add(_mgmtHost);
        Grid.SetRow(_mgmtHost, Grid.GetRow(MeetingsHost));
        Grid.SetColumn(_mgmtHost, Grid.GetColumn(MeetingsHost));
        if (!_mgmtHooked)
        {
            _mgmtHooked = true;
            Companies.Changed += _ => DispatcherQueue.TryEnqueue(QueueManagementReload);
            CompanyOperations.Changed += _ => DispatcherQueue.TryEnqueue(QueueManagementReload);
        }
        EnsureLiveFeed();
    }

    /// <summary>
    /// Company record changes arrive in bursts while the model works; reload at most twice a second, and never
    /// while the owner is typing in the cockpit (a directive, an answer, the founding form) – that would wipe the text.
    /// </summary>
    private void QueueManagementReload()
    {
        if (!IsManagementMode || _mgmtReloadQueued) return;
        _mgmtReloadQueued = true;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(600);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (IsManagementMode && ManagementInputPending())
            {
                timer.Interval = TimeSpan.FromSeconds(2);
                timer.Start();
                return;
            }
            _mgmtReloadQueued = false;
            if (IsManagementMode) _ = ReloadManagementAsync(keepScroll: true);
        };
        timer.Start();
    }

    private bool ManagementInputPending() =>
        _mgmtView == ManagementFoundingView
        || (_mgmtBody is not null && Descendants(_mgmtBody).OfType<TextBox>().Any(static box => box.FocusState != FocusState.Unfocused || box.Text.Length > 0));

    private async Task ReloadManagementAsync(bool keepScroll = false)
    {
        var generation = ++_mgmtGeneration;
        var workspace = _mgmtWorkspace;
        try
        {
            var ledger = string.IsNullOrWhiteSpace(workspace) ? null : await Task.Run(() => Companies.ForHeadquartersAsync(workspace));
            if (generation != _mgmtGeneration) return;
            CompanyObject? firm = null;
            List<CompanyObject> views = [];
            List<CompanyObject> areas = [];
            var inbox = 0;
            if (ledger is not null)
            {
                // Approved projects without their company session (approved earlier or created by the company) get it now.
                if (!keepScroll) await Task.Run(() => CompanyOperations.EnsureProjectSessionsAsync(ledger));
                firm = await ledger.GetAsync("FIRMA");
                views = (await ledger.ListAsync(CompanyKinds.Ansicht)).Where(static view => !view.Flag("inhaber_ausgeblendet"))
                    .OrderBy(static view => view.Number("reihenfolge") ?? 1000).ThenBy(static view => view.CreatedSeq).ToList();
                areas = (await ledger.ListAsync(CompanyKinds.Bereich)).Where(static area => !area.Flag("inhaber_ausgeblendet")).ToList();
                // Findings are handled by the management; the inbox counts only what the owner decides.
                inbox = (await ledger.ListAsync(CompanyKinds.Anfrage, status: "offen")).Count
                    + (await ledger.ListAsync(CompanyKinds.Vorhaben, status: "einspruchsfrist")).Count;
            }
            // Only the newest reload writes the state, so a fast project switch never shows another company's areas.
            if (generation != _mgmtGeneration) return;
            _mgmtLedger = ledger;
            _mgmtFirm = firm;
            _mgmtViews = views;
            _mgmtAreas = areas;
            _mgmtInboxCount = inbox;
            _mgmtView ??= ledger is null ? ManagementFoundingView : _mgmtViews.Count > 0 ? _mgmtViews[0].Id : ManagementStartView;
            if (ledger is not null && _mgmtView == ManagementFoundingView) _mgmtView = _mgmtViews.Count > 0 ? _mgmtViews[0].Id : ManagementStartView;
            if (_mgmtView != ManagementChatView && _mgmtView != ManagementInboxView && _mgmtView != ManagementJournalView && _mgmtView != ManagementSettingsView
                && !_mgmtView.StartsWith(ManagementObjectPrefix, StringComparison.Ordinal) && _mgmtView != ManagementFoundingView
                && _mgmtView != ManagementStartView && _mgmtViews.All(view => view.Id != _mgmtView))
                _mgmtView = _mgmtViews.Count > 0 ? _mgmtViews[0].Id : ManagementStartView;
            var offset = keepScroll ? _mgmtScroll?.VerticalOffset ?? 0 : 0;
            SyncLiveRunState();
            await RenderManagementViewAsync(generation, incremental: keepScroll);
            if (keepScroll && _mgmtScroll is not null) _mgmtScroll.ChangeView(null, offset, null, true);
            RenderSessionTabs();
            RenderSidebar();
            ShowChatView();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or CompanyValidationException or Microsoft.Data.Sqlite.SqliteException)
        {
            ShowError(exception.Message);
        }
    }

    private void SelectManagementView(string view)
    {
        _mgmtView = view;
        if (view == ManagementChatView)
        {
            ShowChatView();
            RenderSessionTabs();
            return;
        }
        _ = ReloadManagementAsync();
    }

    /// <summary>In management mode the default view is the cockpit; the planning chat is one of its tabs.</summary>
    private bool ManagementCockpitVisible => IsManagementMode && _mgmtView is not null && _mgmtView != ManagementChatView;

    // ── Tabs: views from the company record, then the fixed inbox and journal ──

    private int RenderManagementTabs(int position)
    {
        var wanted = new List<(string Key, string Glyph, string Title)>();
        if (_mgmtLedger is null) wanted.Add((ManagementFoundingView, "\uE710", "Gründung"));
        else
        {
            if (_mgmtViews.Count == 0) wanted.Add((ManagementStartView, CompanyLayout.Glyph("tacho"), "Start"));
            wanted.AddRange(_mgmtViews.Select(view => (view.Id, CompanyLayout.Glyph(view.Text("symbol"), "\uE80F"), view.Title)));
            wanted.Add((ManagementInboxView, CompanyLayout.Glyph("posteingang"), _mgmtInboxCount > 0 ? $"Posteingang ({_mgmtInboxCount.ToString(CultureInfo.InvariantCulture)})" : "Posteingang"));
            wanted.Add((ManagementJournalView, CompanyLayout.Glyph("kette"), "Journal"));
            wanted.Add((ManagementSettingsView, "", "Einstellungen"));
            if (_mgmtView?.StartsWith(ManagementObjectPrefix, StringComparison.Ordinal) == true)
                wanted.Add((_mgmtView, CompanyLayout.Glyph("entscheidung"), "Herkunft " + _mgmtView[ManagementObjectPrefix.Length..]));
        }
        foreach (var stale in _mgmtTabButtons.Keys.Where(key => wanted.All(item => item.Key != key)).ToList())
        {
            SessionTabsPanel.Children.Remove(_mgmtTabButtons[stale]);
            _mgmtTabButtons.Remove(stale);
        }
        foreach (var (key, glyph, title) in wanted)
        {
            if (!_mgmtTabButtons.TryGetValue(key, out var button))
            {
                button = TabButton();
                button.Height = 32;
                button.Padding = new Thickness(10, 0, 10, 0);
                var target = key;
                button.Click += (_, _) => SelectManagementView(target);
                _mgmtTabButtons[key] = button;
            }
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(CreateTabIcon(glyph));
            content.Children.Add(new TextBlock { Text = title, FontSize = 13 });
            button.Content = content;
            AutomationProperties.SetName(button, title);
            ApplyTabAppearance(button, _mgmtView == key && ManagementCockpitVisible);
            SetTabEnabled(button, !_sessionTabNavigationBusy);
            PositionTab(button, position);
            position++;
        }
        return position;
    }

    // ── Rendering of the current view ───────────────────────────────────

    private async Task RenderManagementViewAsync(int generation, bool incremental = false)
    {
        if (_mgmtBody is null) return;
        var body = _mgmtBody;
        var view = _mgmtView ?? ManagementStartView;
        // A background reload of the journal only adds the new entries; nothing is rebuilt, nothing flickers.
        if (incremental && view == ManagementJournalView && _mgmtLedger is { } journalLedger && await UpdateJournalAsync(journalLedger, body, generation)) return;
        body.Children.Clear();
        _mgmtJournalList = null;
        if (string.IsNullOrWhiteSpace(_mgmtWorkspace))
        {
            body.Children.Add(ManagementHint("Projekt erforderlich",
                "Die Firma braucht ein Projekt im Modus Unternehmen als Zuhause. Lege links über „+“ ein Projekt an (ein leerer Ordner genügt) und gründe dort die Firma. Gearbeitet wird danach in den Projekten, die du ihr in den Einstellungen freigibst."));
            return;
        }
        if (_mgmtLedger is null || view == ManagementFoundingView)
        {
            body.Children.Add(FoundingForm(_mgmtWorkspace!));
            return;
        }
        var ledger = _mgmtLedger;
        // The operation status is on top in every view; in „Übersicht“ the session card follows: what the working session answers, as it streams.
        body.Children.Add(OperationBanner(ledger));
        if (view == LiveCardViewId) body.Children.Add(LiveCard());
        if (view == ManagementInboxView) { await RenderInboxAsync(ledger, body, generation); return; }
        if (view == ManagementJournalView) { await RenderJournalAsync(ledger, body, generation); return; }
        if (view == ManagementSettingsView) { await RenderSettingsAsync(ledger, body, generation); return; }
        if (view.StartsWith(ManagementObjectPrefix, StringComparison.Ordinal)) { await RenderObjectAsync(ledger, body, view[ManagementObjectPrefix.Length..], generation); return; }
        if (view == ManagementStartView)
        {
            body.Children.Add(ManagementHint("Die Geschäftsführung richtet das Cockpit ein",
                "Noch gibt es keine Ansichten. Starte den Betrieb in der Betriebskarte oben links unter „Unternehmen“: Im Gründungslauf legt die Geschäftsführung Ansichten, Module und Bereiche selbst an. Alternativ kannst du im Planungschat einen Auftrag geben."));
            return;
        }
        var current = _mgmtViews.FirstOrDefault(item => item.Id == view);
        if (current is null) return;
        if (current.Text("zweck") is { Length: > 0 } purpose)
            body.Children.Add(new TextBlock { Text = purpose, FontSize = 13, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap });
        var modules = (await ledger.ListAsync(CompanyKinds.Modul)).Where(module => module.Text("ansicht") == current.Id && !module.Flag("inhaber_ausgeblendet"))
            .OrderByDescending(static module => module.Flag("inhaber_angeheftet")).ThenBy(static module => module.Number("position") ?? 1000).ThenBy(static module => module.CreatedSeq).ToList();
        if (generation != _mgmtGeneration) return;
        if (modules.Count == 0)
        {
            body.Children.Add(ManagementHint("Noch keine Module", "Diese Ansicht hat noch keine Module. Die Geschäftsführung legt sie mit company.layout an."));
            return;
        }
        body.Children.Add(ModuleGrid(ledger, modules, generation));
    }

    private Grid ModuleGrid(SqliteCompanyLedger ledger, IReadOnlyList<CompanyObject> modules, int generation)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        for (var column = 0; column < 12; column++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var row = 0;
        var col = 0;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var narrow = (_mgmtScroll?.ActualWidth ?? 1200) < 760;
        foreach (var module in modules)
        {
            var span = narrow ? 12 : (int)Math.Clamp(module.Number("spalten") ?? 6, 1, 12);
            if (col + span > 12)
            {
                row++;
                col = 0;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            var card = ModuleCard(ledger, module, generation);
            Grid.SetRow(card, row);
            Grid.SetColumn(card, col);
            Grid.SetColumnSpan(card, span);
            grid.Children.Add(card);
            col += span;
        }
        return grid;
    }

    // ── Shared building blocks ─────────────────────────────────────────

    private static Border ManagementCard(UIElement child, Brush? accent = null) => new()
    {
        Child = child,
        Padding = new Thickness(16, 14, 16, 14),
        CornerRadius = new CornerRadius(14),
        Background = GlassControlOr(ThemeBrush("MissumLayerStrongBrush", 29)),
        BorderBrush = accent ?? ThemeBrush("MissumStrokeBrush", 70),
        BorderThickness = new Thickness(1),
    };

    private static Border ManagementHint(string title, string text)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = text, FontSize = 13, Foreground = ThemeBrush("MissumMutedTextBrush", 170), TextWrapping = TextWrapping.Wrap });
        return ManagementCard(panel);
    }

    private static SolidColorBrush SemanticBrush(string? meaning) => meaning switch
    {
        "gut" => new SolidColorBrush(Color.FromArgb(255, 62, 207, 110)),
        "warnung" => new SolidColorBrush(Color.FromArgb(255, 242, 184, 75)),
        "fehler" => new SolidColorBrush(Color.FromArgb(255, 240, 98, 98)),
        "vorschlag" => new SolidColorBrush(Color.FromArgb(255, 167, 139, 250)),
        "info" => new SolidColorBrush(Color.FromArgb(255, 96, 160, 255)),
        _ => ThemeBrush("MissumMutedTextBrush", 160),
    };

    /// <summary>Status values of the record mapped to a meaning, so chips read the same everywhere.</summary>
    private static string StatusMeaning(string? status) => status switch
    {
        "erledigt" or "erreicht" or "veroeffentlicht" or "gestuetzt" or "angenommen" or "fristablauf_angenommen" or "behoben" or "aktiv" or "erfolgreich" or "laeuft" => "gut",
        "offen" or "entwurf" or "geprueft" or "einspruchsfrist" or "pausiert" or "strittig" or "ungeprueft" => "warnung",
        "blockiert" or "abgebrochen" or "widerlegt" or "abgelehnt" or "fehlgeschlagen" or "zurueckgenommen" or "fehler" or "notbremse" => "fehler",
        "vorschlag" => "vorschlag",
        _ => "neutral",
    };

    private static Border Chip(string text, string meaning)
    {
        var brush = SemanticBrush(meaning);
        return new Border
        {
            Child = new TextBlock { Text = text, FontSize = 11.5, Foreground = brush },
            Padding = new Thickness(7, 1, 7, 2),
            CornerRadius = new CornerRadius(7),
            BorderBrush = brush,
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromArgb(24, brush.Color.R, brush.Color.G, brush.Color.B)),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private HyperlinkButton ObjectLink(string id, string? label = null)
    {
        var button = new HyperlinkButton { Content = label ?? id, Padding = new Thickness(0), FontSize = 12.5 };
        button.Click += (_, _) => SelectManagementView(ManagementObjectPrefix + id);
        return button;
    }

    private async Task ManagementActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception exception) when (exception is CompanyValidationException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            ShowError(exception.Message);
        }
    }

    // ── Operation banner ───────────────────────────────────────────────

    private static Border OperationBanner(SqliteCompanyLedger ledger)
    {
        var state = CompanyOperations.State(ledger.CompanyId);
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var running = CompanyOperations.IsRunning(ledger.CompanyId);
        // The owner's Weisung from the session window runs even while the operation is stopped.
        var directive = !running && Companies.OwnerDirectiveRunActive(ledger.CompanyId);
        var meaning = directive ? "gut" : !running ? "neutral" : state.Status is "fehler" ? "fehler" : state.Status is "wartet" or "pflege" ? "warnung" : "gut";
        grid.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = SemanticBrush(meaning), VerticalAlignment = VerticalAlignment.Center });
        var text = new StackPanel { Spacing = 3 };
        text.Children.Add(new TextBlock
        {
            Text = running ? (state.CurrentTask ?? OperationLabel(state.Status)) : directive ? "Deine Weisung wird bearbeitet" : "Betrieb angehalten",
            FontSize = 14.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        });
        var detail = running
            ? $"{OperationLabel(state.Status)}{(state.Detail is { Length: > 0 } d ? " · " + d : string.Empty)} · {state.TasksToday.ToString(CultureInfo.InvariantCulture)} Aufgaben heute"
            : directive ? "Die Geschäftsführung arbeitet im Sitzungsfenster an deiner Weisung – auch bei angehaltenem Betrieb. Starte den Betrieb oben links, damit die Firma danach selbstständig weiterarbeitet."
            : "Starte den Betrieb in der Betriebskarte oben links unter „Unternehmen“. Die Firma arbeitet dann durchgängig, solange Missum geöffnet ist, und pausiert, wenn du arbeitest.";
        text.Children.Add(new TextBlock { Text = detail, FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return ManagementCard(grid);
    }

    private static string OperationLabel(string status) => status switch
    {
        "laeuft" => "Betrieb läuft",
        "wartet" => "Wartet auf dich",
        "bereit" => "Bereit, nichts offen",
        "pflege" => "Pflegebetrieb",
        "fehler" => "Störung",
        _ => "Angehalten",
    };
}
