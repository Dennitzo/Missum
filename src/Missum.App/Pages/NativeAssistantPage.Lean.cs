using Missum.App.Controls;
using Missum.Core.Research;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Missum.App.Pages;

/// <summary>
/// Fixed "Lean" tab of Claude Science: the project's Lean proofs as an interactive spider web. Missum rebuilds
/// the web whenever a proof, a Lean receipt or the publication changes while the tab is open.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private Guid? _activeLeanSession;
    private Button? _leanTabButton;
    private LeanNetView? _leanView;
    private readonly ContentControl _leanHost = new() { Visibility = Visibility.Collapsed, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private DispatcherTimer? _leanRefreshTimer;
    private FileSystemWatcher? _leanWatcher;
    private string? _leanRoot, _leanSignature;
    private bool _leanBuilding, _leanBuildAgain, _leanThemeAttached;
    // Files read of the web that is still growing, for the sidebar.
    private (int Done, int Total) _leanProgress;

    private void RenderLeanTab(int index)
    {
        if (_mode != "claudescience" || _session == Guid.Empty)
        {
            if (_leanTabButton is not null) SessionTabsPanel.Children.Remove(_leanTabButton);
            return;
        }
        if (_leanTabButton is null)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(CreateTabIcon(""));
            content.Children.Add(new TextBlock { Text = "Lean", FontSize = 13 });
            _leanTabButton = TabButton();
            _leanTabButton.Content = content;
            _leanTabButton.Height = 32;
            _leanTabButton.Padding = new Thickness(10, 0, 10, 0);
            _leanTabButton.Click += (_, _) =>
            {
                var owner = _session;
                // WebView2 changes run after the pointer's routed event has unwound.
                DispatcherQueue.TryEnqueue(() => RunUiCallback("Lean.TabSelection", () => { if (owner == _session) OpenLeanView(); }));
            };
            AutomationProperties.SetName(_leanTabButton, NativeText.Get("Lean-Beweisnetz dieses Projekts öffnen"));
            ToolTipService.SetToolTip(_leanTabButton, NativeText.Get("Lean-Beweise als interaktives Netz · aktualisiert sich automatisch"));
        }
        var active = _activeLeanSession == _session && _activeReviewRunId is null;
        ApplyTabAppearance(_leanTabButton, active);
        SetTabEnabled(_leanTabButton, !_sessionTabNavigationBusy);
        SetTabHelp(_leanTabButton, active ? "Aktives Lean-Beweisnetz" : "Lean-Beweisnetz des Projekts");
        PositionTab(_leanTabButton, index);
    }

    private void OpenLeanView()
    {
        if (_disposed || _mode != "claudescience") return;
        ShowChatView();
        BodyGrid.Visibility = Visibility.Collapsed;
        _activeLeanSession = _session;
        if (_leanHost.Parent is null)
        {
            var parent = (Panel)ResearchHost.Parent;
            parent.Children.Add(_leanHost);
            Grid.SetRow(_leanHost, Grid.GetRow(ResearchHost));
            Grid.SetColumn(_leanHost, Grid.GetColumn(ResearchHost));
        }
        if (_leanView is null)
        {
            _leanView = new LeanNetView();
            _leanView.SelectionChanged += id => RunUiCallback("Lean.Selection", () => OnLeanSelectionChanged(id));
        }
        EnsureLeanPanel();
        if (!ReferenceEquals(_leanHost.Content, _leanView)) _leanHost.Content = _leanView;
        _leanHost.Visibility = Visibility.Visible;
        // The web fills the main area; heading, search, legend and proof details are in the right sidebar.
        UpdateResponsiveLayout();
        AttachLeanTheme();
        _ = _leanView.EnsureAsync(LeanPalette());
        WatchLeanProject(LeanWorkspace());
        _leanSignature = null;
        _ = RefreshLeanNetAsync();
        _leanRefreshTimer ??= CreateLeanRefreshTimer();
        _leanRefreshTimer.Start();
        RenderSessionTabs();
    }

    private void HideLeanView()
    {
        var wasActive = _activeLeanSession is not null;
        _activeLeanSession = null;
        _leanHost.Visibility = Visibility.Collapsed;
        _leanRefreshTimer?.Stop();
        if (_leanWatcher is not null) _leanWatcher.EnableRaisingEvents = false;
        if (wasActive) UpdateResponsiveLayout();
    }

    private DispatcherTimer CreateLeanRefreshTimer()
    {
        // The watcher reacts at once; the timer catches changes a watcher can miss (network drives, bursts).
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) => { if (_activeLeanSession == _session) _ = RefreshLeanNetAsync(); };
        return timer;
    }

    private void WatchLeanProject(string workspace)
    {
        var root = string.IsNullOrWhiteSpace(workspace) ? null : Path.GetFullPath(workspace);
        if (root == _leanRoot && _leanWatcher is not null) { _leanWatcher.EnableRaisingEvents = Directory.Exists(_leanWatcher.Path); return; }
        _leanWatcher?.Dispose();
        _leanWatcher = null;
        _leanRoot = root;
        if (root is null || !Directory.Exists(root)) return;
        try
        {
            // Watch the whole project: work/lean may appear later, and Publikation.md lives at the root.
            var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            FileSystemEventHandler changed = (_, args) =>
            {
                var path = args.FullPath;
                if (!path.EndsWith(".lean", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    && !path.EndsWith("Publikation.md", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(path)) return;
                if (path.Contains(Path.DirectorySeparatorChar + ".lake" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
                DispatcherQueue.TryEnqueue(() => { if (!_disposed && _activeLeanSession == _session) _ = RefreshLeanNetAsync(); });
            };
            watcher.Changed += changed; watcher.Created += changed; watcher.Deleted += changed;
            watcher.Renamed += (sender, args) => changed(sender, args);
            watcher.EnableRaisingEvents = true;
            _leanWatcher = watcher;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException) { _leanWatcher = null; }
    }

    private async Task RefreshLeanNetAsync()
    {
        if (_disposed || _activeLeanSession != _session || _leanView is null) return;
        if (_leanBuilding) { _leanBuildAgain = true; return; }
        var workspace = LeanWorkspace();
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            // Sent once: an empty web does not need to be redrawn on every timer tick.
            if (_leanSignature != "")
            {
                _leanSignature = "";
                _leanSnapshot = new LeanNetSnapshot("", [], [], [], [], 0, DateTimeOffset.UtcNow, "");
                _leanView.SetNet(_leanSnapshot.ToPayload(), workspace);
                RenderLeanOverview();
            }
            return;
        }
        // A project folder created after the tab opened gets its watcher now.
        if (_leanRoot != Path.GetFullPath(workspace) || _leanWatcher is null) WatchLeanProject(workspace);
        _leanBuilding = true;
        try
        {
            var owner = _session;
            var view = _leanView;
            // The first web of the tab is shown while it is read, like "Netz spinnen": the proofs as they are found,
            // then their colours as the receipts arrive. A later update of a web that is shown is drawn when complete,
            // so the web does not shrink and grow again with every change of a file.
            var growing = !view.HasNet || _leanSnapshot is { Loading: true };
            Action<int, int>? progress = growing ? (done, total) => DispatcherQueue.TryEnqueue(() => { _leanProgress = (done, total); view.SetLoading(done, total); }) : null;
            Action<LeanNetSnapshot>? partial = growing ? snapshot =>
            {
                if (!snapshot.Loading) return;
                var payload = snapshot.ToPayload();
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_disposed || owner != _session || _activeLeanSession != owner || !ReferenceEquals(view, _leanView)) return;
                    _leanSnapshot = snapshot;
                    view.SetNet(payload, workspace);
                    RenderLeanOverview();
                });
            } : null;
            var result = await Task.Run(() =>
            {
                var signature = LeanProofNet.Signature(workspace);
                if (signature == _leanSignature) return ((string Signature, LeanNetSnapshot Snapshot, LeanNetPayload Net)?)null;
                var snapshot = LeanProofNet.Build(workspace, progress, partial);
                return (signature, snapshot, snapshot.ToPayload());
            });
            if (_disposed || owner != _session || _activeLeanSession != owner || result is not { } built) return;
            _leanSignature = built.Signature;
            _leanSnapshot = built.Snapshot;
            _leanView.SetNet(built.Net, workspace);
            RenderLeanOverview();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine("Lean net: " + exception.Message);
        }
        finally
        {
            _leanBuilding = false;
            if (_leanBuildAgain) { _leanBuildAgain = false; _ = RefreshLeanNetAsync(); }
        }
    }


    private static LeanNetPalette LeanPalette()
    {
        var background = ThemeBrush("MissumWindowBrush", 32).Color;
        background.A = 255;
        var accent = ThemeBrush("MissumAccentBrush", 170).Color;
        var text = ThemeBrush("MissumTextBrush", 242).Color;
        var muted = ThemeBrush("MissumMutedTextBrush", 160).Color;
        var dark = (background.R * 299 + background.G * 587 + background.B * 114) / 1000 < 128;
        static string Css(Windows.UI.Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        static Windows.UI.Color Mix(Windows.UI.Color from, Windows.UI.Color to, double amount) => Windows.UI.Color.FromArgb(255,
            (byte)(from.R + (to.R - from.R) * amount), (byte)(from.G + (to.G - from.G) * amount), (byte)(from.B + (to.B - from.B) * amount));
        var panel = Mix(background, text, dark ? 0.07 : 0.03);
        // Verified uses the accent unless it would blur into the warning colors, grey or the background.
        var status = LeanNetColors.Choose(accent.R, accent.G, accent.B, background.R, background.G, background.B, dark);
        return new LeanNetPalette(Css(background), Css(accent), Css(text), Css(Mix(muted, background, 0.1)),
            $"rgba({panel.R},{panel.G},{panel.B},.80)", $"rgba({text.R},{text.G},{text.B},.10)", $"rgba({text.R},{text.G},{text.B},.12)",
            dark, NativeText.IsEnglish, status.Verified, status.Open, status.Failed);
    }

    private void AttachLeanTheme()
    {
        if (_leanThemeAttached) return;
        _leanThemeAttached = true;
        App.Current.ThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || _leanView is null) return;
            _leanView.SetPalette(LeanPalette());
            RenderLeanFilters(); RenderLeanLegend(); RenderLeanOverview();
        });
    }

    private void DisposeLeanView()
    {
        _leanRefreshTimer?.Stop();
        _leanWatcher?.Dispose();
        _leanWatcher = null;
    }
}
