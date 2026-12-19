using System.Text;
using System.Text.Json;
using Missum.App.Controls;
using Missum.Core.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>Display name of the Model Hub mode. The app UI is German ("Modell Hub"); in English it is "Model Hub".</summary>
    internal const string ModelHubTitle = "Modell Hub";

    private string? _composerInstruction;
    private bool _composerToolSelectionBusy;

    private void OnModeMenu(object sender, RoutedEventArgs e)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var style = new Style(typeof(FlyoutPresenter));
        // Opaque like every menu (also with Liquid Glass), so the mode list stays readable.
        style.Setters.Add(new Setter(Control.BackgroundProperty, ThemeBrush("MissumMenuBrush", 43)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(18)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, ThemeBrush("MissumMenuStrokeBrush", 49)));
        flyout.FlyoutPresenterStyle = style;
        var panel = new StackPanel { Width = 232, Spacing = 2 };
        foreach (var (mode, title, description) in new[] { ("general", "ChatGPT", "Schnelle Antworten, Recherche und Gedächtnis"), ("coding", "Codex", "Erstellen, debuggen und ausliefern"), ("claudescience", "Claude Science", "Deep Research, Analysen und Nachweise"), ("modelhub", ModelHubTitle, "Neueste Unsloth-Modelle finden und laden") })
        {
            var row = new Grid();
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = NativeText.Get(title), FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            row.Children.Add(text);
            if (_mode == mode) row.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 14, Foreground = NativeIconPalette.BrushFor("success"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 5, 0, 0) });
            var button = new Button { Content = row, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new(0), HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new(8, 8, 8, 8), CornerRadius = new(12) };
            // Long descriptions are trimmed at rest and scroll through while hovered.
            text.Children.Add(MarqueeText.Create(NativeText.Get(description), 13, ThemeBrush("MissumMutedTextBrush", 160), button));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, NativeText.Get(title));
            button.Click += async (_, _) => { flyout.Hide(); await NavigateAsync("mode.switch", new { chatMode = mode }); };
            panel.Children.Add(button);
        }
        flyout.Content = panel;
        NativeDropdownChevron.Bind(flyout, ModeButton);
        flyout.ShowAt(ModeButton);
    }

    private async void SelectComposerTool(string? actionId, string label, string? instruction = null)
    {
        if (_composerToolSelectionBusy || _disposed || actionId is null) return;
        _toolChipLabels[actionId] = label;
        // A tool that is already on stays on; the menu adds tools next to each other.
        if (_selectedActions.Contains(actionId)) { Composer.Focus(FocusState.Programmatic); return; }
        var sessionId = _session;
        _composerToolSelectionBusy = true;
        try
        {
            // The host stores the session's whole selection, so the chips come back after a change of session or a restart.
            if (!await CommandAsync("action.invoke", new { sessionId, actionId, enabled = true })) return;
            if (_session != sessionId || _disposed) return;
            SetToolSelection(ToolSelectionIds.Toggle(_selectedActions, actionId, true));
            _composerInstruction = instruction ?? _composerInstruction;
            if (!await BeginSelectedMediaCaptureAsync(actionId, sessionId))
            {
                _composerToolSelectionBusy = false;
                await RemoveComposerToolAsync(actionId);
                return;
            }
            Composer.Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowError(exception.Message);
            _ = RefreshForExternalActivationAsync();
        }
        finally { _composerToolSelectionBusy = false; }
    }

    /// <summary>Switches one tool off (its chip's click) and stores the session's remaining tools.</summary>
    private async Task RemoveComposerToolAsync(string actionId)
    {
        if (_composerToolSelectionBusy || _disposed) return;
        var session = _session;
        _composerToolSelectionBusy = true;
        try
        {
            if (!await CommandAsync("action.invoke", new { actionId, sessionId = session, enabled = false })) return;
            if (_session != session || _disposed) return;
            SetToolSelection(ToolSelectionIds.Toggle(_selectedActions, actionId, false));
            if (_selectedActions.Count == 0) { _composerInstruction = null; _imageChoices.Clear(); UpdateImageSettingsChip(); }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
        finally { _composerToolSelectionBusy = false; }
    }

    private static string[] SelectedToolIds(JsonElement snapshot)
    {
        if (snapshot.ValueKind == JsonValueKind.Object && snapshot.TryGetProperty("selectedExtensionActionIds", out var list)
            && list.ValueKind == JsonValueKind.Array)
            return list.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString()!).Where(static id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        return S(snapshot, "selectedExtensionActionId") is { Length: > 0 } single ? [single] : [];
    }

    private string _lastToolChipLabel = "";

    private void LayoutComposerChips(double footerWidth)
    {
        // Long model names leave too little room for a usable chip in a narrow composer.
        var useSeparateRow = footerWidth < 545;
        Grid.SetRow(ComposerChipsScroll, useSeparateRow ? 0 : 1);
        Grid.SetColumn(ComposerChipsScroll, useSeparateRow ? 0 : 1);
        Grid.SetColumnSpan(ComposerChipsScroll, useSeparateRow ? 5 : 1);
    }

    private readonly Dictionary<string, string> _toolChipLabels = new(StringComparer.Ordinal);
    private readonly List<NativeComposerToolChip> _extraToolChips = [];

    /// <summary>One chip per selected tool: the first in the XAML chip, every further one in a chip next to it.</summary>
    private void SetToolSelection(IReadOnlyList<string> actionIds)
    {
        if (!_selectedActions.SequenceEqual(actionIds, StringComparer.Ordinal))
        {
            _selectedActions.Clear();
            _selectedActions.AddRange(actionIds);
        }
        RenderToolChips();
    }

    private void RenderToolChips()
    {
        var row = (Panel)SelectedToolChip.Parent;
        while (_extraToolChips.Count < Math.Max(0, _selectedActions.Count - 1))
        {
            var chip = new NativeComposerToolChip { Visibility = Visibility.Collapsed, MaxWidth = SelectedToolChip.MaxWidth };
            chip.Click += (sender, args) => { if (((FrameworkElement)sender).Tag is string id) _ = RemoveComposerToolAsync(id); };
            row.Children.Insert(row.Children.IndexOf(SelectedToolChip) + 1 + _extraToolChips.Count, chip);
            _extraToolChips.Add(chip);
        }
        for (var index = 0; index < _selectedActions.Count; index++)
            ShowToolChip(index == 0 ? SelectedToolChip : _extraToolChips[index - 1], _selectedActions[index]);
        if (_selectedActions.Count == 0) SelectedToolChip.Visibility = Visibility.Collapsed;
        for (var index = Math.Max(0, _selectedActions.Count - 1); index < _extraToolChips.Count; index++)
        {
            _extraToolChips[index].Visibility = Visibility.Collapsed;
            _extraToolChips[index].Tag = null;
        }
        UpdateImageSettingsChip();
    }

    private void ShowToolChip(NativeComposerToolChip chip, string actionId)
    {
        var action = Items(_snapshot, "actionDescriptors").FirstOrDefault(a => S(a, "actionId") == actionId);
        // Program integration chips keep their static action name, including for future integrations.
        // A restored chip takes its name from the catalog once the extension that brings the tool is loaded.
        var label = actionId == BuiltInActionIds.PlanMode ? "Planmodus"
            : _toolChipLabels.TryGetValue(actionId, out var chosen) ? chosen : S(action, "displayName", actionId);
        _lastToolChipLabel = label;
        chip.Tag = actionId;
        chip.SetTool(NativeText.Get(label), ToolIconGlyph(S(action, "iconKey")),
            ComposerGroupIconBrush(S(action, "groupId", BuiltInExtensionCatalog.GroupIntegrations)));
        chip.Visibility = Visibility.Visible;
    }

    private SolidColorBrush ComposerGroupIconBrush(string groupId)
    {
        var level = groupId switch
        {
            BuiltInExtensionCatalog.GroupFiles => 0,
            BuiltInExtensionCatalog.GroupPlanning => 1,
            BuiltInExtensionCatalog.GroupResearch => 2,
            BuiltInExtensionCatalog.GroupAnalysis => 3,
            BuiltInExtensionCatalog.GroupGeneration => 4,
            _ => 5,
        };
        var surface = ThemeBrush("MissumLayerStrongBrush", 44).Color;
        var accent = App.ReadableAccentColor(ThemeBrush("MissumAccentBrush", 160).Color,
            [surface, ThemeBrush("MissumInputBrush", 44).Color]);
        var endpoint = ActualTheme == ElementTheme.Light ? 0 : 255;
        var fraction = level * 0.085;
        byte Adjust(byte channel) => (byte)Math.Round(channel + (endpoint - channel) * fraction);
        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, Adjust(accent.R), Adjust(accent.G), Adjust(accent.B)));
    }

    private Flyout ShowComposerTools()
    {
        var width = Math.Max(280, ComposerSurface.ActualWidth);
        var menu = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft, AreOpenCloseAnimationsEnabled = true };
        var style = new Style(typeof(FlyoutPresenter));
        // Opaque on purpose (also with Liquid Glass): the tool rows must stay readable.
        style.Setters.Add(new Setter(Control.BackgroundProperty, ThemeBrush("MissumMenuBrush", 44)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, ThemeBrush("MissumMenuStrokeBrush", 61)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(20)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4, 5, 4, 5)));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, width));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, width));
        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, width));
        menu.FlyoutPresenterStyle = style;
        var rows = new StackPanel { Spacing = 0, Width = width - 10 };
        // Keep text neutral. Use one shade of the native accent for each group of icons.
        var menuForeground = ThemeBrush("MissumTextBrush", 220);
        var entries = new List<ComposerToolEntry>();

        static int IntField(JsonElement value, string name, int fallback) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var parsed) ? parsed : fallback;

        // Group headings come from the action catalog, so a package can name its own group.
        // The fallbacks keep the two composer-owned rows (attachments, compaction) in the right group.
        var groupMeta = new Dictionary<string, (int Order, string Label)>(StringComparer.Ordinal);
        foreach (var group in Items(_snapshot, "actionGroups"))
        {
            var declaredId = S(group, "groupId");
            if (declaredId.Length > 0) groupMeta[declaredId] = (IntField(group, "groupOrder", 9_000), S(group, "label", declaredId));
        }
        (int Order, string Label) GroupFor(string groupId, int fallbackOrder, string fallbackLabel) =>
            groupMeta.TryGetValue(groupId, out var known) ? known : (fallbackOrder, fallbackLabel);

        void AddEntry(string groupId, int fallbackGroupOrder, string fallbackGroupLabel, int itemOrder,
            string glyph, string name, string description, Action action, string iconKey,
            string actionId = "", bool enabled = true)
        {
            var group = GroupFor(groupId, fallbackGroupOrder, fallbackGroupLabel);
            name = NativeText.Get(name);
            var content = new Grid { ColumnSpacing = 8 };
            content.ColumnDefinitions.Add(new() { Width = new(16) });
            content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 15, Foreground = ComposerGroupIconBrush(groupId), VerticalAlignment = VerticalAlignment.Center });
            var label = new TextBlock { Text = name, FontSize = 14, Foreground = menuForeground, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 1); content.Children.Add(label);
            var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new(8, 5, 8, 5), MinHeight = 28, CornerRadius = new(15), IsEnabled = enabled, BorderThickness = new(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            // Long descriptions are trimmed at rest and scroll through while the row is hovered or
            // keyboard-focused, so no tooltip covers the next rows.
            var detail = MarqueeText.Create(NativeText.Get(description), 14, menuForeground, button);
            detail.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(detail, 2); content.Children.Add(detail);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(button, NativeText.Get(description));
            button.Click += (_, _) => { menu.Hide(); action(); };
            _ = iconKey; _ = actionId;
            entries.Add(new ComposerToolEntry(group.Order, groupId, group.Label, itemOrder, button));
        }

        void AddCatalogEntry(JsonElement descriptor, Func<string, Action> invoke, int fallbackItemOrder = 100)
        {
            var actionId = S(descriptor, "actionId");
            // Program integrations report their live connection, so the note tells the user which
            // scene is open or that the editor is still missing. Same text color as every note.
            var note = Services.ProgramIntegrationStatusReader.Find(actionId)?.MenuNote;
            var description = note is null
                ? NativeText.Get(S(descriptor, "description"))
                : $"{NativeText.Get(S(descriptor, "description"))} · {NativeText.Get(note)}";
            if (S(descriptor, "disabledReason") is { Length: > 0 } disabledReason)
                description += " · " + NativeText.Get(disabledReason);
            AddEntry(S(descriptor, "groupId", BuiltInExtensionCatalog.GroupIntegrations),
                IntField(descriptor, "groupOrder", 60), "Erweiterungen",
                IntField(descriptor, "itemOrder", fallbackItemOrder),
                ToolIconGlyph(S(descriptor, "iconKey")), S(descriptor, "displayName"), description,
                invoke(actionId), S(descriptor, "iconKey"), actionId, S(descriptor, "disabledReason").Length == 0);
        }

        var descriptors = Items(_snapshot, "actionDescriptors");
        var actions = descriptors.Where(a => S(a, "actionKind") == "selectableTool").ToArray();
        var document = actions.FirstOrDefault(a => S(a, "iconKey") == "document");
        var plan = actions.FirstOrDefault(a => S(a, "actionId") == BuiltInActionIds.PlanMode);
        var attachGroup = S(descriptors.FirstOrDefault(a => S(a, "actionId") == BuiltInActionIds.AttachFilesAndFolders), "groupId", "files");
        var planningGroup = S(plan, "groupId", "planning");

        // ChatGPT only reads attachments; a project folder would offer file tools it never gets.
        const string ChatGptAttachLabel = "Dateien hinzufügen";
        if (IsChatGptMode)
            AddEntry(attachGroup, 10, "Dateien und Dokumente", 10,
                "\uE723", ChatGptAttachLabel, "", () => OnAttach(this, new RoutedEventArgs()), "attachment");
        else
            AddEntry(attachGroup, 10, "Dateien und Dokumente", 10,
                "\uE723", "Dateien und Ordner", "", () => ShowFileChoices(), "attachment");
        if (document.ValueKind == JsonValueKind.Object)
            AddCatalogEntry(document, id => () => SelectComposerTool(id, "Dokumente erstellen"), 20);
        AddEntry(planningGroup, 20, "Planung und Kontext", 20,
            "\uE8EF", "Kontext komprimieren", _running ? "Nach dem Beenden des AI-Laufs verfügbar" : "Aktuelle Sitzung verdichten; Chatverlauf behalten",
            () => _ = CompactCurrentSessionAsync(), "research", "context.compact",
            !_running && !_manualCompactionBusy && Items(_snapshot, "messages").Length > 0);
        if (plan.ValueKind == JsonValueKind.Object)
            AddCatalogEntry(plan, id => () => SelectComposerTool(id, S(plan, "displayName")), 10);
        foreach (var action in actions.Where(a => !S(a, "actionId").StartsWith("builtin.", StringComparison.Ordinal)
                     || (S(a, "actionId") is not BuiltInActionIds.PlanMode
                         && S(a, "iconKey") != "document")))
            AddCatalogEntry(action, id => () => SelectComposerTool(id, S(action, "displayName")));
        foreach (var action in descriptors.Where(a =>
                     S(a, "actionKind") == "immediate"
                     && S(a, "actionId") != BuiltInActionIds.AttachFilesAndFolders
                     && (!S(a, "actionId").StartsWith("builtin.", StringComparison.Ordinal)
                         || S(a, "actionId") is BuiltInActionIds.ExportChatPdf)))
            AddCatalogEntry(action, id => () => _ = InvokeImmediateActionAsync(id));

        // A group heading appears only when the current chat mode actually offers an entry for it.
        foreach (var group in entries
                     .GroupBy(static entry => entry.GroupId, StringComparer.Ordinal)
                     .OrderBy(static group => group.Min(static entry => entry.GroupOrder))
                     .ThenBy(static group => group.Key, StringComparer.Ordinal))
        {
            rows.Children.Add(new TextBlock
            {
                Text = NativeText.Get(group.First().GroupLabel),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = menuForeground,
                Margin = new(10, 7, 10, 3),
            });
            foreach (var entry in group.OrderBy(static item => item.ItemOrder))
                rows.Children.Add(entry.Button);
        }

        menu.Content = new ScrollViewer { Content = rows, MaxHeight = 344, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        menu.ShowAt(ComposerSurface);
        return menu;
    }

    /// <summary>One tool row with the catalog data that places it in a purpose group.</summary>
    private sealed record ComposerToolEntry(
        int GroupOrder,
        string GroupId,
        string GroupLabel,
        int ItemOrder,
        Button Button);

    private bool _manualCompactionBusy;

    private async Task CompactCurrentSessionAsync()
    {
        if (_manualCompactionBusy || _running || _disposed) return;
        var sessionId = _session;
        _manualCompactionBusy = true;
        try { await CommandAsync("chat.compact", new { sessionId }); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
        finally { _manualCompactionBusy = false; }
    }

    /// <summary>ChatGPT answers, researches and remembers; it never offers project-folder file tools.</summary>
    private bool IsChatGptMode => _mode == "general";

    private void ShowFileChoices()
    {
        var menu = new MenuFlyout();
        var menuForeground = ThemeBrush("MissumTextBrush", 220);
        var files = new MenuFlyoutItem { Text = NativeText.Get("Dateien hinzufügen"), Foreground = menuForeground, Icon = new FontIcon { Glyph = "\uE8A5", Foreground = menuForeground } };
        files.Click += OnAttach;
        var folder = new MenuFlyoutItem { Text = NativeText.Get("Projektordner auswählen"), Foreground = menuForeground, Icon = new FontIcon { Glyph = "\uE8B7", Foreground = menuForeground } };
        folder.Click += OnAddProject;
        menu.Items.Add(files);
        if (!IsChatGptMode) menu.Items.Add(folder);
        menu.ShowAt(ComposerSurface);
    }

    private async void AttachWorkspaceContext()
    {
        var workspace = S(_snapshot, "workspacePath");
        if (!Directory.Exists(workspace)) { OnAddProject(this, new RoutedEventArgs()); return; }
        try
        {
            var names = Directory.EnumerateFileSystemEntries(workspace).Select(Path.GetFileName).Take(100);
            var context = $"Projekt: {Path.GetFileName(workspace)}\nPfad: {workspace}\nEinträge im Projektordner (ohne Dateiinhalte):\n" + string.Join('\n', names);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(context));
            await _coordinator.ImportDocumentAsync(_session, "Projektkontext.txt", stream, _lifetime.Token);
            await SetInspectorVisibleAsync(true); await RefreshForExternalActivationAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void AttachSketch()
    {
        var sessionId = _session;
        if (sessionId == Guid.Empty) return;
        using var editor = new NativeSketchEditor();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = NativeText.Get("Skizze zeichnen"),
            Content = editor.View,
            PrimaryButtonText = NativeText.Get("An Chat anhängen"),
            CloseButtonText = NativeText.Get("Abbrechen"),
            IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Primary,
        };
        editor.Changed += (_, _) => dialog.IsPrimaryButtonEnabled = editor.HasStrokes;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !editor.HasStrokes) return;
            var path = await editor.SaveAsync(_lifetime.Token);
            await using var stream = File.OpenRead(path);
            await _coordinator.ImportAttachmentAsync(sessionId, Path.GetFileName(path), "image/png", stream, _lifetime.Token);
            if (_session == sessionId)
            {
                await SetInspectorVisibleAsync(true);
                await RefreshForExternalActivationAsync();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowError(exception.Message);
        }
    }

}
