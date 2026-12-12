using System.Globalization;
using System.Text.Json;
using Missum.App.Controls;
using Missum.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Missum.App.Pages;

/// <summary>
/// Mode „Unternehmen“: the tabs Übersicht (tiles the local AI defines), Chat (the usual Codex chat), Datenbank
/// (the summaries of all steps, each with its git diff) and Einstellungen (name and general goal). The right sidebar
/// is the one of the Codex mode, unchanged.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private const string CompanyMode = "company";
    private CompanyService? _companyService;
    private SessionViewKind? _activeCompanyView;
    private Guid _companySession;
    private JsonElement _companyState;
    private string? _companyWorkspace;
    private long _companyRefresh;
    private Guid? _companyProcessDetail;
    private Guid? _companyShownProcess;
    private string? _companyDatabaseSignature;
    private double _companyDatabaseOffset;
    private readonly List<NativeDiffView> _companyDiffViews = [];
    private double _companyTileWidth;
    private readonly Dictionary<SessionViewKind, Button> _companyTabs = [];
    private readonly ContentControl _companyHost = new() { Visibility = Visibility.Collapsed,
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly StackPanel _companyContent = new() { Spacing = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
    private ScrollViewer? _companyScroll;
    private TextBox? _companyNameBox;
    private TextBox? _companyGoalBox;
    private Button? _companySettingsSave;
    private TextBlock? _companySettingsStatus;
    private TextBlock? _companySettingsCount;
    private (string Name, string Goal) _companySettingsBaseline;
    private string _companySettingsNote = "";

    private bool IsCompanyMode => _mode == CompanyMode;

    /// <summary>The company's continuous operation is on: it runs now or starts its next run by itself.</summary>
    private bool IsCompanyContinuous => IsCompanyMode && _companyWorkspace is not null && _companyState.ValueKind == JsonValueKind.Object
        && _companyState.TryGetProperty("isRunning", out var flag) && flag.ValueKind == JsonValueKind.True;

    /// <summary>
    /// What both stop controls show: „Unternehmen anhalten“ in the overview and the stop state of the send button
    /// in the chat tab. Either one stops the run and the continuous operation alike (<see cref="StopCompanyAsync"/>).
    /// </summary>
    private bool IsCompanyActive => IsCompanyMode && (_running || IsCompanyContinuous);

    private CompanyService Companies
    {
        get
        {
            if (_companyService is null)
            {
                _companyService = App.Current.GetService<CompanyService>();
                _companyService.Changed += OnCompanyChanged;
            }
            return _companyService;
        }
    }

    private void DisposeCompany()
    {
        if (_companyService is not null) _companyService.Changed -= OnCompanyChanged;
        foreach (var view in _companyDiffViews) view.Dispose();
        _companyDiffViews.Clear();
    }

    private void OnCompanyChanged(string workspace)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_disposed && IsCompanyMode && string.Equals(workspace, _companyWorkspace, StringComparison.OrdinalIgnoreCase))
                _ = RefreshCompanyAsync();
        });
    }

    /// <summary>Called with every full snapshot. Opening a company session shows its overview first.</summary>
    private void SyncCompanySession(bool sessionChanged)
    {
        if (!IsCompanyMode)
        {
            if (_activeCompanyView is not null) ShowChatView();
            _companySession = Guid.Empty;
            _companyWorkspace = null;
            // The sidebar of another mode is drawn without the projects; coming back loads and draws them again.
            _companyProjectsSignature = "";
            return;
        }
        var workspace = S(_snapshot, "workspacePath");
        _companyWorkspace = string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace) ? null : CompanyService.Normalize(workspace);
        if (_companySession != _session || sessionChanged)
        {
            _companySession = _session;
            _companyState = default;
            _companyProcessDetail = null;
            // A running company is best followed in the chat; otherwise the overview is the home of the mode.
            if (_running) ShowChatView();
            else ShowCompanyView(SessionViewKind.CompanyOverview);
        }
        _ = RefreshCompanyAsync();
    }

    private async Task RefreshCompanyAsync()
    {
        var workspace = _companyWorkspace;
        var refresh = ++_companyRefresh;
        if (workspace is null)
        {
            _companyState = default;
            if (_companyProjects.Count > 0) { _companyProjects = []; _companyProjectsSignature = ""; RenderSidebar(); }
            RenderCompanyView();
            return;
        }
        if (_companyProjectChoicesFolder is { } listed && listed != workspace) { _companyProjectChoices = null; _companyProjectChoicesFolder = null; }
        _ = RefreshCompanyProjectsAsync(workspace);
        try
        {
            // The state includes the folder check, so every opening and every finished run rechecks the project folder.
            var state = await Task.Run(() => Companies.BuildStateAsync(workspace, _lifetime.Token));
            if (_disposed || refresh != _companyRefresh || workspace != _companyWorkspace) return;
            var wasActive = IsCompanyActive;
            _companyState = state;
            RenderCompanyView();
            // The send button of the chat tab follows the continuous operation (stop between two runs, too).
            if (wasActive != IsCompanyActive) SetRunning();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    private void RemoveCompanyTabs()
    {
        foreach (var button in _companyTabs.Values) SessionTabsPanel.Children.Remove(button);
    }

    private int RenderCompanyTab(SessionViewKind view, int position)
    {
        if (!_companyTabs.TryGetValue(view, out var button))
        {
            var (glyph, title) = view switch
            {
                SessionViewKind.CompanyOverview => ("", "Übersicht"),
                SessionViewKind.CompanyDatabase => ("", "Datenbank"),
                _ => ("", "Einstellungen"),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(CreateTabIcon(glyph));
            row.Children.Add(new TextBlock { Text = NativeText.Get(title), FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            button = TabButton();
            button.Content = row;
            button.Padding = new Thickness(10, 0, 10, 0);
            button.Click += (_, _) => ShowCompanyView(view);
            SetTabName(button, NativeText.Get(title));
            _companyTabs[view] = button;
        }
        ApplyTabAppearance(button, _activeCompanyView == view);
        SetTabEnabled(button, !_sessionTabNavigationBusy);
        PositionTab(button, position);
        return position + 1;
    }

    private void ShowCompanyView(SessionViewKind view)
    {
        if (_disposed || !IsCompanyMode || _session == Guid.Empty) return;
        if (_activeCompanyView is null) SaveConversationOffset();
        ShowChatView();
        ShowParentConversation();
        if (_companyHost.Parent is null)
        {
            var parent = (Panel)ResearchHost.Parent;
            parent.Children.Add(_companyHost);
            Grid.SetRow(_companyHost, Grid.GetRow(ResearchHost));
            Grid.SetColumn(_companyHost, Grid.GetColumn(ResearchHost));
            _companyScroll = new ScrollViewer { Content = _companyContent, Padding = new Thickness(28, 20, 28, 28),
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            _companyScroll.SizeChanged += (_, args) =>
            {
                // Tiles reflow when the width crosses a column breakpoint.
                if (_activeCompanyView is SessionViewKind.CompanyOverview or SessionViewKind.CompanySettings
                    && CompanyColumns(args.NewSize.Width) != CompanyColumns(_companyTileWidth))
                {
                    _companyTileWidth = args.NewSize.Width;
                    RenderCompanyView();
                }
                _companyTileWidth = args.NewSize.Width;
            };
            _companyHost.Content = _companyScroll;
        }
        if (_activeCompanyView != view) { _companyProcessDetail = null; _companyScroll?.ChangeView(null, 0, null, disableAnimation: true); }
        _activeCompanyView = view;
        // Opening a tab always builds it anew.
        _companyShownProcess = null; _companyDatabaseSignature = null;
        if (view != SessionViewKind.CompanySettings) _companySettingsNote = "";
        BodyGrid.Visibility = Visibility.Collapsed;
        _companyHost.Visibility = Visibility.Visible;
        RenderCompanyView();
        RenderSessionTabs();
    }

    private void HideCompanyView()
    {
        _activeCompanyView = null;
        _companyHost.Visibility = Visibility.Collapsed;
    }

    private void RenderCompanyView()
    {
        if (_activeCompanyView is not { } view || _disposed) return;
        // Typing in the settings must survive background refreshes: while a box has the focus or holds unsaved text.
        if (view == SessionViewKind.CompanySettings && _companyNameBox is not null && _companyContent.Children.Count > 0
            && (_companyNameBox.FocusState != FocusState.Unfocused || _companyGoalBox?.FocusState != FocusState.Unfocused || CompanySettingsDirty)) return;
        // Background refreshes leave the Datenbank tab alone while it shows what is current: an open summary never
        // changes (its opened diffs stay open), and the list only grows.
        if (view == SessionViewKind.CompanyDatabase && _companyWorkspace is not null && _companyState.ValueKind == JsonValueKind.Object
            && _companyContent.Children.Count > 0
            && (_companyProcessDetail is { } shown ? _companyShownProcess == shown : _companyDatabaseSignature == CompanyDatabaseSignature())) return;
        foreach (var diff in _companyDiffViews) diff.Dispose();
        _companyDiffViews.Clear();
        _companyContent.Children.Clear();
        _companyNameBox = null; _companyGoalBox = null;
        _companySettingsSave = null; _companySettingsStatus = null; _companySettingsCount = null;
        _companyShownProcess = null; _companyDatabaseSignature = null;
        if (_companyWorkspace is null)
        {
            _companyContent.Children.Add(CompanyPageHeader(NativeText.Get("Unternehmen"),
                NativeText.Get("Lege in der linken Seitenleiste über „+“ einen Projektordner an. Dort liegen alle Dateien des Unternehmens."), back: null));
            return;
        }
        if (_companyState.ValueKind != JsonValueKind.Object)
        {
            _companyContent.Children.Add(new ProgressRing { IsActive = true, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Left });
            return;
        }
        switch (view)
        {
            case SessionViewKind.CompanyOverview: RenderCompanyOverview(); break;
            case SessionViewKind.CompanyDatabase: RenderCompanyDatabase(); break;
            default: RenderCompanySettings(); break;
        }
    }

    // ---- Übersicht ----

    private static int CompanyColumns(double width) => width < 460 ? 1 : width < 720 ? 2 : 4;

    private void RenderCompanyOverview()
    {
        var state = _companyState;
        // Only the name and the tiles: the general goal lives in the tab „Einstellungen“.
        _companyContent.Children.Add(CompanyPageHeader(S(state, "name", "Unternehmen"), "", back: null));

        var columns = CompanyColumns(_companyTileWidth <= 0 ? 1000 : _companyTileWidth);
        var fixedTiles = new List<(FrameworkElement Tile, int Width)> { (CompanyStartTile(state), 2) };
        if (S(state, "siteUrl") is { Length: > 0 } url)
            fixedTiles.Add((CompanyLinkTile("Lokale Webseite", url, "Im Browser öffnen", url), 1));
        if (state.TryGetProperty("folder", out var folder))
        {
            var changes = folder.TryGetProperty("changeCount", out var count) && count.TryGetInt32(out var number) ? number : 0;
            var files = folder.TryGetProperty("fileCount", out var fileCount) && fileCount.TryGetInt32(out var fileNumber) ? fileNumber : 0;
            fixedTiles.Add((CompanyTextTile("Projektordner", string.Create(CultureInfo.InvariantCulture, $"{files} ") + NativeText.Get("Dateien")
                + (changes > 0 ? "\n" + string.Create(CultureInfo.InvariantCulture, $"{changes} ") + NativeText.Get("Änderungen seit dem letzten Lauf") : "\n" + NativeText.Get("Geprüft, keine neuen Änderungen"))), 1));
        }
        _companyContent.Children.Add(CompanyTileGrid(fixedTiles, columns));

        var groups = Items(state, "overview");
        foreach (var group in groups)
        {
            var title = S(group, "title");
            if (title.Length > 0)
                _companyContent.Children.Add(new TextBlock { Text = title, FontSize = 15, Margin = new Thickness(0, 6, 0, -4),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = NativeThemeBrushes.Text });
            _companyContent.Children.Add(CompanyTileGrid(Items(group, "tiles").Select(tile =>
            {
                var height = tile.TryGetProperty("height", out var h) && h.TryGetInt32(out var parsedHeight) ? Math.Clamp(parsedHeight, 1, 3) : 1;
                var width = tile.TryGetProperty("width", out var w) && w.TryGetInt32(out var parsedWidth) ? Math.Clamp(parsedWidth, 1, 4) : 1;
                return ((FrameworkElement)CompanyTile(S(tile, "title"), new NativeStreamingMarkdown(S(tile, "content")), height, S(tile, "accent")), width);
            }).ToList(), columns));
        }
    }

    /// <summary>Shelf layout: tiles keep their order and width (in columns); a tile that no longer fits starts a new row.</summary>
    private static Grid CompanyTileGrid(IReadOnlyList<(FrameworkElement Tile, int Width)> tiles, int columns)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        for (var index = 0; index < columns; index++) grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        int row = 0, column = 0;
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        foreach (var (tile, requested) in tiles)
        {
            // Four columns are the design width; on two columns wide tiles span both.
            var width = columns == 4 ? requested : columns == 2 ? (requested >= 3 ? 2 : 1) : 1;
            if (column + width > columns)
            {
                row++; column = 0;
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            }
            Grid.SetRow(tile, row); Grid.SetColumn(tile, column); Grid.SetColumnSpan(tile, width);
            grid.Children.Add(tile);
            column += width;
        }
        return grid;
    }

    private static Border CompanyTile(string title, UIElement body, int height = 1, string accent = "neutral")
    {
        var panel = new StackPanel { Spacing = 8 };
        if (title.Length > 0)
            panel.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = NativeThemeBrushes.Text });
        panel.Children.Add(body);
        var accentColor = accent switch
        {
            "info" => Windows.UI.Color.FromArgb(255, 79, 142, 247),
            "success" => Windows.UI.Color.FromArgb(255, 63, 185, 119),
            "warning" => Windows.UI.Color.FromArgb(255, 224, 164, 54),
            "danger" => Windows.UI.Color.FromArgb(255, 229, 92, 92),
            _ => (Windows.UI.Color?)null,
        };
        return new Border
        {
            Child = panel,
            MinHeight = 96 * height + 12 * (height - 1),
            Padding = new Thickness(16, 14, 16, 14),
            CornerRadius = new CornerRadius(12),
            Background = GlassControlOr(ThemeBrush("MissumLayerStrongBrush", 29)),
            BorderBrush = accentColor is { } color ? new SolidColorBrush(color) : GlassRimOr(ThemeBrush("MissumStrokeBrush", 58)),
            BorderThickness = accentColor is null ? new Thickness(1) : new Thickness(3, 1, 1, 1),
            VerticalAlignment = VerticalAlignment.Stretch,
        };
    }

    private static Border CompanyTextTile(string title, string text) => CompanyTile(title, new TextBlock
    {
        Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText,
    });

    private Border CompanyLinkTile(string title, string text, string action, string url)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText });
        var open = new Button { Content = NativeText.Get(action) };
        open.Click += async (_, _) =>
        {
            try { await Launcher.LaunchUriAsync(new Uri(url)); }
            catch (Exception exception) { ShowError(exception.Message); }
        };
        panel.Children.Add(open);
        return CompanyTile(NativeText.Get(title), panel);
    }

    /// <summary>The one fixed tile: start, continue or stop the company.</summary>
    private Border CompanyStartTile(JsonElement state)
    {
        var continuous = IsCompanyContinuous;
        var started = Items(state, "process").Length > 0 || _messages.Count > 0;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Get(_running
                ? "Die lokale AI führt das Unternehmen gerade. Den Lauf siehst du im Tab „Chat“; ein Prompt dort lenkt sofort um."
                : continuous
                    ? "Der Dauerbetrieb ist eingeschaltet. Der nächste AI-Lauf startet gleich von selbst."
                    : "Die lokale AI prüft den Projektordner, setzt sich Ziele und baut das Unternehmen selbstständig auf und aus."),
            FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText,
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (_running || continuous)
        {
            var stop = new Button { Content = NativeText.Get("Unternehmen anhalten") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(stop, "CompanyStopButton");
            stop.Click += async (_, _) => await StopCompanyAsync();
            var chat = new Button { Content = NativeText.Get("Chat öffnen") };
            chat.Click += (_, _) => { ShowChatView(); RenderSessionTabs(); };
            buttons.Children.Add(stop); buttons.Children.Add(chat);
        }
        else
        {
            var start = new Button { Content = NativeText.Get(started ? "Unternehmen fortsetzen" : "Unternehmen starten"),
                Style = (Style)Application.Current.Resources["MissumPrimaryButtonStyle"] };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(start, "CompanyStartButton");
            start.Click += async (_, _) => await StartCompanyAsync(started);
            buttons.Children.Add(start);
        }
        panel.Children.Add(buttons);
        return CompanyTile(NativeText.Get(_running ? "Unternehmen läuft" : continuous ? "Dauerbetrieb aktiv" : started ? "Unternehmen fortsetzen" : "Unternehmen starten"), panel,
            accent: _running || continuous ? "success" : "neutral");
    }

    private long _companyPromptEpoch;

    /// <summary>
    /// „Unternehmen fortsetzen“ continued an interrupted run instead of sending a new prompt: no prompt is pending in
    /// this chat, and when that run belongs to a project's session this chat is not the one that runs.
    /// </summary>
    private void ObserveCompanyResumed(JsonElement data)
    {
        if (S(data, "sessionId") != _session.ToString()) return;
        _changeReceiptState.CancelPrompt(_session, _companyPromptEpoch);
        if (S(data, "resumedSessionId") == _session.ToString()) return;
        _running = false; SetRunning(); ChatStatus = "";
    }

    private async Task StartCompanyAsync(bool continues)
    {
        if (_disposed || _running || _sendPending || _companyWorkspace is not { } workspace || !_navigationState.CanEditComposer) return;
        var session = _session;
        try
        {
            await Companies.SetRunningAsync(workspace, true, _lifetime.Token);
            if (_disposed || session != _session) return;
            ShowChatView();
            RenderSessionTabs();
            OnScrollToBottom(this, new RoutedEventArgs());
            var promptEpoch = _companyPromptEpoch = _changeReceiptState.BeginPrompt(session);
            ResetChangesSummary();
            _finishedSessions.Remove(session); _running = true; SetRunning(); _chatErrors.Remove(session); RefreshChatNotices(); ChatStatus = "Anfrage wird vorbereitet …";
            if (!await CommandAsync("chat.send", new { sessionId = session, prompt = continues ? CompanyService.ContinuePrompt : CompanyService.StartPrompt,
                    attachmentIds = Array.Empty<Guid>(), extensionActionId = (string?)null }))
            {
                _changeReceiptState.CancelPrompt(session, promptEpoch);
                if (_session == session) { _running = false; SetRunning(); _ = RefreshForExternalActivationAsync(); }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    /// <summary>
    /// The one way to stop a company, used by „Unternehmen anhalten“ and the stop button of the chat tab: the
    /// continuous operation ends first (so no next run starts), then the current or waiting run is cancelled.
    /// </summary>
    private async Task StopCompanyAsync()
    {
        if (_disposed || _companyWorkspace is not { } workspace) return;
        var session = _session;
        try
        {
            await Companies.SetRunningAsync(workspace, false, _lifetime.Token);
            if (_disposed || session != _session) return;
            await CommandAsync("chat.cancel", new { sessionId = session });
            await RefreshCompanyAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }

    // ---- Datenbank ----

    /// <summary>
    /// The summaries as a chronological list, newest first and grouped by day: one card per summary. A card opens
    /// the summary as its own page with a back button, as a skill does in the settings.
    /// </summary>
    private void RenderCompanyDatabase()
    {
        if (_companyProcessDetail is { } detail) { RenderCompanyProcess(detail); return; }
        var entries = Items(_companyState, "process");
        _companyDatabaseSignature = CompanyDatabaseSignature();
        var culture = NativeText.FormatCulture;
        string subtitle;
        if (entries.Length == 0)
            subtitle = NativeText.Select("Die lokale AI hält hier jeden abgeschlossenen Schritt als Zusammenfassung fest.",
                "The local AI records every completed step here as a summary.");
        else
        {
            var latest = CompanyLocalTime(entries[0]);
            subtitle = string.Join(" · ",
                CompanyCount(entries.Length, "Zusammenfassung", "Zusammenfassungen", "summary", "summaries"),
                CompanyCount(entries.Sum(CompanyFileCount), "geänderte Datei", "geänderte Dateien", "changed file", "changed files"),
                NativeText.Format("zuletzt {0}, {1}", "latest {0}, {1}", CompanyDayLabel(latest.Date, inSentence: true), latest.ToString("t", culture)));
        }
        _companyContent.Children.Add(CompanyPageHeader(NativeText.Select("Datenbank", "Database"), subtitle, back: null));
        if (entries.Length == 0) return;

        var cards = new StackPanel { Spacing = 10 };
        foreach (var day in entries.GroupBy(static entry => CompanyLocalTime(entry).Date).OrderByDescending(static group => group.Key))
        {
            cards.Children.Add(CompanyDayHeader(CompanyDayLabel(day.Key), day.Count(), first: cards.Children.Count == 0));
            foreach (var entry in day.OrderByDescending(static entry => entry.TryGetProperty("sequence", out var value) && value.TryGetInt64(out var number) ? number : 0))
            {
                if (!Guid.TryParse(S(entry, "id"), out var id)) continue;
                var files = CompanyFileCount(entry);
                var details = NativeText.Select("Nr. ", "No. ") + S(entry, "sequence") + " · "
                    + (files == 0 ? NativeText.Select("keine Dateiänderung", "no file changes") : CompanyCount(files, "Datei", "Dateien", "file", "files"))
                    + (S(entry, "commitId") is { Length: > 0 } commit ? " · Commit " + commit : "");
                var summary = CompanyPlainText(S(entry, "summary"));
                cards.Children.Add(NativeOpenCard.Create(files == 0 ? "\uE70B" : "\uE943", files == 0 ? "documents" : "code", S(entry, "title"), details,
                    () => OpenCompanyProcess(id), summary.Length == 0 ? null : summary, CompanyLocalTime(entry).ToString("t", culture)));
            }
        }
        if (entries.Length >= CompanyService.ShownProcessEntries)
            cards.Children.Add(CompanyNote(NativeText.Format("Die Liste zeigt die neuesten {0} Zusammenfassungen. Ältere bleiben in der Datenbank gespeichert.",
                "The list shows the latest {0} summaries. Older ones stay stored in the database.", CompanyService.ShownProcessEntries)));
        _companyContent.Children.Add(cards);
    }

    private void OpenCompanyProcess(Guid id)
    {
        _companyDatabaseOffset = _companyScroll?.VerticalOffset ?? 0;
        _companyProcessDetail = id;
        _companyScroll?.ChangeView(null, 0, null, disableAnimation: true);
        RenderCompanyView();
    }

    private void CloseCompanyProcess()
    {
        _companyProcessDetail = null;
        RenderCompanyView();
        // The list returns to where the summary was opened.
        _companyScroll?.UpdateLayout();
        _companyScroll?.ChangeView(null, _companyDatabaseOffset, null, disableAnimation: true);
    }

    /// <summary>The page of one summary: its text as a card, then one card per changed file with its diff.</summary>
    private void RenderCompanyProcess(Guid id)
    {
        var listed = Items(_companyState, "process").FirstOrDefault(entry => Guid.TryParse(S(entry, "id"), out var parsed) && parsed == id);
        if (listed.ValueKind != JsonValueKind.Object) { _companyProcessDetail = null; RenderCompanyDatabase(); return; }
        var time = CompanyLocalTime(listed);
        var culture = NativeText.FormatCulture;
        _companyContent.Children.Add(CompanyPageHeader(S(listed, "title"), string.Join(" · ", time.ToString("D", culture), time.ToString("t", culture),
            NativeText.Select("Nr. ", "No. ") + S(listed, "sequence")) + (S(listed, "commitId") is { Length: > 0 } commit ? " · Commit " + commit : ""),
            CloseCompanyProcess));
        var body = new StackPanel { Spacing = 10 };
        if (S(listed, "summary") is { Length: > 0 } summary)
            body.Children.Add(new Border { Child = new NativeStreamingMarkdown(summary), Style = (Style)Application.Current.Resources["MissumCardStyle"] });
        _companyContent.Children.Add(body);
        _companyShownProcess = id;
        _ = AddCompanyProcessFilesAsync(id, body);
    }

    private async Task AddCompanyProcessFilesAsync(Guid id, StackPanel body)
    {
        Missum.Core.Company.CompanyProcessEntry? entry;
        try { entry = await Task.Run(() => Companies.GetProcessAsync(id, _lifetime.Token)); }
        catch (OperationCanceledException) { return; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); return; }
        // Only the page that asked gets the files: the user may have gone back or opened another summary meanwhile.
        if (_disposed || entry is null || _companyShownProcess != id || body.Parent is null) return;
        var files = Missum.Core.Company.CompanyDiff.Files(entry.ChangedFiles, entry.Diff);
        if (files.Count == 0)
        {
            body.Children.Add(CompanyNote(NativeText.Select("Dieser Schritt hat keine Dateien geändert.", "This step changed no files.")));
            return;
        }
        var heading = new Grid { Margin = new Thickness(0, 6, 0, 0), ColumnSpacing = 12 };
        heading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.Children.Add(new TextBlock { Text = NativeText.Select("Änderungen", "Changes"), Foreground = NativeThemeBrushes.Text,
            Style = (Style)Application.Current.Resources["MissumSectionTitleStyle"] });
        var total = CompanyChangeText(CompanyCount(files.Count, "Datei", "Dateien", "file", "files"), files.Sum(static file => file.Added), files.Sum(static file => file.Removed));
        total.VerticalAlignment = VerticalAlignment.Bottom; total.Margin = new Thickness(0, 0, 2, 3);
        Grid.SetColumn(total, 1);
        heading.Children.Add(total);
        body.Children.Add(heading);
        // A small step shows its diffs at once; a large one stays a list of files that open on a click.
        var open = files.Count == 1 || (files.Count <= 6 && entry.Diff.Length <= 60_000);
        foreach (var file in files) body.Children.Add(CompanyFileCard(file, open));
        if (entry.Diff.EndsWith("(Diff gekürzt)", StringComparison.Ordinal))
            body.Children.Add(CompanyNote(NativeText.Select("Der Diff dieses Schritts war sehr groß und ist gekürzt gespeichert.", "The diff of this step was very large and is stored shortened.")));
    }

    /// <summary>One changed file: icon, path, kind and line counts; a click shows or hides its diff below.</summary>
    private Border CompanyFileCard(Missum.Core.Company.CompanyFileChange file, bool open)
    {
        var (glyph, key, kind) = file.Kind switch
        {
            "added" => ("\uECC8", "code", NativeText.Select("Neu", "New")),
            "deleted" => ("\uE74D", "caution", NativeText.Select("Gelöscht", "Deleted")),
            "renamed" => ("\uE8AC", "code", NativeText.Select("Umbenannt", "Renamed")),
            _ => ("\uE70F", "code", NativeText.Select("Geändert", "Changed")),
        };
        var hasDiff = file.Diff.Length > 0;
        var row = new Grid { ColumnSpacing = 12, Margin = new Thickness(14, 10, 14, 10) };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(24) });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16, Foreground = NativeIconPalette.BrushFor(key), VerticalAlignment = VerticalAlignment.Center });
        var labels = new StackPanel { Spacing = 3 };
        labels.Children.Add(new TextBlock { Text = file.Path, FontSize = 13, FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = NativeThemeBrushes.Text });
        labels.Children.Add(CompanyChangeText(hasDiff ? kind : kind + " · " + NativeText.Select("kein Textdiff", "no text diff"), file.Added, file.Removed));
        Grid.SetColumn(labels, 1);
        row.Children.Add(labels);
        var container = new Border
        {
            CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
            BorderBrush = NativeThemeBrushes.Resource("MissumStrokeBrush", 55), Background = NativeThemeBrushes.Resource("MissumLayerBrush", 33),
        };
        ToolTipService.SetToolTip(row, file.Path);
        if (!hasDiff) { container.Child = row; return container; }

        var toggle = new TextBlock { FontSize = 12, Foreground = NativeThemeBrushes.MutedText, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(toggle, 2);
        row.Children.Add(toggle);
        var diffHost = new Border { BorderBrush = NativeThemeBrushes.Resource("MissumStrokeBrush", 55), BorderThickness = new Thickness(0, 1, 0, 0) };
        NativeDiffView? view = null;
        void Show(bool expanded)
        {
            toggle.Text = NativeText.Get(expanded ? "Diff ausblenden" : "Diff anzeigen");
            diffHost.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            if (expanded && view is null)
            {
                view = new NativeDiffView(file.Diff, wrapLines: true);
                _companyDiffViews.Add(view);
                diffHost.Child = view;
            }
            else if (!expanded && view is not null)
            {
                diffHost.Child = null;
                _companyDiffViews.Remove(view);
                view.Dispose();
                view = null;
            }
        }
        var panel = new StackPanel();
        panel.Children.Add(NativeOpenCard.Surface(row, file.Path, () => Show(view is null), framed: false));
        panel.Children.Add(diffHost);
        container.Child = panel;
        Show(open);
        return container;
    }

    /// <summary>Kind or file count in the muted text color, followed by the added and removed lines in the diff colors.</summary>
    private static TextBlock CompanyChangeText(string lead, int added, int removed)
    {
        var text = new TextBlock { FontSize = 12, Foreground = NativeThemeBrushes.MutedText, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = lead });
        if (added > 0)
            text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "   +" + added.ToString(CultureInfo.InvariantCulture),
                Foreground = NativeThemeBrushes.Resource("MissumSuccessBrush", Windows.UI.Color.FromArgb(255, 0x31, 0xC7, 0x7D)) });
        if (removed > 0)
            text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "   \u2212" + removed.ToString(CultureInfo.InvariantCulture),
                Foreground = NativeThemeBrushes.Resource("MissumDangerBrush", Windows.UI.Color.FromArgb(255, 0xFF, 0x62, 0x5A)) });
        return text;
    }

    /// <summary>Title and subtitle of a page in the look of the settings pages; with <paramref name="back"/> a back button in front.</summary>
    private static Grid CompanyPageHeader(string title, string subtitle, Action? back)
    {
        // Without the back button the title starts at the left edge of the cards.
        var grid = new Grid { ColumnSpacing = back is null ? 0 : 12, Margin = new Thickness(back is null ? 2 : 0, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (back is not null)
        {
            var label = NativeText.Select("Zurück zur Datenbank", "Back to the database");
            var button = new Button
            {
                Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Top,
                Style = (Style)Application.Current.Resources["NavigationBackButtonNormalStyle"],
                Foreground = ThemeBrush("MissumIconNavigationBrush", 220),
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, "CompanyProcessBack");
            ToolTipService.SetToolTip(button, label);
            button.Click += (_, _) => back();
            grid.Children.Add(button);
        }
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, Foreground = NativeThemeBrushes.Text, Style = (Style)Application.Current.Resources["MissumPageTitleStyle"] });
        if (subtitle.Length > 0)
            text.Children.Add(new TextBlock { Text = subtitle, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    /// <summary>Head of a day in the list: the day, the number of its summaries and a hairline to the right edge.</summary>
    private static Grid CompanyDayHeader(string day, int count, bool first)
    {
        var grid = new Grid { ColumnSpacing = 10, Margin = new Thickness(2, first ? 0 : 12, 2, 0) };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = day, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = NativeThemeBrushes.Text });
        var number = new TextBlock { Text = count.ToString(CultureInfo.InvariantCulture), FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Foreground = NativeThemeBrushes.MutedText };
        Grid.SetColumn(number, 1);
        grid.Children.Add(number);
        var line = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center, Background = NativeThemeBrushes.Resource("MissumStrokeBrush", 55) };
        Grid.SetColumn(line, 2);
        grid.Children.Add(line);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(grid, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        return grid;
    }

    private static TextBlock CompanyNote(string text) => new()
    {
        Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 2, 0), Foreground = NativeThemeBrushes.MutedText,
    };

    /// <summary>„Heute“, „Gestern“ or the full date; lower case inside a sentence.</summary>
    private static string CompanyDayLabel(DateTime day, bool inSentence = false)
    {
        var today = DateTime.Now.Date;
        return day == today ? NativeText.Select(inSentence ? "heute" : "Heute", inSentence ? "today" : "Today")
            : day == today.AddDays(-1) ? NativeText.Select(inSentence ? "gestern" : "Gestern", inSentence ? "yesterday" : "Yesterday")
            : day.ToString(inSentence ? "d" : "D", NativeText.FormatCulture);
    }

    private static string CompanyCount(int count, string german, string germanPlural, string english, string englishPlural) =>
        count.ToString(CultureInfo.InvariantCulture) + " " + NativeText.Select(count == 1 ? german : germanPlural, count == 1 ? english : englishPlural);

    private static int CompanyFileCount(JsonElement entry) => S(entry, "changedFiles").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

    private static DateTime CompanyLocalTime(JsonElement entry) =>
        DateTimeOffset.TryParse(S(entry, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
            ? time.ToLocalTime().DateTime : DateTime.MinValue;

    /// <summary>A summary as running text for its card: Markdown marks and line breaks removed.</summary>
    private static string CompanyPlainText(string markdown)
    {
        var parts = markdown.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => line.TrimStart('#', '>', '-', '*', '+', ' ').Replace("**", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal))
            .Where(static line => line.Length > 0);
        var text = string.Join(" ", parts);
        return text.Length <= 400 ? text : text[..400];
    }

    /// <summary>What the list shows: it is rebuilt only when summaries were added or the day changed.</summary>
    private string CompanyDatabaseSignature()
    {
        var entries = Items(_companyState, "process");
        return string.Create(CultureInfo.InvariantCulture, $"{entries.Length}|{(entries.Length == 0 ? "" : S(entries[0], "id"))}|{DateTime.Now.Date:yyyyMMdd}");
    }

    // ---- Einstellungen ----

    /// <summary>
    /// Name and general goal over the full width, each in a field with the look of the chat composer, and below
    /// them the fixed facts of the mode as tiles.
    /// </summary>
    private void RenderCompanySettings()
    {
        var header = CompanyPageHeader(NativeText.Select("Einstellungen", "Settings"),
            NativeText.Select("Name und allgemeines Ziel lassen sich jederzeit ändern, auch während eines AI-Laufs.",
                "Name and general goal can be changed at any time, also during an AI run."), back: null);
        _companySettingsStatus = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Foreground = NativeThemeBrushes.MutedText };
        _companySettingsSave = new Button { Content = NativeText.Get("Speichern"), Style = (Style)Application.Current.Resources["MissumPrimaryButtonStyle"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_companySettingsSave, "CompanySettingsSave");
        _companySettingsSave.Click += async (_, _) => await SaveCompanySettingsAsync();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 6, 2, 0) };
        actions.Children.Add(_companySettingsStatus);
        actions.Children.Add(_companySettingsSave);
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(actions, 2);
        header.Children.Add(actions);
        _companyContent.Children.Add(header);

        var nameLabel = NativeText.Select("Name des Unternehmens", "Company name");
        _companyNameBox = CompanyPromptBox(nameLabel, S(_companyState, "name"), 120, multiline: false);
        _companyContent.Children.Add(CompanyField(nameLabel, hint: null, _companyNameBox, footer: null));

        var goalLabel = NativeText.Select("Allgemeines Ziel des Unternehmens", "General goal of the company");
        _companyGoalBox = CompanyPromptBox(goalLabel, S(_companyState, "goal"), 4000, multiline: true);
        _companyGoalBox.PlaceholderText = NativeText.Select("Wofür steht das Unternehmen, was soll es aufbauen?", "What does the company stand for, what should it build?");
        _companySettingsCount = new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 12, 2),
            Foreground = NativeThemeBrushes.MutedText };
        _companyContent.Children.Add(CompanyField(goalLabel,
            NativeText.Select("Die lokale AI richtet ihre eigenen Ziele danach aus. Absätze, Zeilenumbrüche und Listen bleiben so erhalten, wie du sie schreibst.",
                "The local AI aligns its own goals with it. Paragraphs, line breaks and lists stay as you write them."),
            _companyGoalBox, _companySettingsCount));
        AppendCompanyProjectSettings();

        // What the boxes hold right after filling is the saved state, whatever the text box did to the line endings.
        _companySettingsBaseline = (_companyNameBox.Text.Trim(), CompanyBoxText(_companyGoalBox));
        _companyNameBox.TextChanged += (_, _) => UpdateCompanySettingsState();
        _companyGoalBox.TextChanged += (_, _) => UpdateCompanySettingsState();
        UpdateCompanySettingsState();

        var folder = S(_companyState, "workspacePath");
        var folderPanel = new StackPanel { Spacing = 8 };
        folderPanel.Children.Add(new TextBlock { Text = folder, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            Foreground = NativeThemeBrushes.MutedText });
        var openFolder = new Button { Content = NativeText.Select("Ordner öffnen", "Open folder") };
        openFolder.Click += async (_, _) => await OpenProjectFolderAsync(folder);
        folderPanel.Children.Add(openFolder);
        var tiles = new List<(FrameworkElement Tile, int Width)>
        {
            (CompanyTile(NativeText.Select("Projektordner", "Project folder"), folderPanel), 2),
            (CompanyTextTile(NativeText.Select("Berechtigung", "Permission"),
                NativeText.Select("Das Unternehmen liest, plant und beauftragt seine Projekte ohne Rückfrage. Befehle laufen dort wie in den anderen Modi; Missum selbst bleibt gesperrt (Anweisung und Pfadprüfung).",
                    "The company reads, plans and gives its projects orders without asking. Commands run there as in the other modes; Missum itself stays locked (instruction and path check).")), 1),
            (S(_companyState, "siteUrl") is { Length: > 0 } url
                ? CompanyLinkTile("Lokale Webseite", url, "Im Browser öffnen", url)
                : CompanyTextTile(NativeText.Select("Lokale Webseite", "Local website"),
                    NativeText.Select("Wird nur auf diesem Rechner gehostet. Noch nicht gestartet.", "Hosted on this computer only. Not started yet.")), 1),
        };
        var grid = CompanyTileGrid(tiles, CompanyColumns(_companyTileWidth <= 0 ? 1000 : _companyTileWidth));
        grid.Margin = new Thickness(0, 8, 0, 0);
        _companyContent.Children.Add(grid);
    }

    /// <summary>The text of a box as it is stored: the text box separates lines with a carriage return, the database with a line feed.</summary>
    private static string CompanyBoxText(TextBox box) =>
        box.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();

    private bool CompanySettingsDirty => _companyNameBox is { } name && _companyGoalBox is { } goal
        && (name.Text.Trim(), CompanyBoxText(goal)) != _companySettingsBaseline;

    /// <summary>Save button, note beside it and the character count follow what is typed.</summary>
    private void UpdateCompanySettingsState()
    {
        if (_companyNameBox is not { } name || _companyGoalBox is not { } goal) return;
        if (_companySettingsCount is { } count)
            count.Text = string.Create(CultureInfo.InvariantCulture, $"{goal.Text.Length} / {goal.MaxLength}");
        var dirty = CompanySettingsDirty;
        if (dirty) _companySettingsNote = "";
        if (_companySettingsSave is { } save) save.IsEnabled = dirty && name.Text.Trim().Length > 0;
        if (_companySettingsStatus is { } status) status.Text = dirty ? NativeText.Select("Nicht gespeichert", "Not saved") : _companySettingsNote;
    }

    /// <summary>
    /// A text box without chrome of its own for <see cref="CompanyField"/>: size, padding and transparent
    /// background of the chat composer's text box.
    /// </summary>
    private static TextBox CompanyPromptBox(string name, string text, int maxLength, bool multiline)
    {
        var box = new TextBox
        {
            // AcceptsReturn first: a one-line box cuts the text it is given at the first line break.
            AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Text = text, MaxLength = maxLength, FontSize = 16, MinHeight = multiline ? 168 : 48, MaxHeight = multiline ? 480 : 48,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
            // One line sits in the middle of its field; several lines start at the top, as in the composer.
            Padding = multiline ? new Thickness(12, 6, 12, 6) : new Thickness(12, 13, 12, 13),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackgroundDisabled",
            "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused", "TextControlBorderBrushDisabled" })
            box.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        if (multiline) ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, name);
        return box;
    }

    /// <summary>
    /// A labelled input in the look of the chat composer: the same rounded surface, input background and rim
    /// (glass under Liquid Glass), and the accent rim while its text has the focus.
    /// </summary>
    private static StackPanel CompanyField(string label, string? hint, TextBox box, FrameworkElement? footer)
    {
        var glass = App.Current.IsLiquidGlassEnabled;
        var rest = glass && GlassResource("MissumGlassAccentRimBrush") is { } rim ? rim : ThemeBrush("MissumStrokeBrush", 0x3D);
        var content = new StackPanel { Spacing = 4 };
        content.Children.Add(box);
        if (footer is not null) content.Children.Add(footer);
        var surface = new Border
        {
            Child = content, CornerRadius = new CornerRadius(26), BorderBrush = rest, BorderThickness = new Thickness(glass ? 1.5 : 1),
            Padding = box.AcceptsReturn ? new Thickness(12, 10, 10, 9) : new Thickness(12, 4, 10, 4),
            Background = glass && GlassResource("MissumGlassInputBrush") is { } input ? input : ThemeBrush("MissumInputBrush", 0x2C),
        };
        box.GotFocus += (_, _) => surface.BorderBrush = ThemeBrush("MissumAccentBrush", 0xB0);
        box.LostFocus += (_, _) => surface.BorderBrush = rest;
        // A click on the rim or beside the text focuses the text, as in the composer.
        surface.Tapped += (_, _) => box.Focus(FocusState.Pointer);

        var field = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        var heading = new StackPanel { Spacing = 2, Margin = new Thickness(4, 0, 4, 0) };
        heading.Children.Add(new TextBlock { Text = label, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = NativeThemeBrushes.Text });
        if (hint is not null)
            heading.Children.Add(new TextBlock { Text = hint, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText });
        field.Children.Add(heading);
        field.Children.Add(surface);
        return field;
    }

    private async Task<bool> SaveCompanySettingsAsync()
    {
        if (_companyWorkspace is not { } workspace || _companyNameBox is not { } nameBox || _companyGoalBox is not { } goalBox) return false;
        var name = nameBox.Text.Trim();
        var goal = CompanyBoxText(goalBox);
        if (name.Length == 0) { ShowError("Das Unternehmen braucht einen Namen."); return false; }
        var baseline = _companySettingsBaseline;
        try
        {
            var changed = name != S(_companyState, "name") || goal != S(_companyState, "goal");
            // Saved is what the boxes hold now: the refresh that follows the save may rebuild the page.
            _companySettingsBaseline = (name, goal);
            await Companies.UpdateSettingsAsync(workspace, name, goal, _lifetime.Token);
            // A running run learns about the change at once; later runs read it from their context block.
            var steered = changed && _running && !_disposed;
            if (steered)
                await CommandAsync("chat.steer", new
                {
                    sessionId = _session, inputId = Guid.NewGuid().ToString("N"), attachmentIds = Array.Empty<Guid>(),
                    prompt = $"Die Einstellungen des Unternehmens wurden geändert. Name: {name}. Allgemeines Ziel:{(goal.Length == 0 ? " (keines)" : goal.Contains('\n', StringComparison.Ordinal) ? "\n" + goal + "\n" : " " + goal + ".")} Richte deine Arbeit ab jetzt danach aus.",
                });
            _companySettingsNote = NativeText.Get(steered ? "Gespeichert und an den laufenden AI-Lauf übergeben." : "Gespeichert.");
            UpdateCompanySettingsState();
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { _companySettingsBaseline = baseline; return false; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _companySettingsBaseline = baseline;
            UpdateCompanySettingsState();
            ShowError(exception.Message);
            return false;
        }
    }

    /// <summary>Setup of a new company folder: name and general goal. False when the user cancels.</summary>
    private async Task<bool> SetUpCompanyAsync(string folder)
    {
        var existing = await Companies.FindAsync(folder, _lifetime.Token);
        var name = new TextBox { Header = NativeText.Get("Name des Unternehmens"), Text = existing?.Name ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), MaxLength = 120 };
        var goal = new TextBox { Header = NativeText.Get("Allgemeines Ziel des Unternehmens"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Text = existing?.Goal ?? "", MaxLength = 4000, MinHeight = 120,
            PlaceholderText = NativeText.Get("Wofür steht das Unternehmen, was soll es aufbauen?") };
        var content = new StackPanel { Spacing = 12, MinWidth = 420 };
        content.Children.Add(new TextBlock { Text = folder, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = NativeThemeBrushes.MutedText });
        content.Children.Add(name);
        content.Children.Add(goal);
        // The user's projects of the three modes: the ticked ones are released for the company on „Anlegen“.
        var choices = await Task.Run(() => Companies.ListProjectChoicesAsync(folder, _lifetime.Token));
        var (projects, selected) = CompanyProjectPicker(choices);
        content.Children.Add(projects);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = NativeText.Get("Unternehmen einrichten"),
            Content = content,
            PrimaryButtonText = NativeText.Get("Anlegen"),
            CloseButtonText = NativeText.Get("Abbrechen"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = name.Text.Trim().Length > 0,
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = name.Text.Trim().Length > 0;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        await Companies.UpdateSettingsAsync(folder, name.Text, goal.Text, _lifetime.Token);
        if (selected() is { Count: > 0 } released)
        {
            try { await Task.Run(() => Companies.SaveProjectChoicesAsync(folder, released, _lifetime.Token)); }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException)) { ShowError(exception.Message); }
        }
        return true;
    }
}
