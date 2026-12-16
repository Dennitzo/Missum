using Missum.App.Controls;
using Missum.Core.Research;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Missum.App.Pages;

/// <summary>
/// The right sidebar on the "Lean" tab. Everything that used to float over the web lives here: the heading with
/// the status counts, the search with its hits, the filter, the legend, and the details of a selected proof with a
/// way back. The web itself keeps the whole main area and shows nothing but the hover tip.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private const int LeanSearchHits = 40, LeanShownTheorems = 20, LeanShownLinks = 40;
    private ContentControl? _leanPanel;
    private bool _leanPanelRequested = true;
    private LeanNetSnapshot? _leanSnapshot;
    private string? _leanSelected;
    private string _leanQuery = "", _leanFilter = "all";
    private ScrollViewer? _leanOverview, _leanDetail;
    private TextBlock? _leanHeading, _leanSummary;
    private Grid? _leanStatus;
    private StackPanel? _leanHits, _leanFilters, _leanLegend, _leanDetailBody;
    private TextBox? _leanSearch;

    private bool LeanViewActive => _activeLeanSession is { } lean && lean == _session;

    private static FontFamily LeanMono { get; } = new("Cascadia Mono, Consolas");

    private void EnsureLeanPanel()
    {
        if (_leanPanel is not null) return;
        _leanPanel = new ContentControl { Visibility = Visibility.Collapsed, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, IsTabStop = false };
        AutomationProperties.SetName(_leanPanel, NativeText.Get("Lean-Beweisnetz: Übersicht und Details"));
        ((Panel)MeetingChatHost.Parent).Children.Add(_leanPanel);

        _leanHeading = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("MissumTextBrush", 242) };
        _leanSummary = LeanText("", muted: true);
        _leanStatus = new Grid { ColumnSpacing = 8, RowSpacing = 2, Margin = new Thickness(0, 6, 0, 0) };
        _leanStatus.ColumnDefinitions.Add(new ColumnDefinition()); _leanStatus.ColumnDefinitions.Add(new ColumnDefinition());
        _leanSearch = new TextBox { PlaceholderText = NativeText.Get("Beweis suchen …"), FontSize = 12, MinHeight = 30, Margin = new Thickness(0, 12, 0, 0), IsSpellCheckEnabled = false };
        AutomationProperties.SetName(_leanSearch, NativeText.Get("Beweis suchen"));
        _leanSearch.TextChanged += (_, _) => RunUiCallback("Lean.Search", () =>
        {
            _leanQuery = _leanSearch.Text.Trim();
            _leanView?.SetQuery(_leanQuery);
            RenderLeanHits();
        });
        _leanHits = new StackPanel { Spacing = 0 };
        _leanFilters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 8, 0, 0) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        actions.Children.Add(LeanButton(NativeText.Get("Netz spinnen"), () => _leanView?.Spin()));
        actions.Children.Add(LeanButton(NativeText.Get("Zurücksetzen"), ResetLeanPanel));
        _leanLegend = new StackPanel { Spacing = 3 };
        var overview = new StackPanel { Spacing = 0 };
        foreach (var part in new UIElement[] { _leanHeading, _leanSummary, _leanStatus, _leanSearch, _leanHits, _leanFilters, actions,
            LeanSection(NativeText.Get("Legende")), _leanLegend,
            LeanText(NativeText.Get("Zeigen: Name · Klick: Details · „Kap.“: Kapitel zeigen"), muted: true, top: 12) }) overview.Children.Add(part);
        _leanOverview = LeanScroll(overview);
        _leanDetailBody = new StackPanel { Spacing = 0 };
        _leanDetail = LeanScroll(_leanDetailBody);
        _leanDetail.Visibility = Visibility.Collapsed;
        var layers = new Grid();
        layers.Children.Add(_leanOverview); layers.Children.Add(_leanDetail);
        _leanPanel.Content = layers;
        RenderLeanFilters();
        RenderLeanLegend();
        RenderLeanOverview();
    }

    private static ScrollViewer LeanScroll(UIElement content) => new()
    {
        Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0),
    };

    private static TextBlock LeanText(string text, bool muted = false, double size = 12, double top = 0, bool mono = false)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0), IsTextSelectionEnabled = true,
            Foreground = muted ? ThemeBrush("MissumMutedTextBrush", 160) : ThemeBrush("MissumTextBrush", 242),
        };
        if (mono) block.FontFamily = LeanMono;
        return block;
    }

    private static TextBlock LeanSection(string title) => new()
    {
        Text = title.ToUpperInvariant(), FontSize = 10.5, CharacterSpacing = 60, FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 14, 0, 5), Foreground = ThemeBrush("MissumMutedTextBrush", 160),
    };

    private Button LeanButton(string text, Action action, bool active = false)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = text, FontSize = 12 }, Padding = new Thickness(9, 3, 9, 4), MinHeight = 26, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(0),
        };
        if (active) { button.Background = ThemeBrush("MissumAccentBrush", 170); button.Foreground = ThemeBrush("MissumOnAccentBrush", 255); }
        button.Click += (_, _) => RunUiCallback("Lean.Panel", action);
        return button;
    }

    /// <summary>A row that selects a proof: status mark and title, as in the web.</summary>
    private Button LeanProofRow(string id, string title, LeanNetStatus status, bool root)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(LeanMark(status, root));
        var label = new TextBlock { Text = title, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = ThemeBrush("MissumTextBrush", 242) };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        var button = new Button
        {
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(4, 3, 4, 3), MinHeight = 24, CornerRadius = new CornerRadius(5),
        };
        ToolTipService.SetToolTip(button, title);
        button.Click += (_, _) => RunUiCallback("Lean.SelectProof", () => _leanView?.Select(id));
        return button;
    }

    private static SolidColorBrush LeanStatusBrush(LeanNetStatus status, bool root)
    {
        // The palette of the web, so a mark here has exactly the color of its proofs there.
        var palette = LeanPalette();
        if (root) return LeanCssBrush(palette.Text);
        return status switch
        {
            LeanNetStatus.Verified or LeanNetStatus.Stale => LeanCssBrush(palette.Verified),
            LeanNetStatus.Open or LeanNetStatus.Missing => LeanCssBrush(palette.Open),
            LeanNetStatus.Failed => LeanCssBrush(palette.Failed),
            _ => LeanCssBrush(palette.Muted),
        };
    }

    private static SolidColorBrush LeanCssBrush(string css) => css.Length == 7 && css[0] == '#'
        ? new(Windows.UI.Color.FromArgb(255, Convert.ToByte(css[1..3], 16), Convert.ToByte(css[3..5], 16), Convert.ToByte(css[5..7], 16)))
        : new(Microsoft.UI.Colors.Gray);

    /// <summary>The same marks as in the web: a dot, a ring for changed proofs, a dashed ring for a gap.</summary>
    private static Ellipse LeanMark(LeanNetStatus status, bool root)
    {
        var color = LeanStatusBrush(status, root);
        var mark = new Ellipse { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center };
        if (status == LeanNetStatus.Missing) { mark.Stroke = color; mark.StrokeThickness = 1.3; mark.StrokeDashArray = [1.6, 1.4]; }
        else if (status == LeanNetStatus.Stale && !root) { mark.Stroke = color; mark.StrokeThickness = 1.5; mark.Fill = new SolidColorBrush(color.Color) { Opacity = 0.25 }; }
        else mark.Fill = color;
        return mark;
    }

    private static string LeanStatusName(LeanNetStatus status) => NativeText.Get(status switch
    {
        LeanNetStatus.Verified => "Geprüft", LeanNetStatus.Stale => "Geändert", LeanNetStatus.Open => "Offen",
        LeanNetStatus.Failed => "Gescheitert", LeanNetStatus.Missing => "Lücke", _ => "Ungeprüft",
    });

    private void RenderLeanFilters()
    {
        if (_leanFilters is null) return;
        _leanFilters.Children.Clear();
        foreach (var (value, label) in new[] { ("all", "Alle"), ("gaps", "Lücken"), ("verified", "Geprüft") })
            _leanFilters.Children.Add(LeanButton(NativeText.Get(label), () =>
            {
                _leanFilter = value;
                _leanView?.SetFilter(value);
                RenderLeanFilters();
            }, active: _leanFilter == value));
    }

    private void ResetLeanPanel()
    {
        _leanFilter = "all";
        // Clearing the box reports the empty search itself.
        if (_leanSearch is { Text.Length: > 0 }) _leanSearch.Text = "";
        _leanQuery = "";
        _leanView?.ResetView();
        RenderLeanFilters();
        RenderLeanHits();
    }

    private void RenderLeanLegend()
    {
        if (_leanLegend is null) return;
        _leanLegend.Children.Clear();
        var palette = LeanPalette();
        var text = ThemeBrush("MissumTextBrush", 242);
        var thread = LeanCssBrush(palette.Verified);
        thread = new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)((thread.Color.R * 45 + text.Color.R * 55) / 100),
            (byte)((thread.Color.G * 45 + text.Color.G * 55) / 100), (byte)((thread.Color.B * 45 + text.Color.B * 55) / 100)));
        void Row(FrameworkElement mark, string label)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) }); row.ColumnDefinitions.Add(new ColumnDefinition());
            mark.HorizontalAlignment = HorizontalAlignment.Center;
            row.Children.Add(mark);
            var name = LeanText(NativeText.Get(label), muted: true, size: 11.5);
            name.IsTextSelectionEnabled = false;
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            _leanLegend.Children.Add(row);
        }
        static Line Thread(Brush brush, double thickness, bool dashed, double opacity) => new()
        {
            X2 = 22, Stroke = brush, StrokeThickness = thickness, Opacity = opacity, VerticalAlignment = VerticalAlignment.Center,
            StrokeDashArray = dashed ? [3, 2.5] : null,
        };
        Row(LeanMark(LeanNetStatus.Unchecked, root: true), "Basis (Zentrum)");
        Row(LeanMark(LeanNetStatus.Verified, false), "Kernel geprüft");
        Row(LeanMark(LeanNetStatus.Stale, false), "Geändert – erneut prüfen");
        Row(LeanMark(LeanNetStatus.Unchecked, false), "Ungeprüft");
        Row(LeanMark(LeanNetStatus.Open, false), "Offen (sorry/axiom)");
        Row(LeanMark(LeanNetStatus.Failed, false), "Prüfung gescheitert");
        Row(LeanMark(LeanNetStatus.Missing, false), "Lücke (Datei fehlt)");
        Row(Thread(thread, 1.6, false, 0.8), "Baut auf");
        Row(Thread(LeanCssBrush(palette.Open), 1.6, true, 0.9), "Baut auf Offenem");
        Row(Thread(text, 1.2, true, 0.45), "Fernverbindung");
    }

    /// <summary>Heading, counts and search hits for the web that is shown; the selected proof keeps its details.</summary>
    private void RenderLeanOverview()
    {
        if (_leanPanel is null || _leanHeading is null || _leanSummary is null || _leanStatus is null) return;
        var net = _leanSnapshot;
        _leanHeading.Text = NativeText.Get("Lean-Beweisnetz") + (net is { ProjectName.Length: > 0 } ? " · " + net.ProjectName : "");
        var proofs = net?.Nodes.Where(node => node.Status != LeanNetStatus.Missing).ToArray() ?? [];
        _leanSummary.Text = net is null ? NativeText.Get("Lean-Beweise werden gelesen …")
            : proofs.Length == 0 ? NativeText.Get("Noch keine Lean-Beweise.")
            : $"{proofs.Length} {NativeText.Get("Beweisdateien")} · {net.Branches.Count} {NativeText.Get("Äste")} · {net.Rings.Count} {NativeText.Get("Ringe")}"
                + (net.Drafts > 0 ? $" · {net.Drafts} {NativeText.Get("alte Entwürfe")}" : "")
                + (net.Loading ? " · " + NativeText.Get("wird gelesen") + (_leanProgress.Total > 0 ? $" {_leanProgress.Done} / {_leanProgress.Total}" : " …") : "");
        _leanStatus.Children.Clear();
        _leanStatus.RowDefinitions.Clear();
        var index = 0;
        foreach (var status in new[] { LeanNetStatus.Verified, LeanNetStatus.Stale, LeanNetStatus.Unchecked, LeanNetStatus.Open, LeanNetStatus.Failed, LeanNetStatus.Missing })
        {
            var count = net?.Nodes.Count(node => node.Status == status) ?? 0;
            if (count == 0) continue;
            if (index % 2 == 0) _leanStatus.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            item.Children.Add(LeanMark(status, false));
            item.Children.Add(new TextBlock { Text = $"{count} {LeanStatusName(status)}", FontSize = 12, Foreground = ThemeBrush("MissumTextBrush", 242) });
            Grid.SetRow(item, index / 2); Grid.SetColumn(item, index % 2);
            _leanStatus.Children.Add(item);
            index++;
        }
        RenderLeanHits();
        var selected = _leanSelected is { } id ? net?.Nodes.FirstOrDefault(node => node.Id == id) : null;
        if (selected is null) { _leanSelected = null; ShowLeanDetail(false); }
        else RenderLeanDetail(selected);
    }

    private void RenderLeanHits()
    {
        if (_leanHits is null) return;
        _leanHits.Children.Clear();
        if (_leanQuery.Length == 0 || _leanSnapshot is not { } net) return;
        // The same rule as the web: title, path, statement and theorem names.
        var hits = net.Nodes.Where(node => string.Join(' ', [node.Title, node.Id, node.Statement, .. node.Theorems.Select(theorem => theorem.Name)])
            .Contains(_leanQuery, StringComparison.OrdinalIgnoreCase)).ToArray();
        _leanHits.Children.Add(LeanText(hits.Length == 0 ? NativeText.Get("Kein Beweis gefunden.")
            : hits.Length == 1 ? NativeText.Get("1 Treffer") : $"{hits.Length} {NativeText.Get("Treffer")}", muted: true, size: 11.5, top: 6));
        foreach (var node in hits.Take(LeanSearchHits)) _leanHits.Children.Add(LeanProofRow(node.Id, node.Title, node.Status, node.Root));
        if (hits.Length > LeanSearchHits) _leanHits.Children.Add(LeanText($"… {hits.Length - LeanSearchHits} {NativeText.Get("weitere – Suche verfeinern")}", muted: true, size: 11.5, top: 2));
    }

    private void ShowLeanDetail(bool detail)
    {
        if (_leanOverview is null || _leanDetail is null) return;
        _leanOverview.Visibility = detail ? Visibility.Collapsed : Visibility.Visible;
        _leanDetail.Visibility = detail ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The web reports what is selected: a click on a proof, on the background, or a link followed here.</summary>
    private void OnLeanSelectionChanged(string? id)
    {
        var node = id is null ? null : _leanSnapshot?.Nodes.FirstOrDefault(candidate => candidate.Id == id);
        _leanSelected = node?.Id;
        if (node is null) { ShowLeanDetail(false); return; }
        RenderLeanDetail(node);
        _leanDetail?.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void RenderLeanDetail(LeanNetNode node)
    {
        if (_leanDetailBody is null || _leanSnapshot is not { } net) return;
        var body = _leanDetailBody;
        body.Children.Clear();
        var back = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { new FontIcon { Glyph = "\uE72B", FontSize = 11 }, new TextBlock { Text = NativeText.Get("Übersicht"), FontSize = 12 } },
            },
            Padding = new Thickness(8, 3, 10, 4), MinHeight = 26, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(0), Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetName(back, NativeText.Get("Zurück zur Übersicht"));
        back.Click += (_, _) => RunUiCallback("Lean.Back", () => { _leanSelected = null; ShowLeanDetail(false); _leanView?.Deselect(); });
        body.Children.Add(back);
        body.Children.Add(new TextBlock { Text = node.Title, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = ThemeBrush("MissumTextBrush", 242) });
        var where = node.Root ? NativeText.Get("Basis · Zentrum des Netzes")
            : (net.Branches.FirstOrDefault(branch => branch.Id == node.Branch)?.Title ?? LeanProofNet.Humanize(node.Branch)) + (node.Twig is { } twig ? " › " + LeanProofNet.Humanize(twig) : "");
        var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        state.Children.Add(LeanMark(node.Status, false));
        state.Children.Add(new TextBlock { Text = LeanStatusName(node.Status) + " · " + where, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = ThemeBrush("MissumTextBrush", 242) });
        body.Children.Add(state);
        if (node.StatusDetail.Length > 0) body.Children.Add(LeanText(node.StatusDetail, muted: true, top: 4));
        if (node.Status != LeanNetStatus.Missing)
        {
            body.Children.Add(LeanText(node.Path, muted: true, size: 11, top: 8, mono: true));
            var files = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
            files.Children.Add(LeanButton(NativeText.Get("Datei öffnen"), () => _leanView?.OpenProjectFile(node.Path, reveal: false)));
            files.Children.Add(LeanButton(NativeText.Get("Im Ordner zeigen"), () => _leanView?.OpenProjectFile(node.Path, reveal: true)));
            body.Children.Add(files);
        }
        if (node.Statement.Length > 0) { body.Children.Add(LeanSection(NativeText.Get("Aussage"))); body.Children.Add(LeanText(node.Statement, size: 12.5)); }
        if (node.Problems.Count > 0)
        {
            body.Children.Add(LeanSection(NativeText.Get("Hinweise")));
            foreach (var problem in node.Problems) body.Children.Add(LeanText(problem, top: 2));
        }
        if (node.Chapter is not null || node.References.Count > 0)
        {
            body.Children.Add(LeanSection(NativeText.Get("In der Publikation")));
            if (node.Chapter is { } chapter)
                body.Children.Add(LeanText($"{NativeText.Get("Kapitel")} {chapter}" + (node.Root || node.Ring < 0 || node.Ring >= net.Rings.Count ? "" : $" · {NativeText.Get("Ring")} „{net.Rings[node.Ring].Label}“"), muted: true));
            foreach (var reference in node.References.Take(LeanShownLinks))
                body.Children.Add(LeanText((reference.Section.Length > 0 ? $"§ {reference.Section} · " : "") + $"{NativeText.Get("Zeile")} {reference.Line}", muted: true, top: 1));
            if (node.References.Count == 0 && node.Status != LeanNetStatus.Missing) body.Children.Add(LeanText(NativeText.Get("Noch nicht in Publikation.md verlinkt."), muted: true, top: 1));
        }
        if (node.Theorems.Count > 0)
        {
            body.Children.Add(LeanSection($"{NativeText.Get("Sätze")} ({node.Theorems.Count})"));
            foreach (var theorem in node.Theorems.Take(LeanShownTheorems))
            {
                var name = LeanText(theorem.Name, size: 11.5, top: 4, mono: true);
                name.FontWeight = FontWeights.SemiBold;
                body.Children.Add(name);
                if (theorem.Statement.Length > 0) body.Children.Add(LeanText(theorem.Statement, muted: true, size: 11, top: 1, mono: true));
                if (theorem.Axioms.Count > 0) body.Children.Add(LeanText(NativeText.Get("Axiome") + ": " + string.Join(", ", theorem.Axioms), muted: true, size: 10.5, top: 1));
            }
            if (node.Theorems.Count > LeanShownTheorems) body.Children.Add(LeanText($"… {node.Theorems.Count - LeanShownTheorems} {NativeText.Get("weitere")}", muted: true, size: 11.5, top: 4));
        }
        var byId = net.Nodes.ToDictionary(candidate => candidate.Id, StringComparer.Ordinal);
        void Links(string title, IEnumerable<string> ids)
        {
            var list = ids.Distinct(StringComparer.Ordinal).Select(byId.GetValueOrDefault).OfType<LeanNetNode>().ToArray();
            if (list.Length == 0) return;
            body.Children.Add(LeanSection($"{title} ({list.Length})"));
            foreach (var linked in list.Take(LeanShownLinks)) body.Children.Add(LeanProofRow(linked.Id, linked.Title, linked.Status, linked.Root));
            if (list.Length > LeanShownLinks) body.Children.Add(LeanText($"… {list.Length - LeanShownLinks} {NativeText.Get("weitere")}", muted: true, size: 11.5, top: 2));
        }
        Links(NativeText.Get("Baut auf"), net.Edges.Where(edge => edge.From == node.Id).Select(edge => edge.To));
        Links(NativeText.Get("Darauf bauen auf"), net.Edges.Where(edge => edge.To == node.Id).Select(edge => edge.From));
        var foot = new List<string>();
        if (node.CheckedAt is { } checkedAt) foot.Add(NativeText.Get("Letzte Prüfung") + ": " + checkedAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture));
        if (node.Lines > 0 && node.Status != LeanNetStatus.Missing) foot.Add($"{node.Lines} {NativeText.Get("Zeilen")}");
        if (foot.Count > 0) body.Children.Add(LeanText(string.Join(" · ", foot), muted: true, size: 11.5, top: 14));
        ShowLeanDetail(true);
    }
}
