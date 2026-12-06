using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Missum.App.Services.Company;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    // ── Module cards: generic building blocks, filled from declarative queries ──

    private Border ModuleCard(SqliteCompanyLedger ledger, CompanyObject module, int generation)
    {
        var panel = new StackPanel { Spacing = 10 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var presentation = module.Data["darstellung"] as JsonObject;
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        if (presentation?["symbol"]?.GetValue<string>() is { } symbol)
            title.Children.Add(new FontIcon { Glyph = CompanyLayout.Glyph(symbol), FontSize = 13, Foreground = ThemeBrush("MissumMutedTextBrush", 170) });
        title.Children.Add(new TextBlock { Text = module.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        header.Children.Add(title);
        if (module.Flag("inhaber_angeheftet"))
        {
            var pin = new FontIcon { Glyph = "\uE718", FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 170) };
            ToolTipService.SetToolTip(pin, NativeText.Get("Vom Inhaber angeheftet"));
            Grid.SetColumn(pin, 1);
            header.Children.Add(pin);
        }
        var menu = new Button
        {
            Content = new FontIcon { Glyph = "\uE712", FontSize = 13 },
            Padding = new Thickness(6, 2, 6, 2), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(menu, module.CreatedBy == CompanyActorClass.Model ? NativeText.Get("Von der KI angelegt") : NativeText.Get("Modul"));
        menu.Flyout = ModuleMenu(ledger, module);
        Grid.SetColumn(menu, 2);
        header.Children.Add(menu);
        panel.Children.Add(header);
        var content = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new ProgressRing { IsActive = true, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left } };
        panel.Children.Add(content);
        if (module.CreatedBy == CompanyActorClass.Model)
            panel.Children.Add(new TextBlock { Text = NativeText.Get("von der KI angelegt"), FontSize = 10.5, Foreground = ThemeBrush("MissumMutedTextBrush", 120) });
        var card = ManagementCard(panel);
        _ = FillModuleAsync(ledger, module, content, generation);
        return card;
    }

    private MenuFlyout ModuleMenu(SqliteCompanyLedger ledger, CompanyObject module)
    {
        var menu = new MenuFlyout();
        var pinned = module.Flag("inhaber_angeheftet");
        var pin = new MenuFlyoutItem { Text = NativeText.Get(pinned ? "Lösen" : "Anheften"), Icon = new FontIcon { Glyph = "\uE718" } };
        pin.Click += async (_, _) => await ManagementActionAsync(() => Companies.SetOwnerFlagAsync(ledger, module.Id, "inhaber_angeheftet", !pinned));
        var hide = new MenuFlyoutItem { Text = NativeText.Get("Ausblenden"), Icon = new FontIcon { Glyph = "\uED1A" } };
        hide.Click += async (_, _) => await ManagementActionAsync(() => Companies.SetOwnerFlagAsync(ledger, module.Id, "inhaber_ausgeblendet", true));
        var origin = new MenuFlyoutItem { Text = NativeText.Get("Herkunft anzeigen"), Icon = new FontIcon { Glyph = "\uE71B" } };
        origin.Click += (_, _) => SelectManagementView(ManagementObjectPrefix + module.Id);
        menu.Items.Add(pin);
        menu.Items.Add(hide);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(origin);
        return menu;
    }

    private async Task FillModuleAsync(SqliteCompanyLedger ledger, CompanyObject module, ContentControl target, int generation)
    {
        // Viewing never writes the company record; whether a module shows data is checked by the daily upkeep.
        FrameworkElement element;
        try
        {
            element = await ModuleBodyAsync(ledger, module);
        }
        catch (CompanyValidationException exception)
        {
            element = new TextBlock { Text = NativeText.Get("Nicht darstellbar: ") + exception.Message, FontSize = 12.5, Foreground = SemanticBrush("fehler"), TextWrapping = TextWrapping.Wrap };
        }
        if (generation != _mgmtGeneration) return;
        target.Content = element;
    }

    /// <summary>Builds the body of one module.</summary>
    private async Task<FrameworkElement> ModuleBodyAsync(SqliteCompanyLedger ledger, CompanyObject module)
    {
        var type = module.Text("typ") ?? "text";
        var presentation = module.Data["darstellung"] as JsonObject ?? [];
        string? Option(string key) => presentation[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var empty = Option("leer_text") ?? NativeText.Get("Keine Einträge.");
        switch (type)
        {
            case "text":
                return new TextBlock { Text = module.Text("inhalt") ?? string.Empty, FontSize = 13.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            case "herkunft":
                return await TraceViewAsync(ledger, module.Text("objekt")!);
            case "aktionen":
                return ActionsView(module, presentation);
        }

        var query = await CompanyModules.QueryAsync(ledger, module, CancellationToken.None)
            ?? throw new CompanyValidationException("Datenquelle oder Kennzahl fehlt.");
        var result = await ledger.QueryAsync(query);
        var unit = Option("einheit") ?? (module.Text("kennzahl") is { } metricId ? (await ledger.GetAsync(metricId))?.Text("einheit") : null);
        return type switch
        {
            "kennzahl" => MetricView(result, unit, presentation),
            "kennzahlreihe" => MetricRowView(result),
            "fortschritt" => ProgressView(result, presentation),
            "status" => StatusView(result, Option("titel_feld"), Option("farbe")),
            "diagramm" => ChartView(result),
            "karten" => CardsView(result, Option("titel_feld") ?? "titel", Option("untertitel_feld"), Option("chip_feld") ?? "status", empty),
            "tabelle" => TableView(result, presentation, empty),
            "zeitleiste" => TimelineView(result, empty),
            _ => ListView(result, Option("titel_feld") ?? "titel", Option("untertitel_feld"), Option("chip_feld") ?? "status", empty),
        };
    }

    private static string Cell(JsonObject row, string? field)
    {
        if (field is null || !row.TryGetPropertyValue(field, out var node) || node is null) return string.Empty;
        if (node is JsonArray array) return string.Join(", ", array.Select(static item => item?.ToString()));
        if (CompanyValidation.TryGetNumber(node, out var number)) return number.ToString(Math.Abs(number - Math.Round(number)) < 1e-9 ? "0" : "0.##", CultureInfo.CurrentCulture);
        var text = node.ToString();
        return text.Length >= 20 && text[4] == '-' && text[10] == 'T' && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture) : text;
    }

    private static StackPanel MetricView(CompanyQueryResult result, string? unit, JsonObject presentation)
    {
        var value = result.Value ?? result.Rows.Count;
        var panel = new StackPanel { Spacing = 4 };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var color = presentation["farbe"]?.GetValue<string>();
        line.Children.Add(new TextBlock { Text = value.ToString(Math.Abs(value - Math.Round(value)) < 1e-9 ? "0" : "0.#", CultureInfo.CurrentCulture), FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = color is null ? ThemeBrush("MissumTextBrush", 235) : SemanticBrush(color) });
        if ((presentation["einheit"]?.GetValue<string>() ?? unit) is { } suffix) line.Children.Add(new TextBlock { Text = suffix, FontSize = 14, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 6), Foreground = ThemeBrush("MissumMutedTextBrush", 160) });
        panel.Children.Add(line);
        if (CompanyValidation.TryGetNumber(presentation["ziel"], out var goal) && goal > 0)
        {
            panel.Children.Add(new ProgressBar { Maximum = goal, Value = Math.Min(goal, value), Height = 5 });
            panel.Children.Add(new TextBlock { Text = NativeText.Get("Ziel: ") + goal.ToString("0.#", CultureInfo.CurrentCulture), FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) });
        }
        return panel;
    }

    private static Grid MetricRowView(CompanyQueryResult result)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        var rows = result.Rows.Take(6).ToList();
        for (var index = 0; index < rows.Count; index++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var tile = new StackPanel { Spacing = 2 };
            tile.Children.Add(new TextBlock { Text = Cell(rows[index], "gruppe") is { Length: > 0 } group ? group : Cell(rows[index], "titel"), FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextTrimming = TextTrimming.CharacterEllipsis });
            tile.Children.Add(new TextBlock { Text = Cell(rows[index], "wert") is { Length: > 0 } value ? value : Cell(rows[index], "status"), FontSize = 22, FontWeight = FontWeights.SemiBold });
            Grid.SetColumn(tile, index);
            grid.Children.Add(tile);
        }
        return grid;
    }

    private static StackPanel ProgressView(CompanyQueryResult result, JsonObject presentation)
    {
        var value = result.Value ?? result.Rows.Count;
        var maximum = CompanyValidation.TryGetNumber(presentation["ziel"], out var goal) && goal > 0 ? goal : Math.Max(1, value);
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new ProgressBar { Maximum = maximum, Value = Math.Min(maximum, value), Height = 6 });
        panel.Children.Add(new TextBlock { Text = $"{value.ToString("0.#", CultureInfo.CurrentCulture)} / {maximum.ToString("0.#", CultureInfo.CurrentCulture)}", FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 160) });
        return panel;
    }

    private static StackPanel StatusView(CompanyQueryResult result, string? titleField, string? color)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var row = result.Rows.Count > 0 ? result.Rows[0] : null;
        var status = row is null ? "neutral" : Cell(row, "status");
        panel.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = SemanticBrush(color ?? StatusMeaning(status)), VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = row is null ? NativeText.Get("Keine Daten") : Cell(row, titleField ?? "titel") + (status.Length > 0 ? " · " + status : string.Empty), FontSize = 13.5, TextWrapping = TextWrapping.Wrap });
        return panel;
    }

    private static Grid ChartView(CompanyQueryResult result)
    {
        var rows = result.Rows.Take(30).ToList();
        var labelField = result.Columns.Contains("tag") ? "tag" : "gruppe";
        var values = rows.Select(row => CompanyValidation.TryGetNumber(row["wert"], out var number) ? number : 0).ToList();
        var maximum = values.Count == 0 ? 1 : Math.Max(1, values.Max());
        var grid = new Grid { Height = 120, ColumnSpacing = 3 };
        for (var index = 0; index < rows.Count; index++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var bar = new Rectangle
            {
                Height = Math.Max(2, 100 * values[index] / maximum), VerticalAlignment = VerticalAlignment.Bottom, RadiusX = 3, RadiusY = 3,
                Fill = SemanticBrush("info"), Margin = new Thickness(0, 0, 0, 16),
            };
            ToolTipService.SetToolTip(bar, $"{Cell(rows[index], labelField)}: {values[index].ToString("0.##", CultureInfo.CurrentCulture)}");
            Grid.SetColumn(bar, index);
            grid.Children.Add(bar);
            if (rows.Count <= 8)
            {
                var label = new TextBlock { Text = Cell(rows[index], labelField), FontSize = 10.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150), VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center };
                Grid.SetColumn(label, index);
                grid.Children.Add(label);
            }
        }
        if (rows.Count == 0) grid.Children.Add(new TextBlock { Text = NativeText.Get("Noch keine Werte."), FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) });
        return grid;
    }

    private StackPanel ListView(CompanyQueryResult result, string titleField, string? subtitleField, string chipField, string empty)
    {
        var panel = new StackPanel { Spacing = 2 };
        if (result.Rows.Count == 0) { panel.Children.Add(new TextBlock { Text = empty, FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) }); return panel; }
        var index = 0;
        foreach (var row in result.Rows)
        {
            index++;
            var line = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 6, 0, 6) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.Children.Add(new TextBlock { Text = index.ToString(CultureInfo.InvariantCulture), FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 140), VerticalAlignment = VerticalAlignment.Center });
            var text = new StackPanel();
            var heading = Cell(row, titleField) is { Length: > 0 } title ? title : Cell(row, "gruppe");
            text.Children.Add(new TextBlock { Text = heading, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            if (Cell(row, subtitleField) is { Length: > 0 } subtitle)
                text.Children.Add(new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150), TextWrapping = TextWrapping.Wrap, MaxLines = 2 });
            Grid.SetColumn(text, 1);
            line.Children.Add(text);
            var chip = Cell(row, chipField) is { Length: > 0 } value ? value : Cell(row, "wert");
            if (chip.Length > 0)
            {
                var element = Chip(chip, StatusMeaning(chip));
                Grid.SetColumn(element, 2);
                line.Children.Add(element);
            }
            if (Cell(row, "id") is { Length: > 0 } id)
            {
                var button = new Button { Content = line, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(4, 0, 4, 0) };
                button.Click += (_, _) => SelectManagementView(ManagementObjectPrefix + id);
                panel.Children.Add(button);
            }
            else panel.Children.Add(line);
        }
        return panel;
    }

    private FrameworkElement CardsView(CompanyQueryResult result, string titleField, string? subtitleField, string chipField, string empty)
    {
        if (result.Rows.Count == 0) return new TextBlock { Text = empty, FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) };
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var index = 0;
        foreach (var row in result.Rows)
        {
            if (index % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var content = new StackPanel { Spacing = 5 };
            content.Children.Add(new TextBlock { Text = Cell(row, titleField), FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var subtitle = Cell(row, subtitleField ?? "zweck");
            if (subtitle.Length == 0) subtitle = Cell(row, "beschreibung");
            if (subtitle.Length > 0) content.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap, MaxLines = 3 });
            if (Cell(row, chipField) is { Length: > 0 } chip) content.Children.Add(Chip(chip, StatusMeaning(chip)));
            var card = new Button
            {
                Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(12, 10, 12, 10), CornerRadius = new CornerRadius(12), Background = ThemeBrush("MissumInputBrush", 40), BorderBrush = ThemeBrush("MissumStrokeBrush", 70), BorderThickness = new Thickness(1),
            };
            if (Cell(row, "id") is { Length: > 0 } id) card.Click += (_, _) => SelectManagementView(ManagementObjectPrefix + id);
            Grid.SetRow(card, index / 2);
            Grid.SetColumn(card, index % 2);
            grid.Children.Add(card);
            index++;
        }
        return grid;
    }

    private FrameworkElement TableView(CompanyQueryResult result, JsonObject presentation, string empty)
    {
        if (result.Rows.Count == 0) return new TextBlock { Text = empty, FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) };
        var fields = presentation["felder"] is JsonArray chosen ? chosen.Select(static item => item?.GetValue<string>()).OfType<string>().ToList()
            : result.Columns.Contains("gruppe") ? ["gruppe", "wert"] : ["id", "titel", "status"];
        var grid = new Grid { ColumnSpacing = 14, RowSpacing = 6 };
        foreach (var _ in fields) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var column = 0; column < fields.Count; column++)
        {
            var head = new TextBlock { Text = fields[column], FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) };
            Grid.SetColumn(head, column);
            grid.Children.Add(head);
        }
        var rowIndex = 1;
        foreach (var row in result.Rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < fields.Count; column++)
            {
                FrameworkElement cell = fields[column] == "id" && Cell(row, "id") is { Length: > 0 } id ? ObjectLink(id)
                    : new TextBlock { Text = Cell(row, fields[column]), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, MaxLines = 3 };
                Grid.SetRow(cell, rowIndex);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
            rowIndex++;
        }
        return grid;
    }

    private static StackPanel TimelineView(CompanyQueryResult result, string empty)
    {
        var panel = new StackPanel { Spacing = 8 };
        if (result.Rows.Count == 0) { panel.Children.Add(new TextBlock { Text = empty, FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) }); return panel; }
        foreach (var row in result.Rows)
        {
            var line = new Grid { ColumnSpacing = 10 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var time = Cell(row, result.Columns.Contains("zeit") ? "zeit" : "geaendert");
            line.Children.Add(new TextBlock { Text = time, FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) });
            var text = result.Columns.Contains("operation") ? $"{Cell(row, "objekt")} {Cell(row, "operation")} {Cell(row, "begruendung")}".Trim() : $"{Cell(row, "titel")} · {Cell(row, "status")}";
            var block = new TextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(block, 1);
            line.Children.Add(block);
            panel.Children.Add(line);
        }
        return panel;
    }

    private StackPanel ActionsView(CompanyObject module, JsonObject presentation)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var target = module.Text("objekt");
        foreach (var action in (presentation["aktionen"] as JsonArray ?? []).Select(static item => item?.GetValue<string>()).OfType<string>())
        {
            var (label, handler) = action switch
            {
                "objekt_oeffnen" or "herkunft" when target is not null => (action == "herkunft" ? "Herkunft anzeigen" : "Öffnen", (Action)(() => SelectManagementView(ManagementObjectPrefix + target))),
                "webseite_oeffnen" when _mgmtFirm?.Text("webseite") is { } site => ("Webseite öffnen", () => OpenWebsite(site)),
                "ansicht_oeffnen" when target is not null => ("Ansicht öffnen", () => SelectManagementView(target)),
                _ => (null, null),
            };
            if (label is null || handler is null) continue;
            var button = new Button { Content = NativeText.Get(label), CornerRadius = new CornerRadius(8) };
            button.Click += (_, _) => handler();
            panel.Children.Add(button);
        }
        if (panel.Children.Count == 0) panel.Children.Add(new TextBlock { Text = NativeText.Get("Keine Aktionen."), FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) });
        return panel;
    }

    private static void OpenWebsite(string site)
    {
        var index = System.IO.Path.Combine(site, "index.html");
        if (!File.Exists(index)) return;
        _ = Windows.System.Launcher.LaunchUriAsync(new Uri(index));
    }

    // ── Provenance ─────────────────────────────────────────────────────

    private async Task<FrameworkElement> TraceViewAsync(SqliteCompanyLedger ledger, string id)
    {
        var steps = await ledger.TraceAsync(id);
        var panel = new StackPanel { Spacing = 0, Tag = steps.Count > 1 };
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            if (index > 0) panel.Children.Add(new Border { Width = 2, Height = 14, Margin = new Thickness(44, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Background = ThemeBrush("MissumStrokeBrush", 70) });
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(10, 8, 10, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(ObjectLink(step.Value.Id));
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = step.Value.Title, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            var summary = CompanyToolExecutor.Brief(step.Value)["kurz"]?.GetValue<string>();
            text.Children.Add(new TextBlock
            {
                Text = $"{step.Value.Kind} · {step.Value.Status}{(index == 0 ? string.Empty : " · über " + step.Relation)}{(summary is null ? string.Empty : " · " + summary)}",
                FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150), TextWrapping = TextWrapping.Wrap, MaxLines = 3,
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            panel.Children.Add(new Border { Child = row, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), BorderBrush = ThemeBrush("MissumStrokeBrush", 70), Background = index == 0 ? ThemeBrush("MissumSelectionBrush", 46) : null });
        }
        return panel;
    }

    private async Task RenderObjectAsync(SqliteCompanyLedger ledger, StackPanel body, string id, int generation)
    {
        var item = await ledger.GetAsync(id);
        if (generation != _mgmtGeneration) return;
        if (item is null) { body.Children.Add(ManagementHint("Nicht gefunden", id + " gibt es nicht.")); return; }
        var header = new StackPanel { Spacing = 6 };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titleLine.Children.Add(new TextBlock { Text = $"{item.Id} · {item.Title}", FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        titleLine.Children.Add(Chip(item.Status, StatusMeaning(item.Status)));
        if (item.Archived) titleLine.Children.Add(Chip("archiviert", "neutral"));
        header.Children.Add(titleLine);
        header.Children.Add(new TextBlock
        {
            Text = $"{CompanyKinds.Find(item.Kind)?.Title} · angelegt {item.CreatedAt.ToLocalTime():dd.MM.yyyy HH:mm} von {item.CreatedBy switch { CompanyActorClass.Owner => "Inhaber", CompanyActorClass.Model => "der KI", _ => "Missum" }}",
            FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 150),
        });
        var fields = new Grid { ColumnSpacing = 14, RowSpacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rowIndex = 0;
        foreach (var (key, value) in item.Data)
        {
            if (value is null) continue;
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = key, FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 150) };
            Grid.SetRow(label, rowIndex);
            fields.Children.Add(label);
            FrameworkElement content = value is JsonValue single && single.TryGetValue<string>(out var text) && CompanyKinds.FromId(text) is not null && text.Length <= 12
                ? ObjectLink(text)
                : new TextBlock { Text = value is JsonObject or JsonArray ? value.ToJsonString() : value.ToString(), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(content, rowIndex);
            Grid.SetColumn(content, 1);
            fields.Children.Add(content);
            rowIndex++;
        }
        header.Children.Add(fields);
        if (item.Kind == CompanyKinds.Bereich && item.Text("pfad") is { } path)
        {
            var open = new Button { Content = NativeText.Get("Ordner öffnen"), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 6, 0, 0) };
            open.Click += (_, _) => OpenFolder(path);
            header.Children.Add(open);
        }
        body.Children.Add(ManagementCard(header));

        var trace = new StackPanel { Spacing = 8 };
        trace.Children.Add(new TextBlock { Text = NativeText.Get("Herkunft – warum es dieses Objekt gibt"), FontSize = 13, FontWeight = FontWeights.SemiBold });
        var traceView = await TraceViewAsync(ledger, id);
        var journal = await ledger.JournalAsync(0, 50, id, newestFirst: true);
        var links = await ledger.LinksAsync(id);
        // A newer reload may have started meanwhile; it renders the view itself.
        if (generation != _mgmtGeneration) return;
        trace.Children.Add(traceView);
        body.Children.Add(ManagementCard(trace));

        var history = new StackPanel { Spacing = 6 };
        history.Children.Add(new TextBlock { Text = NativeText.Get("Verlauf im Journal"), FontSize = 13, FontWeight = FontWeights.SemiBold });
        foreach (var entry in journal)
            history.Children.Add(JournalLine(entry));
        if (links.Count > 0)
        {
            history.Children.Add(new TextBlock { Text = NativeText.Get("Beziehungen"), FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
            foreach (var link in links)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                line.Children.Add(ObjectLink(link.FromId));
                line.Children.Add(new TextBlock { Text = link.Relation, FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 150), VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(ObjectLink(link.ToId));
                history.Children.Add(line);
            }
        }
        body.Children.Add(ManagementCard(history));
    }

    // ── Journal ────────────────────────────────────────────────────────

    // State of the rendered journal, so a background reload only adds the new entries.
    private StackPanel? _mgmtJournalList;
    private TextBlock? _mgmtJournalStats;
    private Border? _mgmtJournalChainChip;
    private Border? _mgmtJournalHeaderCard;
    private long _mgmtJournalSeq;
    private string? _mgmtJournalKey;
    private string? _mgmtJournalBannerKey;
    private const int JournalLines = 200;

    private static string BannerKey(SqliteCompanyLedger ledger)
    {
        var state = CompanyOperations.State(ledger.CompanyId);
        return string.Join('|', CompanyOperations.IsRunning(ledger.CompanyId), Companies.OwnerDirectiveRunActive(ledger.CompanyId),
            state.Status, state.CurrentTask, state.Detail, state.TasksToday);
    }

    private bool JournalFilter(CompanyJournalEntry entry) => _mgmtJournalFilter switch
    {
        "owner" => entry.ActorClass == CompanyActorClass.Owner,
        "model" => entry.ActorClass == CompanyActorClass.Model,
        "host" => entry.ActorClass == CompanyActorClass.Host,
        "befunde" => entry.Kind == CompanyKinds.Befund || entry.Operation.Contains("abgelehnt", StringComparison.Ordinal),
        _ => true,
    };

    private async Task RenderJournalAsync(SqliteCompanyLedger ledger, StackPanel body, int generation)
    {
        // The full chain check reads every entry: off the UI thread.
        var chain = await Task.Run(() => ledger.VerifyChainAsync());
        var journal = await ledger.JournalAsync(0, 400, newestFirst: true);
        if (generation != _mgmtGeneration) return;
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        _mgmtJournalChainChip = new Border();
        header.Children.Add(_mgmtJournalChainChip);
        _mgmtJournalStats = new TextBlock { FontSize = 12.5, Foreground = ThemeBrush("MissumMutedTextBrush", 160), VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(_mgmtJournalStats);
        foreach (var (key, label) in new[] { ("alle", "Alle"), ("owner", "Inhaber"), ("model", "Modell"), ("host", "Host"), ("befunde", "Befunde") })
        {
            var toggle = new ToggleButton { Content = NativeText.Get(label), IsChecked = _mgmtJournalFilter == key, CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 3, 9, 3), FontSize = 12 };
            toggle.Click += (_, _) => { _mgmtJournalFilter = key; _ = ReloadManagementAsync(); };
            header.Children.Add(toggle);
        }
        _mgmtJournalHeaderCard = ManagementCard(header);
        ShowJournalChain(chain);
        body.Children.Add(_mgmtJournalHeaderCard);
        var list = new StackPanel { Spacing = 4 };
        foreach (var entry in journal.Where(JournalFilter).Take(JournalLines)) list.Children.Add(JournalLine(entry));
        body.Children.Add(ManagementCard(list));
        _mgmtJournalList = list;
        _mgmtJournalSeq = journal.Count > 0 ? journal.Max(static entry => entry.Seq) : 0;
        _mgmtJournalKey = ledger.CompanyId + "|" + _mgmtJournalFilter;
        _mgmtJournalBannerKey = BannerKey(ledger);
    }

    private void ShowJournalChain(CompanyChainStatus chain)
    {
        if (_mgmtJournalChainChip is null || _mgmtJournalStats is null || _mgmtJournalHeaderCard is null) return;
        // The chip is updated in place: a new chip per reload would flicker.
        var chip = Chip(chain.Intact ? "✓ Hash-Kette intakt" : "Hash-Kette gebrochen", chain.Intact ? "gut" : "fehler");
        var label = (TextBlock)chip.Child;
        chip.Child = null;
        _mgmtJournalChainChip.Child = label;
        _mgmtJournalChainChip.Padding = chip.Padding;
        _mgmtJournalChainChip.CornerRadius = chip.CornerRadius;
        _mgmtJournalChainChip.BorderBrush = chip.BorderBrush;
        _mgmtJournalChainChip.BorderThickness = chip.BorderThickness;
        _mgmtJournalChainChip.Background = chip.Background;
        _mgmtJournalChainChip.VerticalAlignment = VerticalAlignment.Center;
        _mgmtJournalStats.Text = $"{chain.Entries.ToString(CultureInfo.CurrentCulture)} Einträge · Kopf {chain.Head[..8]}…{(chain.Problem is null ? string.Empty : " · " + chain.Problem)}";
        _mgmtJournalHeaderCard.BorderBrush = chain.Intact ? ThemeBrush("MissumStrokeBrush", 70) : SemanticBrush("fehler");
    }

    /// <summary>
    /// Background reload of the shown journal: new entries go on top, the oldest drop off below, the header
    /// figures update in place. Returns false when the journal has to be rendered from scratch.
    /// </summary>
    private async Task<bool> UpdateJournalAsync(SqliteCompanyLedger ledger, StackPanel body, int generation)
    {
        if (_mgmtJournalList is null || _mgmtJournalKey != ledger.CompanyId + "|" + _mgmtJournalFilter
            || !body.Children.Contains(_mgmtJournalList.Parent as UIElement ?? _mgmtJournalList)) return false;
        var since = _mgmtJournalSeq;
        var added = await ledger.JournalAsync(since, 400);
        var chain = await Task.Run(() => ledger.VerifyChainAsync());
        if (generation != _mgmtGeneration || _mgmtJournalList is null) return generation != _mgmtGeneration;
        if (added.Count > 0)
        {
            var fresh = added.Where(entry => entry.Seq > since).OrderBy(static entry => entry.Seq).ToList();
            foreach (var entry in fresh.Where(JournalFilter)) _mgmtJournalList.Children.Insert(0, JournalLine(entry));
            if (fresh.Count > 0) _mgmtJournalSeq = fresh[^1].Seq;
            while (_mgmtJournalList.Children.Count > JournalLines) _mgmtJournalList.Children.RemoveAt(_mgmtJournalList.Children.Count - 1);
        }
        ShowJournalChain(chain);
        var bannerKey = BannerKey(ledger);
        if (bannerKey != _mgmtJournalBannerKey && body.Children.Count > 0)
        {
            body.Children[0] = OperationBanner(ledger);
            _mgmtJournalBannerKey = bannerKey;
        }
        return true;
    }

    private Grid JournalLine(CompanyJournalEntry entry)
    {
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        void Add(FrameworkElement element, int column) { Grid.SetColumn(element, column); grid.Children.Add(element); }
        TextBlock Text(string value, double size = 12, bool muted = false) => new() { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, MaxLines = 3, Foreground = muted ? ThemeBrush("MissumMutedTextBrush", 150) : ThemeBrush("MissumTextBrush", 225) };
        Add(Text(entry.Seq.ToString(CultureInfo.InvariantCulture), 11.5, true), 0);
        Add(Text(entry.At.ToLocalTime().ToString("dd.MM. HH:mm:ss", CultureInfo.CurrentCulture), 11.5, true), 1);
        var actorClass = entry.ActorClass switch { CompanyActorClass.Owner => "Inhaber", CompanyActorClass.Model => "Modell", _ => "Host" };
        var actor = actorClass + (entry.ActorRole is { Length: > 0 } role && role != "Missum" && role != actorClass ? " · " + role : string.Empty);
        Add(Chip(actor, entry.ActorClass switch { CompanyActorClass.Owner => "info", CompanyActorClass.Model => "vorschlag", _ => entry.Operation.Contains("abgelehnt", StringComparison.Ordinal) || entry.Kind == CompanyKinds.Befund ? "fehler" : "neutral" }), 2);
        if (entry.ObjectId is { } objectId) Add(ObjectLink(objectId), 3);
        var title = entry.AfterJson is { } after && JsonNode.Parse(after) is JsonObject snapshot ? snapshot["titel"]?.ToString() : null;
        Add(Text($"{entry.Operation}{(title is null ? string.Empty : " · " + title)}{(entry.Rationale is { Length: > 0 } why ? " — " + why : string.Empty)}"), 4);
        Add(Text(entry.Hash[..8] + "…", 11, true), 5);
        return grid;
    }

    // ── Inbox: requests, proposals in their objection period, findings, publications ──

    private async Task RenderInboxAsync(SqliteCompanyLedger ledger, StackPanel body, int generation)
    {
        // Weisungen come from the management's session window; findings are handled by the management itself.
        var requests = (await ledger.ListAsync(CompanyKinds.Anfrage, status: "offen")).OrderByDescending(static item => item.CreatedSeq).ToList();
        var objections = (await ledger.ListAsync(CompanyKinds.Vorhaben, status: "einspruchsfrist")).OrderBy(static item => item.CreatedSeq).ToList();
        var published = (await ledger.ListAsync(CompanyKinds.Inhalt, status: "veroeffentlicht")).OrderByDescending(static item => item.UpdatedSeq).Take(20).ToList();
        var reports = (await ledger.ListAsync(CompanyKinds.Bericht)).OrderByDescending(static item => item.CreatedSeq).Take(3).ToList();
        if (generation != _mgmtGeneration) return;

        if (requests.Count == 0 && objections.Count == 0)
            body.Children.Add(ManagementHint("Nichts zu entscheiden", "Es liegen keine offenen Anfragen vor. Weisungen gibst du im Sitzungsfenster der Geschäftsführung."));
        foreach (var initiative in objections) body.Children.Add(ObjectionCard(ledger, initiative));
        foreach (var request in requests) body.Children.Add(RequestCard(ledger, request));
        if (published.Count > 0)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = NativeText.Get("Veröffentlicht · nachträgliche Kontrolle"), FontSize = 13, FontWeight = FontWeights.SemiBold });
            foreach (var content in published)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var text = new StackPanel();
                text.Children.Add(ObjectLink(content.Id, $"{content.Id} {content.Title}"));
                text.Children.Add(new TextBlock { Text = $"{content.Text("art")} · Commit {(content.Text("commit") is { } commit ? commit[..Math.Min(7, commit.Length)] : "–")}", FontSize = 11.5, Foreground = ThemeBrush("MissumMutedTextBrush", 150) });
                row.Children.Add(text);
                var rollback = new Button { Content = NativeText.Get("Zurücknehmen"), CornerRadius = new CornerRadius(8) };
                rollback.Click += async (_, _) =>
                {
                    rollback.IsEnabled = false;
                    await ManagementActionAsync(async () =>
                    {
                        await Task.Run(() => CompanySitePipeline.RollbackAsync(ledger, content.Id, "Vom Inhaber zurückgenommen", CancellationToken.None));
                        Companies.NotifyChanged(ledger.CompanyId);
                    });
                };
                Grid.SetColumn(rollback, 2);
                row.Children.Add(rollback);
                panel.Children.Add(row);
            }
            body.Children.Add(ManagementCard(panel));
        }
        foreach (var report in reports)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = report.Title, FontSize = 13, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = report.Text("text") ?? string.Empty, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxLines = 30 });
            body.Children.Add(ManagementCard(panel));
        }
    }

    private Border RequestCard(SqliteCompanyLedger ledger, CompanyObject request)
    {
        var art = request.Text("art") ?? "frage";
        var deadline = request.Text("frist");
        var panel = new StackPanel { Spacing = 8 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var meaning = deadline is not null ? "warnung" : art == "zustimmung" ? "info" : "vorschlag";
        var label = deadline is not null && DateTimeOffset.TryParse(deadline, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until)
            ? $"Einspruchsfrist · noch {Math.Max(0, (until - DateTimeOffset.UtcNow).TotalHours).ToString("0", CultureInfo.CurrentCulture)} h"
            : art switch { "zustimmung" => "Zustimmung nötig", "vorschlag" => "Vorschlag", "veroeffentlichung" => "Veröffentlichung", _ => "Frage" };
        head.Children.Add(Chip(label, meaning));
        head.Children.Add(ObjectLink(request.Id, $"{request.Id} · {request.Title}"));
        panel.Children.Add(head);
        panel.Children.Add(new TextBlock { Text = request.Text("gegenstand") ?? string.Empty, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        if (request.List("optionen") is { Count: > 0 } options)
            panel.Children.Add(new TextBlock { Text = NativeText.Get("Optionen: ") + string.Join(" · ", options), FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap });
        if (request.Text("empfehlung") is { } advice)
            panel.Children.Add(new TextBlock { Text = NativeText.Get("Empfehlung: ") + advice, FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap });
        var answer = new TextBox { PlaceholderText = NativeText.Get(art == "frage" ? "Antwort" : "Begründung (optional)"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(answer);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        void Add(string text, string status, bool accent = false)
        {
            var button = new Button { Content = NativeText.Get(text), CornerRadius = new CornerRadius(8) };
            if (accent) button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            button.Click += async (_, _) => await ManagementActionAsync(() => Companies.AnswerRequestAsync(ledger, request.Id, status, answer.Text));
            buttons.Children.Add(button);
        }
        if (art == "frage") Add("Antworten", "beantwortet", true);
        else if (deadline is not null) { Add("Einspruch", "abgelehnt"); Add("Sofort annehmen", "angenommen", true); }
        else { Add("Ablehnen", "abgelehnt"); Add("Zustimmen", "angenommen", true); }
        panel.Children.Add(buttons);
        return ManagementCard(panel, SemanticBrush(meaning));
    }

    /// <summary>A large self-initiated initiative waits for its objection period; the owner can object or release it early.</summary>
    private Border ObjectionCard(SqliteCompanyLedger ledger, CompanyObject initiative)
    {
        var panel = new StackPanel { Spacing = 8 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var until = initiative.Text("frist_ende") is { } deadline && DateTimeOffset.TryParse(deadline, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed : initiative.CreatedAt.Add(CompanyToolExecutor.ObjectionPeriod);
        head.Children.Add(Chip($"Vorhaben · Einspruchsfrist · noch {Math.Max(0, (until - DateTimeOffset.UtcNow).TotalHours).ToString("0", CultureInfo.CurrentCulture)} h", "warnung"));
        head.Children.Add(ObjectLink(initiative.Id, $"{initiative.Id} · {initiative.Title}"));
        panel.Children.Add(head);
        panel.Children.Add(new TextBlock { Text = initiative.Text("ziel") ?? string.Empty, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Get("Erfolgskriterium: ") + initiative.Text("erfolgskriterium") + " · " + NativeText.Get("Budget: ")
                + (initiative.Number("budget_stunden")?.ToString("0", CultureInfo.CurrentCulture) ?? "–") + " h",
            FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 160), TextWrapping = TextWrapping.Wrap,
        });
        var reason = new TextBox { PlaceholderText = NativeText.Get("Begründung (optional)"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(reason);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var objection = new Button { Content = NativeText.Get("Einspruch"), CornerRadius = new CornerRadius(8) };
        objection.Click += async (_, _) => await ManagementActionAsync(() => Companies.DecideObjectionAsync(ledger, initiative.Id, false, reason.Text));
        var release = new Button { Content = NativeText.Get("Sofort freigeben"), CornerRadius = new CornerRadius(8), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        release.Click += async (_, _) => await ManagementActionAsync(() => Companies.DecideObjectionAsync(ledger, initiative.Id, true, reason.Text));
        buttons.Children.Add(objection);
        buttons.Children.Add(release);
        panel.Children.Add(buttons);
        return ManagementCard(panel, SemanticBrush("warnung"));
    }

    // ── Founding ───────────────────────────────────────────────────────

    private Border FoundingForm(string home)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = NativeText.Get("Firma gründen"), FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = NativeText.Get("Missum legt die Firmenakte an; die Geschäftsführung baut danach Sparten, Vorhaben und das Cockpit selbst auf. Gearbeitet wird in deinen bestehenden Projekten: Nach der Gründung gibst du unter Einstellungen je Modus (ChatGPT, Codex, Claude Science, Claude Meetings) frei, welche Projekte die Firma mit welchen Rechten nutzen darf. Neue Projekte der Firma entstehen in diesem Projektordner (dem Unternehmens-Repository) unter „ChatGPT“, „Codex“ oder „Claude Science“. Du legst hier nur fest, was dir als Inhaber gehört."),
            FontSize = 13, Foreground = ThemeBrush("MissumMutedTextBrush", 165), TextWrapping = TextWrapping.Wrap,
        });
        var name = new TextBox { Header = NativeText.Get("Name"), Text = new DirectoryInfo(home).Name };
        var purpose = new TextBox { Header = NativeText.Get("Zweck der Firma"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80, PlaceholderText = NativeText.Get("Wofür gibt es die Firma? Die Geschäftsführung richtet sich danach.") };
        var author = new TextBox { Header = NativeText.Get("Autor der Inhalte"), PlaceholderText = NativeText.Get("Standard: Name der Firma + „AI“") };
        var legal = new TextBox { Header = NativeText.Get("Rechtsstatus"), Text = NativeText.Get("Lokales Projekt ohne Rechtsträger") };
        var contentLicense = new ComboBox { Header = NativeText.Get("Lizenz der Inhalte"), IsEditable = true, MinWidth = 200 };
        foreach (var item in ContentLicenses) contentLicense.Items.Add(item);
        contentLicense.SelectedIndex = 0;
        var codeLicense = new ComboBox { Header = NativeText.Get("Lizenz des Codes"), IsEditable = true, MinWidth = 200 };
        foreach (var item in CodeLicenses) codeLicense.Items.Add(item);
        codeLicense.SelectedIndex = 0;
        var autonomy = new ComboBox { Header = NativeText.Get("Autonomie"), MinWidth = 300 };
        foreach (var label in AutonomyLabels) autonomy.Items.Add(NativeText.Get(label));
        autonomy.SelectedIndex = 1;
        panel.Children.Add(name);
        panel.Children.Add(purpose);
        panel.Children.Add(author);
        panel.Children.Add(legal);
        var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        choices.Children.Add(contentLicense);
        choices.Children.Add(codeLicense);
        choices.Children.Add(autonomy);
        panel.Children.Add(choices);
        var found = new Button { Content = NativeText.Get("Firma gründen"), Style = (Style)Application.Current.Resources["AccentButtonStyle"], CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 8, 0, 0) };
        found.Click += async (_, _) => await ManagementActionAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(purpose.Text)) throw new CompanyValidationException("Name und Zweck sind Pflicht.");
            found.IsEnabled = false;
            static string? Choice(ComboBox box) => (box.Text ?? box.SelectedItem as string)?.Trim() is { Length: > 0 } value ? value : null;
            var founding = new CompanyFounding(name.Text.Trim(), purpose.Text.Trim(), home,
                author.Text.Trim().Length > 0 ? author.Text.Trim() : null, legal.Text.Trim(), Choice(contentLicense), Choice(codeLicense), autonomy.SelectedIndex);
            await Task.Run(() => Companies.FoundAsync(founding));
            _mgmtView = ManagementSettingsView;
            await ReloadManagementAsync();
        });
        panel.Children.Add(found);
        return ManagementCard(panel);
    }
}
